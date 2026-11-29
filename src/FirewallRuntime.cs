using System.Security.Principal;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("ServiceChecks")]

namespace MinimalFirewall;

internal static class FirewallRuntime
{
    internal const string WriterMutexName = @"Global\MinimalFirewall.PolicyWriter.v1";
    internal static bool IsInitialized { get; private set; }
    internal static bool IsService { get; private set; }
    internal static bool IsPolicyOwner { get; private set; }
    internal static bool UsesService { get; private set; }
    internal static ServiceClient? Client { get; private set; }
    internal static Func<bool>? UnlockRequested { get; set; }
    internal static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    internal static void Initialize(bool service, bool portableOwner = false)
    {
        IsInitialized = true;
        IsService = service;
        UsesService = !service && ServiceInstallation.IsInstalled;
        IsPolicyOwner = service || (!UsesService && portableOwner && IsElevated);
        Client = UsesService ? new ServiceClient() : null;
    }

    internal static void EnsurePolicyWriter()
    {
        if (!IsPolicyOwner)
            throw new UnauthorizedAccessException("Unlock Minimal Firewall or install its service before changing machine policy.");
    }

    internal static void RelinquishPolicyOwnership() => IsPolicyOwner = false;

    internal static bool CanQueueMutation()
    {
        if (UsesService || IsPolicyOwner) return true;
        UnlockRequested?.Invoke();
        return false;
    }
}
