using System.IO.Pipes;

namespace MinimalFirewall;

internal sealed class ServiceClient : IDisposable
{
    internal const string PipeName = "MinimalFirewall.Service.v1";
    private readonly CancellationTokenSource _stop = new();
    private readonly object _instanceGate = new();
    private Guid? _subscribedInstance;
    internal event Action<ServiceState>? StateChanged;
    internal event Action<string>? ConnectionChanged;
    internal void NotifyState(ServiceState? state)
    {
        if (state != null && IsCurrentInstance(state)) StateChanged?.Invoke(state);
    }

    internal void NotifySubscriptionState(ServiceState state)
    {
        lock (_instanceGate) _subscribedInstance = state.InstanceId;
        StateChanged?.Invoke(state);
    }

    internal bool IsCurrentInstance(ServiceState state)
    {
        lock (_instanceGate) return !_subscribedInstance.HasValue || _subscribedInstance.Value == state.InstanceId;
    }
    private Task? _subscription;

    internal static async Task CheckReadyAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            try
            {
                await SendDirectAsync(new() { Operation = ServiceOperation.Ping }, timeout.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
            {
                await Task.Delay(250, timeout.Token).ConfigureAwait(false);
            }
        }
    }

    internal ServiceResponse Execute(ServiceRequest request) => ExecuteAsync(request).GetAwaiter().GetResult();

    internal async Task<ServiceResponse> ExecuteAsync(ServiceRequest request)
    {
        ServiceResponse response;
        if (IsMutation(request.Operation) && !FirewallRuntime.IsElevated)
            response = await ServiceElevation.ExecuteAsync(request).ConfigureAwait(false);
        else if (request.Operation is ServiceOperation.Install or ServiceOperation.Uninstall)
            response = await ExecuteInstallationAsync(request).ConfigureAwait(false);
        else
            response = await SendDirectAsync(request, _stop.Token).ConfigureAwait(false);
        if (!response.Success) throw new InvalidOperationException(response.Error);
        return response;
    }

    internal static bool IsMutation(ServiceOperation operation) => operation is not
        (ServiceOperation.Ping or ServiceOperation.Subscribe or ServiceOperation.GetState or ServiceOperation.GetForeignRules);

    internal static async Task<ServiceResponse> ExecuteInstallationAsync(ServiceRequest request)
    {
        if (!FirewallRuntime.IsElevated) throw new UnauthorizedAccessException("Administrator elevation is required.");
        await Task.Run(() =>
        {
            if (request.Operation == ServiceOperation.Install) ServiceInstallation.Install(request.Text);
            else if (request.Operation == ServiceOperation.Uninstall) ServiceInstallation.Uninstall();
            else throw new InvalidDataException("Unknown installation operation.");
        }).ConfigureAwait(false);
        return new();
    }

    internal static async Task<ServiceResponse> SendDirectAsync(ServiceRequest request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var pipe = await ConnectAsync(timeout.Token).ConfigureAwait(false);
        await ServiceWire.WriteAsync(pipe, request, timeout.Token).ConfigureAwait(false);
        ServiceResponse response = await ServiceWire.ReadAsync<ServiceResponse>(pipe, timeout.Token).ConfigureAwait(false);
        if (!response.Success) throw new InvalidOperationException(response.Error);
        return response;
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(CancellationToken cancellationToken)
    {
        int serviceProcessId = ServiceInstallation.GetServiceProcessId();
        if (serviceProcessId <= 0) throw new InvalidOperationException("Minimal Firewall service is not running. Start it from Settings.");
        var pipe = ServicePipeSecurity.CreateClient(PipeName);
        try
        {
            await pipe.ConnectAsync(3000, cancellationToken).ConfigureAwait(false);
            ServicePipeSecurity.VerifyServer(pipe, serviceProcessId);
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    internal void Start()
    {
        _subscription ??= Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var pipe = await ConnectAsync(_stop.Token).ConfigureAwait(false);
                    await ServiceWire.WriteAsync(pipe, new ServiceRequest { Operation = ServiceOperation.Subscribe }, _stop.Token).ConfigureAwait(false);
                    ConnectionChanged?.Invoke("Service connected");
                    while (!_stop.IsCancellationRequested)
                    {
                        ServiceResponse message = await ServiceWire.ReadAsync<ServiceResponse>(pipe, _stop.Token).ConfigureAwait(false);
                        if (!message.Success) throw new IOException(message.Error);
                        if (message.State is { } state) NotifySubscriptionState(state);
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception ex) { ConnectionChanged?.Invoke("Service disconnected: " + ex.Message); }
                try { await Task.Delay(2000, _stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        });
    }

    public void Dispose() { _stop.Cancel(); }
}
