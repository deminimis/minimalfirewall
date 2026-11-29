using System.Diagnostics;

namespace MinimalFirewall;

internal static class ServiceElevation
{
    internal static async Task<ServiceResponse> ExecuteAsync(ServiceRequest request)
    {
        string name = "MinimalFirewall.UAC." + Guid.NewGuid().ToString("N");
        using var pipe = ServicePipeSecurity.CreateServer(name, firstInstance: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--elevated-command {name} {Environment.ProcessId}")
        {
            Verb = "runas", UseShellExecute = true
        }) ?? throw new InvalidOperationException("The elevated helper could not be started.");
        await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
        await ServiceWire.ReadAsync<ServiceResponse>(pipe, timeout.Token).ConfigureAwait(false);
        ServicePipeSecurity.VerifyElevatedClient(pipe, child.Id);
        PipePeer peer = ServicePipeSecurity.GetClient(pipe);
        if (peer.SessionId != Process.GetCurrentProcess().SessionId)
            throw new UnauthorizedAccessException("The elevated helper belongs to another session.");
        await ServiceWire.WriteAsync(pipe, request, timeout.Token).ConfigureAwait(false);
        return await ServiceWire.ReadAsync<ServiceResponse>(pipe, timeout.Token).ConfigureAwait(false);
    }

    internal static async Task RunHelperAsync(string name, int parentProcessId)
    {
        if (!FirewallRuntime.IsElevated || !name.StartsWith("MinimalFirewall.UAC.", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("An elevated helper is required.");
        using var parent = Process.GetProcessById(parentProcessId);
        using var current = Process.GetCurrentProcess();
        if (parent.SessionId != current.SessionId) throw new UnauthorizedAccessException("The requesting UI belongs to another session.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var pipe = ServicePipeSecurity.CreateClient(name);
        await pipe.ConnectAsync(10000, timeout.Token).ConfigureAwait(false);
        ServicePipeSecurity.VerifyServer(pipe, parentProcessId, requireSystem: false);
        await ServiceWire.WriteAsync(pipe, new ServiceResponse(), timeout.Token).ConfigureAwait(false);
        ServiceRequest request = await ServiceWire.ReadAsync<ServiceRequest>(pipe, timeout.Token).ConfigureAwait(false);
        ServiceResponse response;
        try
        {
            if (request.Version != 1 || !Enum.IsDefined(request.Operation))
                throw new InvalidDataException("Unsupported elevated-helper request.");
            response = request.Operation is ServiceOperation.Install or ServiceOperation.Uninstall
                ? await ServiceClient.ExecuteInstallationAsync(request).ConfigureAwait(false)
                : await ServiceClient.SendDirectAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { response = new() { Success = false, Error = ex.Message }; }
        await ServiceWire.WriteAsync(pipe, response, timeout.Token).ConfigureAwait(false);
    }
}
