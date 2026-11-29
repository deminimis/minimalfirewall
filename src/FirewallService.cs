using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using Firewall.Traffic.ViewModels;

namespace MinimalFirewall;

internal sealed class FirewallService : ServiceBase
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _run;

    internal FirewallService() { ServiceName = ServiceInstallation.ServiceName; CanShutdown = true; }

    protected override void OnStart(string[] args)
    {
        _run = Task.Run(() =>
        {
            try
            {
                if (Program.IsLegacyInstanceRunning)
                    throw new InvalidOperationException("An older Minimal Firewall instance still owns machine policy.");
                using var writer = new Mutex(false, FirewallRuntime.WriterMutexName);
                bool acquired;
                try
                {
                    int result = WaitHandle.WaitAny([writer, _stop.Token.WaitHandle], TimeSpan.FromSeconds(30));
                    if (result == 1) _stop.Token.ThrowIfCancellationRequested();
                    acquired = result == 0;
                }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new InvalidOperationException("Another process owns firewall policy.");
                // The mutex is held on this thread until the engine stops.
                try
                {
                    _stop.Token.ThrowIfCancellationRequested();
                    using var engine = new ServiceEngine();
                    engine.RunAsync(_stop.Token).GetAwaiter().GetResult();
                }
                finally { FirewallRuntime.RelinquishPolicyOwnership(); writer.ReleaseMutex(); }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                ExitCode = 1;
                LogFailure(ex.ToString());
                // Stop waits for _run, so it must not run on the worker itself.
                _ = Task.Run(Stop);
            }
        });
    }

    protected override void OnStop()
    {
        RequestAdditionalTime(15000);
        StopWorker();
    }
    protected override void OnShutdown() => StopWorker();

    private void StopWorker()
    {
        _stop.Cancel();
        if (_run != null && !_run.Wait(TimeSpan.FromSeconds(15)))
        {
            ExitCode = 1;
            LogFailure("Minimal Firewall did not finish draining before the service stop deadline.");
        }
    }

    private static void LogFailure(string message)
    {
        try { EventLog.WriteEntry(ServiceInstallation.ServiceName, message, EventLogEntryType.Error); }
        catch (Exception) { Trace.TraceError(message); }
    }
}

