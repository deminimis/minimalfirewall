using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MinimalFirewall;

internal sealed record PipePeer(
    int ProcessId,
    int SessionId,
    string UserSid,
    bool IsElevatedAdministrator,
    bool IsAdministratorAccount);

internal static class ServicePipeSecurity
{
    private const int TokenElevation = 20;
    private const int TokenSessionId = 12;
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Interactive = new(WellKnownSidType.InteractiveSid, null);

    internal static NamedPipeClientStream CreateClient(string pipeName) => new(".", pipeName,
        PipeAccessRights.ReadWrite, PipeOptions.Asynchronous,
        TokenImpersonationLevel.Identification, System.IO.HandleInheritability.None);

    internal static NamedPipeServerStream CreateServer(string pipeName, bool firstInstance = false)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(Administrators, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(Interactive, PipeAccessRights.ReadWrite, AccessControlType.Allow));

        PipeOptions options = PipeOptions.Asynchronous;
        if (firstInstance) options |= PipeOptions.FirstPipeInstance;
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options,
            4096, 4096, security);
    }

    internal static PipePeer GetClient(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint processId)
            || !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint sessionId))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (processId is 0 or > int.MaxValue || sessionId is 0 or > int.MaxValue)
            throw new UnauthorizedAccessException("Only local interactive sessions may connect.");
        if (!ProcessIdToSessionId(processId, out uint actualSessionId) || actualSessionId != sessionId)
            throw new UnauthorizedAccessException("The client process does not belong to the claimed session.");

        SafeAccessTokenHandle? token = null;
        try
        {
            // Capture only the query handle while impersonating. Managed identity/assembly
            // loading must run after reverting an Identification-level client token.
            pipe.RunAsClient(() =>
            {
                if (!OpenThreadToken(GetCurrentThread(), 0x0008, true, out token))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            });
            if (token == null || token.IsInvalid)
                throw new UnauthorizedAccessException("The client identity could not be established.");
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            if (identity.User == null || !identity.IsAuthenticated || identity.IsAnonymous
                || identity.Groups?.Contains(Interactive) != true)
                throw new UnauthorizedAccessException("An authenticated interactive identity is required.");
            int tokenSessionId = ReadTokenInt(token, TokenSessionId);
            if (tokenSessionId != sessionId)
                throw new UnauthorizedAccessException("The client token does not belong to the pipe session.");
            bool elevatedAdministrator = ReadTokenInt(token, TokenElevation) != 0
                && new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            return new PipePeer((int)processId, tokenSessionId, identity.User.Value,
                elevatedAdministrator, identity.Groups.Contains(Administrators));
        }
        finally { token?.Dispose(); }
    }

    internal static void VerifyServer(NamedPipeClientStream pipe, int expectedProcessId, bool requireSystem = true)
    {
        if (expectedProcessId <= 0)
            throw new UnauthorizedAccessException("A trusted service process is required.");
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverProcessId))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (serverProcessId != expectedProcessId)
            throw new UnauthorizedAccessException("The pipe does not belong to the expected process.");
        // The expected PID comes from SCM, whose LocalSystem configuration must be checked by its caller.
        // Opening a SYSTEM process token here would deny otherwise valid standard-user clients.
        if (requireSystem && (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out uint sessionId) || sessionId != 0))
            throw new UnauthorizedAccessException("The service must run in session zero.");
    }

    internal static void VerifyElevatedClient(NamedPipeServerStream pipe, int expectedProcessId)
    {
        PipePeer peer = GetClient(pipe);
        if (expectedProcessId <= 0 || peer.ProcessId != expectedProcessId || !peer.IsElevatedAdministrator)
            throw new UnauthorizedAccessException("The expected elevated process did not connect.");
    }

    private static int ReadTokenInt(SafeAccessTokenHandle token, int informationClass)
    {
        if (!GetTokenInformation(token, informationClass, out int value, sizeof(int), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return value;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenThreadToken(IntPtr thread, uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        out int information, int informationLength, out int returnLength);
}