internal sealed class ServiceEngine : IDisposable
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly UserActivityLogger _logger;
    private readonly FirewallDataService _data;
    private readonly FirewallEventListenerService _listener;
    private readonly FirewallSentryService _sentry;
    private readonly FirewallActionsService _actions;
    private readonly BackgroundFirewallTaskService _tasks;
    private readonly PublisherWhitelistService _publishers = new();
    private readonly MainViewModel _viewModel;
    private readonly ServiceNotifications _notifications = new();
    private readonly SemaphoreSlim _mutation = new(1, 1);
    private readonly SemaphoreSlim _connections = new(32, 32);
    private readonly List<Task> _clients = [];
    private readonly ServiceWildcardMonitor _wildcardMonitor;
    private CancellationToken _runStop;
    private long _rulesRevision;

    internal ServiceEngine()
    {
        FirewallRuntime.EnsurePolicyWriter();
        var rules = new FirewallRuleService();
        var wildcards = new WildcardRuleService();
        _logger = new UserActivityLogger { IsEnabled = _settings.IsLoggingEnabled };
        _data = new FirewallDataService(rules, wildcards, new UwpService(rules), new RuleTimestampService());
        _sentry = new FirewallSentryService(rules, _settings);
        _listener = new FirewallEventListenerService(_data, wildcards, () => MainViewModel.IsLockedDown,
            _logger.LogDebug, _settings, _publishers);
        _actions = new FirewallActionsService(rules, _logger, _listener, _sentry, _publishers, wildcards, _data);
        _tasks = new BackgroundFirewallTaskService(_actions, _logger, wildcards, _data);
        _actions.BackgroundTaskService = _tasks;
        _wildcardMonitor = new ServiceWildcardMonitor(wildcards.Match, (path, _) =>
        {
            _mutation.Wait(_runStop);
            try
            {
                // A definition may have changed while this process event waited for a mutation.
                if (wildcards.Match(path) is not { } current) return;
                _actions.ApplyWildcardMatch(path, "", current);
                _data.InvalidateRuleCache();
                PublishRuleChanges();
            }
            finally { _mutation.Release(); }
        }, ex => _logger.LogException("Service wildcard monitor", ex));
        _tasks.WildcardRulesChanged += _wildcardMonitor.Refresh;
        _listener.BackgroundTaskService = _tasks;
        _listener.ActionsService = _actions;
        _viewModel = new MainViewModel(rules, wildcards, _tasks, _data, _sentry,
            new TrafficMonitorViewModel(), _listener, _settings, _logger, _actions, trackConnections: false);
        _listener.PendingConnectionDetected += _notifications.Add;
        _notifications.Evicted += p =>
        {
            Trace.TraceWarning($"Pending notification evicted: {p.ServiceEventId}");
            _logger.LogDebug($"Pending notification evicted: {p.ServiceEventId}");
            _listener.ClearPendingNotification(p);
        };
        _notifications.Released += p => _listener.ClearPendingNotification(p);
        _viewModel.SystemChangesUpdated += PublishRuleChanges;
        _viewModel.RulesListUpdated += PublishRuleChanges;
        _tasks.QueueCountChanged += count =>
        {
            if (count == 0) Interlocked.Increment(ref _rulesRevision);
            _notifications.Publish();
        };
        _actions.LockdownGuard.Restored += _ => _notifications.Publish();
    }

    private void PublishRuleChanges()
    {
        Interlocked.Increment(ref _rulesRevision);
        _notifications.Publish();
    }

    internal async Task RunAsync(CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        CancellationToken runStop = lifetime.Token;
        _runStop = runStop;
        runStop.ThrowIfCancellationRequested();
        _actions.CleanupTemporaryRulesOnStartup();
        if (MainViewModel.IsLockedDown)
        {
            _listener.EnableAuditing();
            if (!AdminTaskService.IsWfpConnectionAuditPolicyEnabled())
                throw new InvalidOperationException("Windows Security Auditing could not be enabled. Check local or domain Group Policy.");
            _listener.Start();
            _actions.ManageWslRules(true);
        }
        _actions.ReenablefirewallRules();
        _actions.LockdownGuard.Start(MainViewModel.IsLockedDown);
        _sentry.Start();
        _wildcardMonitor.Start();
        NamedPipeServerStream? listener = null;
        try
        {
            listener = ServicePipeSecurity.CreateServer(ServiceClient.PipeName, firstInstance: true);
            while (!runStop.IsCancellationRequested)
            {
                await _connections.WaitAsync(runStop).ConfigureAwait(false);
                NamedPipeServerStream? connected = listener;
                try
                {
                    await connected.WaitForConnectionAsync(runStop).ConfigureAwait(false);
                    // Keep an owned instance alive even if this request completes synchronously.
                    listener = ServicePipeSecurity.CreateServer(ServiceClient.PipeName);
                    var client = ServeAsync(connected, runStop);
                    connected = null; // ServeAsync now owns both the pipe and its connection slot.
                    _clients.RemoveAll(t => t.IsCompleted);
                    _clients.Add(client);
                }
                finally
                {
                    if (connected != null) { connected.Dispose(); _connections.Release(); }
                }
            }
        }
        finally
        {
            lifetime.Cancel();
            listener?.Dispose();
            try { await Task.WhenAll(_clients).WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false); }
            catch (System.TimeoutException ex) { _logger.LogException("Service request drain", ex); }
        }
    }

    private ServiceState GetState(PipePeer peer)
    {
        var snapshot = _notifications.Snapshot(peer);
        int dropped = (int)Math.Min(int.MaxValue, (long)snapshot.Dropped
            + (peer.IsAdministratorAccount ? _listener.DroppedEventCount : 0));
        return new() { LockedDown = MainViewModel.IsLockedDown, Policy = MachinePolicy.Read(_settings),
            Pending = snapshot.Pending, DroppedNotifications = dropped,
            Revision = snapshot.Revision, RulesRevision = Interlocked.Read(ref _rulesRevision) };
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using (pipe)
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            try
            {
                lifetime.CancelAfter(TimeSpan.FromSeconds(10));
                var request = await ServiceWire.ReadAsync<ServiceRequest>(pipe, lifetime.Token).ConfigureAwait(false);
                var peer = ServicePipeSecurity.GetClient(pipe);
                request.ValidateFor(peer);
                if (request.Operation == ServiceOperation.Subscribe)
                {
                    lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                    var updates = _notifications.Subscribe(peer);
                    try
                    {
                        var disconnected = pipe.ReadAsync(new byte[1], lifetime.Token).AsTask();
                        while (!stop.IsCancellationRequested)
                        {
                            var changed = updates.WaitToReadAsync(lifetime.Token).AsTask();
                            if (await Task.WhenAny(changed, disconnected).ConfigureAwait(false) == disconnected) break;
                            if (!await changed.ConfigureAwait(false)) break;
                            while (updates.TryRead(out _)) { }
                            using var write = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                            write.CancelAfter(TimeSpan.FromSeconds(10));
                            await ServiceWire.WriteAsync(pipe, new ServiceResponse { State = GetState(peer) }, write.Token).ConfigureAwait(false);
                        }
                    }
                    finally { lifetime.Cancel(); _notifications.Unsubscribe(peer); }
                    return;
                }
                lifetime.CancelAfter(TimeSpan.FromMinutes(5));
                var response = await ExecuteAsync(request, peer, lifetime.Token).ConfigureAwait(false);
                await ServiceWire.WriteAsync(pipe, response, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogException("Service request", ex);
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ServiceWire.WriteAsync(pipe, new ServiceResponse { Success = false, Error = ex.Message }, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception) { /* A disconnected client cannot receive the failure. */ }
            }
            finally { _connections.Release(); }
        }
    }

    private async Task<ServiceResponse> ExecuteAsync(ServiceRequest request, PipePeer peer, CancellationToken stop)
    {
        if (request.Operation == ServiceOperation.Ping) return new();
        if (request.Operation == ServiceOperation.GetState) return new() { State = GetState(peer) };
        if (request.Operation == ServiceOperation.GetForeignRules)
        {
            if (request.Number < 0) throw new InvalidDataException("Invalid audit offset.");
            var changes = _viewModel.GetSystemChangesSnapshot();
            return new() { Changes = changes.Skip(request.Number).Take(50).ToList(), Count = changes.Count };
        }
        await _mutation.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            switch (request.Operation)
            {
                case ServiceOperation.Task:
                    var task = request.DecodeTask();
                    PendingConnectionViewModel? pending = null;
                    bool allMatching = false;
                    if (task.Payload is ProcessPendingConnectionPayload decision)
                    {
                        pending = _notifications.Get(decision.PendingConnection.ServiceEventId, peer);
                        if (decision.Decision is not ("Allow" or "Block" or "TemporaryAllow" or "Ignore"))
                            throw new InvalidDataException("Unknown pending-connection decision.");
                        if (decision.Duration < TimeSpan.Zero || decision.Duration > TimeSpan.FromDays(30))
                            throw new InvalidDataException("Invalid decision duration.");
                        task.Payload = decision with { PendingConnection = pending };
                        allMatching = decision.Decision is "Allow" or "Block" or "TemporaryAllow";
                    }
                    if (task.Payload is CreateAdvancedRulePayload advanced && advanced.ServiceEventId != Guid.Empty)
                        pending = _notifications.Get(advanced.ServiceEventId, peer);
                    if (task.Payload is ImportRulesPayload import)
                        await _actions.ImportRulesAsync(import.JsonContent, import.Replace).WaitAsync(stop).ConfigureAwait(false);
                    else
                        _tasks.EnqueueTask(task);
                    await _tasks.WhenIdleAsync().WaitAsync(stop).ConfigureAwait(false);
                    if (_tasks.TakeLastOperationFailure() is { } failure) throw new InvalidOperationException(failure.Message, failure);
                    if (pending != null) _notifications.Resolve(pending, allMatching);
                    break;
                case ServiceOperation.ToggleLockdown:
                    if (!_viewModel.ToggleLockdownMode()) throw new InvalidOperationException("Lockdown could not be changed.");
                    if (!MainViewModel.IsLockedDown) _notifications.Clear();
                    break;
                case ServiceOperation.CreateWildcardAndResolve:
                    var wildcard = request.Payload.Deserialize<WildcardDecision>() ?? throw new InvalidDataException("Missing wildcard decision.");
                    var wildcardPending = _notifications.Get(wildcard.ServiceEventId, peer);
                    _tasks.EnqueueTask(new FirewallTask(FirewallTaskType.AddWildcardRule, wildcard.Rule));
                    await _tasks.WhenIdleAsync().WaitAsync(stop).ConfigureAwait(false);
                    if (_tasks.TakeLastOperationFailure() is { } wildcardFailure) throw new InvalidOperationException(wildcardFailure.Message, wildcardFailure);
                    _tasks.EnqueueTask(new FirewallTask(FirewallTaskType.ProcessPendingConnection,
                        new ProcessPendingConnectionPayload { PendingConnection = wildcardPending,
                            Decision = wildcard.Rule.Action.StartsWith("Block", StringComparison.OrdinalIgnoreCase) ? "Block" : "Allow" }));
                    await _tasks.WhenIdleAsync().WaitAsync(stop).ConfigureAwait(false);
                    if (_tasks.TakeLastOperationFailure() is { } decisionFailure) throw new InvalidOperationException(decisionFailure.Message, decisionFailure);
                    _notifications.Resolve(wildcardPending, allMatching: true);
                    break;
                case ServiceOperation.TemporaryAllowAll:
                    if (request.Number is < 1 or > 1440) throw new InvalidDataException("Invalid allow-all duration.");
                    _actions.CreateTemporaryAllowAllOutbound(TimeSpan.FromMinutes(request.Number));
                    break;
                case ServiceOperation.CleanupRules:
                    var names = await _actions.CleanUpOrphanedRulesAsync(stop, null).ConfigureAwait(false);
                    int duplicates = FirewallRuleService.DeleteExactDuplicatefirewallRules();
                    _data.InvalidateRuleCache();
                    return new() { Names = names, Count = duplicates };
                case ServiceOperation.SetPolicy:
                    SetPolicy(request.Text, request.Payload);
                    break;
                case ServiceOperation.AddPublisher:
                    if (request.Text.Length is 0 or > 512) throw new InvalidDataException("Invalid publisher name.");
                    _publishers.Add(request.Text);
                    break;
                case ServiceOperation.RemovePublisher:
                    _publishers.Remove(request.Text);
                    break;
                case ServiceOperation.RebuildBaseline:
                    await _viewModel.RebuildBaselineAsync().ConfigureAwait(false);
                    break;
                case ServiceOperation.SetStartup:
                    ServiceInstallation.SetSessionStartup(request.Flag);
                    break;
                case ServiceOperation.ResetFirewall:
                    _actions.LockdownGuard.Expect(false);
                    AdminTaskService.ResetFirewall();
                    _listener.Stop();
                    _notifications.Clear();
                    break;
                default: throw new InvalidDataException("This operation is not served by the firewall service.");
            }
            return new() { State = GetState(peer) };
        }
        finally
        {
            Interlocked.Increment(ref _rulesRevision);
            _notifications.Publish();
            _mutation.Release();
        }
    }

    private void SetPolicy(string name, JsonElement value)
    {
        switch (name)
        {
            case nameof(AppSettings.AutoAllowWhitelistedPublishers): _settings.AutoAllowWhitelistedPublishers = value.GetBoolean(); break;
            case nameof(AppSettings.AutoAllowSystemSignedApps): _settings.AutoAllowSystemSignedApps = value.GetBoolean(); break;
            case nameof(AppSettings.AlertOnForeignRules): _settings.AlertOnForeignRules = value.GetBoolean(); break;
            case nameof(AppSettings.IsLoggingEnabled): _settings.IsLoggingEnabled = value.GetBoolean(); _logger.IsEnabled = value.GetBoolean(); break;
            case nameof(AppSettings.DnsRefreshIntervalMinutes):
                int interval = value.GetInt32();
                if (interval is < 1 or > 1440) throw new InvalidDataException("DNS refresh interval must be between 1 and 1440 minutes.");
                _settings.DnsRefreshIntervalMinutes = interval;
                _viewModel.UpdateDnsTimerInterval();
                break;
            case nameof(AppSettings.AutoAllowExclusions):
                var exclusions = value.Deserialize<List<string>>() ?? throw new InvalidDataException("Missing excluded folders.");
                if (exclusions.Count > 256 || exclusions.Any(p => p == null || p.Length > 32767 || !Path.IsPathFullyQualified(p))
                    || exclusions.Sum(p => (long)p.Length) > 32768)
                    throw new InvalidDataException("Invalid excluded folders.");
                _settings.AutoAllowExclusions = exclusions;
                break;
            default: throw new InvalidDataException("This is not a machine policy setting.");
        }
        _settings.Save();
    }

    public void Dispose()
    {
        _wildcardMonitor.Dispose();
        _viewModel.StopAutomationAsync().GetAwaiter().GetResult();
        _viewModel.Dispose();
        _sentry.Dispose();
        _listener.Dispose();
        _tasks.Dispose();
        _actions.Dispose();
    }
}
