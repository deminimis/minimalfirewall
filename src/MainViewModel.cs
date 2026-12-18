using DarkModeForms;
using Firewall.Traffic.ViewModels;
using Microsoft.VisualBasic.ApplicationServices;
using MinimalFirewall.TypedObjects;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MinimalFirewall
{
    public class MainViewModel : ObservableViewModel, IDisposable
    {
        private readonly FirewallRuleService _firewallRuleService;
        private readonly WildcardRuleService _wildcardRuleService;
        private readonly BackgroundFirewallTaskService _backgroundTaskService;
        private readonly FirewallDataService _dataService;
        private readonly FirewallSentryService _firewallSentryService;
        private readonly FirewallEventListenerService _eventListenerService;
        private readonly AppSettings _appSettings = null!;
        private readonly UserActivityLogger _activityLogger;
        private readonly FirewallActionsService _actionsService;
        private readonly FirewallSnapshotService _snapshotService;

        private readonly ConcurrentDictionary<uint, (string Name, string Path, string ServiceName)> _processCache = new();

        private readonly System.Threading.Timer? _sentryRefreshDebounceTimer;
        private readonly System.Threading.Timer _dnsRefreshTimer;
        private readonly System.Threading.SynchronizationContext? _uiContext;

        private int _isDnsRefreshing = 0;

        public TrafficMonitorViewModel TrafficMonitorViewModel { get; }
        public ObservableCollection<PendingConnectionViewModel> PendingConnections { get; } = [];
        public ObservableCollection<PendingConnectionViewModel> ReportedBlockedAttempts { get; } = [];
        public List<AggregatedRuleViewModel> AllAggregatedRules { get; private set; } = [];
        public List<AdvancedRuleViewModel> ApplicationRules { get; private set; } = [];
        public SortableBindingList<AggregatedRuleViewModel> VirtualRulesData { get; private set; } = new([]);
        public List<FirewallRuleChange> SystemChanges { get; private set; } = [];
        public int UnseenSystemChangesCount => SystemChanges.Count(c => c.Rule.IsEnabled);

        public event Action? RulesListUpdated;
        public event Action? SystemChangesUpdated;
        public event Action<PendingConnectionViewModel>? PopupRequired;
        public event Action<FirewallRuleChange>? RulePopupRequired;
        public event Action<PendingConnectionViewModel, bool>? DashboardActionProcessed;
        public event Action<string>? StatusTextChanged;

        public MainViewModel(
            FirewallRuleService firewallRuleService,
            WildcardRuleService wildcardRuleService,
            BackgroundFirewallTaskService backgroundTaskService,
            FirewallDataService dataService,
            FirewallSentryService firewallSentryService,
            TrafficMonitorViewModel trafficMonitorViewModel,
            FirewallEventListenerService eventListenerService,
            AppSettings appSettings,
            UserActivityLogger activityLogger,
            FirewallActionsService actionsService)
        {
            _firewallRuleService = firewallRuleService;
            _wildcardRuleService = wildcardRuleService;
            _backgroundTaskService = backgroundTaskService;
            _dataService = dataService;
            _firewallSentryService = firewallSentryService;
            TrafficMonitorViewModel = trafficMonitorViewModel;
            _eventListenerService = eventListenerService;
            _appSettings = appSettings;
            _activityLogger = activityLogger;
            _actionsService = actionsService;

            _snapshotService = new FirewallSnapshotService();
            _sentryRefreshDebounceTimer = new System.Threading.Timer(DebouncedSentryRefresh, null, Timeout.Infinite, Timeout.Infinite);
            _uiContext = System.Threading.SynchronizationContext.Current;

            _firewallSentryService.RuleSetChanged += OnRuleSetChanged;
            _eventListenerService.PendingConnectionDetected += OnPendingConnectionDetected;

            _backgroundTaskService.StatusChanged += OnBackgroundStatusChanged;

            DebouncedSentryRefresh(null);

            // Start 1 min after launch, then every 4 min or user defined
            int dnsInterval = _appSettings != null && _appSettings.DnsRefreshIntervalMinutes > 0 ? _appSettings.DnsRefreshIntervalMinutes : 4;
            _dnsRefreshTimer = new System.Threading.Timer(async _ => await SafeRunDnsRefreshAsync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(dnsInterval));
        }

        public static bool IsLockedDown => FirewallRuleService.GetDefaultOutboundAction() == NetFwTypeLib.NET_FW_ACTION_.NET_FW_ACTION_BLOCK;


        public void ClearRulesCache()
        {
            _dataService.InvalidateRuleCache();
        }

        public void ClearRulesData()
        {
            ClearRulesCache();
            AllAggregatedRules.Clear();
            ApplicationRules = [];
            VirtualRulesData.Clear();
            _rulesLoaded = false;
            RulesListUpdated?.Invoke();
        }

        // True while the rule lists hold the Windows rules; WSL rows are merged only then.
        private bool _rulesLoaded;

        public async Task RefreshRulesDataAsync(CancellationToken token, IProgress<int>? progress = null)
        {
            ApplicationRules = [.. await _dataService.GetAllFirewallRulesAsync(token), .. GetWslRules()];
            token.ThrowIfCancellationRequested();

            // New list: the data service may return its cached list.
            AllAggregatedRules = [.. await _dataService.GetAggregatedRulesAsync(token, progress), .. GetWslRules()];
            _rulesLoaded = true;
        }

        public WslOpenSnitchBridge? WslBridge { get; set; }

        // Replaces the WSL rows after the bridge reported a rule change.
        public void MergeWslRules()
        {
            // Otherwise WSL rows alone would make unloaded lists look loaded (the bridge reports its
            // rules at startup, before any tab loads the Windows rules); the next load adds them.
            if (!_rulesLoaded) return;
            AllAggregatedRules = [.. AllAggregatedRules.Where(r => !r.IsWsl), .. GetWslRules()];
            ApplicationRules = [.. ApplicationRules.Where(r => !r.IsWsl), .. GetWslRules()];
        }

        private IEnumerable<AggregatedRuleViewModel> GetWslRules()
        {
            var bridge = WslBridge;
            if (bridge == null) return [];

            return bridge.GetRules().Select(r =>
            {
                bool isPath = r.Operand == "process.path";
                return new AggregatedRuleViewModel
                {
                    Name = "WSL - " + (isPath ? Path.GetFileName(r.Data) : r.Name),
                    ApplicationName = isPath ? bridge.ToWindowsPath(r.Data) : string.Empty,
                    InboundStatus = "N/A",
                    OutboundStatus = r.Action == "allow" ? Actions.Allow.ToString() : Actions.Block.ToString(),
                    // The Applications view reads the single-rule fields.
                    Status = r.Action == "allow" ? Actions.Allow.ToString() : Actions.Block.ToString(),
                    Direction = Directions.Outgoing,
                    IsEnabled = r.Enabled,
                    Type = RuleType.Program,
                    // Rules created from Minimal Firewall popups count as its own rules.
                    Grouping = r.Name.StartsWith("mfw-", StringComparison.Ordinal) ? "OpenSnitch (WSL)" + MFWConstants.firewallRulesuffix : "OpenSnitch (WSL)",
                    Profiles = "All",
                    ProtocolName = "Any",
                    LocalPorts = "Any",
                    RemotePorts = "Any",
                    LocalAddresses = "Any",
                    RemoteAddresses = "Any",
                    ServiceName = "N/A",
                    Description = isPath ? $"OpenSnitch rule {r.Name}" : $"OpenSnitch rule {r.Name}: {r.Operand} {r.Data}",
                    Attributes = $"WSL ({bridge.Distro})",
                    WslRuleName = r.Name,
                };
            });
        }

        public async Task RefreshLiveConnectionsAsync(CancellationToken token, IProgress<int>? progress = null)
        {
            var vms = await Task.Run(() =>
            {
                progress?.Report(0);

                var connections = Firewall.Traffic.TcpTrafficTracker.GetConnections().Distinct().ToList();

                if (token.IsCancellationRequested)
                {
                    return [];
                }

                progress?.Report(20);

                var currentPids = connections.Select(c => c.ProcessId).Distinct().ToHashSet();

                // Cleanup old PIDs from cache
                foreach (var cachedPid in _processCache.Keys.ToArray())
                {
                    if (!currentPids.Contains(cachedPid))
                    {
                        _processCache.TryRemove(cachedPid, out _);
                    }
                }

                // Resolve new PIDs
                var pidsToResolve = currentPids.Where(pid => !_processCache.ContainsKey(pid)).ToList();
                int totalToResolve = pidsToResolve.Count > 0 ? pidsToResolve.Count : 1;
                int resolvedCount = 0;

                foreach (var pid in pidsToResolve)
                {
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    var info = ResolveProcessInfo(pid);
                    _processCache[pid] = info;

                    resolvedCount++;
                    int currentProgress = 20 + (resolvedCount * 60 / totalToResolve);
                    progress?.Report(currentProgress);
                }

                // Build ViewModels
                var viewModels = new List<TcpConnectionViewModel>(connections.Count);
                foreach (var conn in connections)
                {
                    if (!_processCache.TryGetValue(conn.ProcessId, out var info))
                    {
                        info = ($"PID: {conn.ProcessId}", string.Empty, string.Empty);
                    }

                    viewModels.Add(new TcpConnectionViewModel(conn, info, _backgroundTaskService));
                }

                progress?.Report(100);
                return viewModels;
            }, token);

            var wslConnections = await GetWslConnectionsAsync(token);

            if (token.IsCancellationRequested)
            {
                return;
            }

            TrafficMonitorViewModel.ActiveConnections = new ObservableCollection<TcpConnectionViewModel>([.. vms, .. wslConnections]);
        }

        // WSL 2 sockets live in the VM's Linux kernel, so the Windows tables never list them.
        private async Task<List<TcpConnectionViewModel>> GetWslConnectionsAsync(CancellationToken token)
        {
            var bridge = WslBridge;
            if (bridge == null) return [];

            List<WslConnection> rows;
            try
            {
                rows = await bridge.GetConnectionsAsync(token);
            }
            catch (OperationCanceledException)
            {
                return [];
            }

            string attributes = $"WSL ({bridge.Distro})";
            return [.. rows.Select(r =>
            {
                bool known = r.ProcessPath.Length > 0;
                bool isUdp = r.Protocol.StartsWith("udp", StringComparison.Ordinal);
                var row = new Firewall.Traffic.TcpTrafficTracker.TcpTrafficRow(
                    new System.Net.IPEndPoint(r.LocalAddress, r.LocalPort), new System.Net.IPEndPoint(r.RemoteAddress, r.RemotePort),
                    r.ProcessId, isUdp ? 0 : WslOpenSnitchBridge.ToWindowsTcpState(r.State), isUdp);
                // No inode: closing socket (TIME_WAIT). Inode without a distro process: WSL's own service
                // outside the distro's PID namespace (DNS tunneling on 10.255.255.254:53, time sync on 323).
                string name = known ? Path.GetFileName(r.ProcessPath) : r.HasSocketInode ? "(WSL system)" : "(no process)";
                var info = (name, known ? bridge.ToWindowsPath(r.ProcessPath) : string.Empty, string.Empty);
                return new TcpConnectionViewModel(row, info, _backgroundTaskService) { Attributes = attributes, WslUserId = r.UserId };
            })];
        }

        private static (string Name, string Path, string ServiceName) ResolveProcessInfo(uint pid)
        {
            try
            {
                if (pid == 0)
                {
                    return ("System Idle", string.Empty, string.Empty);
                }

                if (pid == 4)
                {
                    return ("System", string.Empty, string.Empty);
                }

                using var p = Process.GetProcessById((int)pid);
                string name = p.ProcessName;
                string path = string.Empty;
                string serviceName = string.Empty;

                try
                {
                    ProcessModule? mainModule = p.MainModule;
                    path = mainModule?.FileName ?? string.Empty;
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
                {
                    path = "N/A (Access Denied)";
                }
                catch (InvalidOperationException)
                {
                    path = "N/A (Process Exited)";
                }
                catch (NotSupportedException)
                {
                    path = "N/A";
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(
                        $"[WARN] ResolveProcessInfo failed to read main module " +
                        $"for PID {pid}: {ex.Message}");

                    path = "N/A";
                }

                if (name.Equals("svchost", StringComparison.OrdinalIgnoreCase))
                {
                    serviceName = SystemDiscoveryService.GetServicesByPID(pid.ToString());
                }
                return (name, path, serviceName);
            }
            catch (ArgumentException)
            {
                return ("(Exited)", string.Empty, string.Empty);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] ResolveProcessInfo failed for PID {pid}: {ex.Message}");
                return ("Unknown", string.Empty, string.Empty);
            }
        }

        private async Task SafeRunDnsRefreshAsync()
        {
            // Prevent overlapping timer executions
            if (Interlocked.CompareExchange(ref _isDnsRefreshing, 1, 0) == 1) return;

            try
            {
                await RunDnsRefreshAsync();
            }
            finally
            {
                // Release lock when finished
                Interlocked.Exchange(ref _isDnsRefreshing, 0);
            }
        }

        private async Task RunDnsRefreshAsync()
        {
            try
            {
                _activityLogger.LogDebug("DNS Refresh: Starting background check for domain rules.");
                var firewallRules = await _dataService.GetAllFirewallRulesAsync(CancellationToken.None);

                // Find all rules containing our hidden domain tag
                var domainRules = firewallRules.Where(r => r.Description != null && r.Description.Contains("[MFW-Domain:")).ToList();

                if (domainRules.Count == 0) return;

                bool rulesUpdated = false;

                foreach (var rule in domainRules)
                {
                    // Extract domain string. Example: "... [MFW-Domain: example.com, test.com]"
                    int startIndex = rule.Description.IndexOf("[MFW-Domain:") + 12;
                    int endIndex = rule.Description.IndexOf(']', startIndex);

                    if (startIndex >= 12 && endIndex > startIndex)
                    {
                        string domainsRaw = rule.Description[startIndex..endIndex].Trim();
                        var domains = domainsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                        var newIps = new List<string>();
                        foreach (var domain in domains)
                        {
                            try
                            {
                                var ips = await System.Net.Dns.GetHostAddressesAsync(domain);
                                newIps.AddRange(ips.Select(ip => ip.ToString()));
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"[WARN] DNS Refresh: Failed to resolve '{domain}'. Keeping old IPs. {ex.Message}");
                            }
                        }

                        if (newIps.Count > 0)
                        {
                            string newRemoteAddresses = string.Join(",", newIps.Distinct());

                            // Check if IPs have actually shifted
                            if (!string.Equals(rule.RemoteAddresses, newRemoteAddresses, StringComparison.OrdinalIgnoreCase))
                            {
                                _activityLogger.LogDebug($"DNS Refresh: IPs changed for '{rule.Name}'. Updating Windows Firewall.");
                                if (FirewallRuleService.UpdateRuleRemoteAddresses(
                                        rule,
                                        newRemoteAddresses,
                                        out string updateError))
                                        {
                                            rule.RemoteAddresses = newRemoteAddresses;
                                            rulesUpdated = true;
                                        }
                                        else
                                        {
                                            _activityLogger.LogDebug(
                                                $"DNS Refresh: Rule '{rule.Name}' was not updated: " +
                                                updateError);
                                        }
                            }
                        }
                    }
                }

                if (rulesUpdated)
                {
                    // Force a UI refresh so the new IPs appear in the grid
                    if (_uiContext != null)
                    {
                        _uiContext.Post(_ => RulesListUpdated?.Invoke(), null);
                    }
                    else
                    {
                        RulesListUpdated?.Invoke();
                    }
                }
            }
            catch (Exception ex)
            {
                _activityLogger.LogException("Error during DNS background refresh", ex);
            }
        }

        public void UpdateDnsTimerInterval()
        {
            if (_dnsRefreshTimer == null) return;
            int dnsInterval = _appSettings.DnsRefreshIntervalMinutes > 0 ? _appSettings.DnsRefreshIntervalMinutes : 4;
            _dnsRefreshTimer.Change(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(dnsInterval));
        }

        public void ApplyRulesFilters(string searchText, HashSet<RuleType> enabledTypes, bool showSystemRules)
        {
            IEnumerable<AggregatedRuleViewModel> filteredRules = AllAggregatedRules;

            if (!showSystemRules)
            {
                filteredRules = filteredRules.Where(r => r.Grouping.EndsWith(" - MFW") || r.Type == RuleType.UWP);
            }

            if (enabledTypes.Count > 0 && enabledTypes.Count < 5)
            {
                filteredRules = filteredRules.Where(r => enabledTypes.Contains(r.Type));
            }

            if (!string.IsNullOrWhiteSpace(searchText))
            {
                filteredRules = filteredRules.Where(r =>
                    r.Name.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
                    r.Description.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
                    r.ApplicationName.Contains(searchText, StringComparison.OrdinalIgnoreCase));
            }

            VirtualRulesData = new SortableBindingList<AggregatedRuleViewModel>([.. filteredRules]);
            RulesListUpdated?.Invoke();
        }

        private void AddRuleAndRefresh(AggregatedRuleViewModel newRule)
        {
            newRule.DateAdded ??= DateTime.UtcNow;
            AllAggregatedRules.Add(newRule);
            ApplyRulesFilters(string.Empty, [], false);
        }

       

        public void AddPendingConnection(PendingConnectionViewModel pending)
        {
            bool alreadyPending = PendingConnections.Any(p => p.AppPath.Equals(pending.AppPath, StringComparison.OrdinalIgnoreCase));
            if (!alreadyPending)
            {
                PendingConnections.Add(pending);
            }
        }

        public void ProcessDashboardAction(PendingConnectionViewModel pending, string decision, bool trustPublisher = false)
        {
            bool systemIcmp = SystemIcmpv6Rule.AppliesTo(pending);
            if (!systemIcmp)
            {
                _eventListenerService.SnoozeNotificationsForApp(pending.AppPath, TimeSpan.FromSeconds(5));
                _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
            }

            var payload = new ProcessPendingConnectionPayload { PendingConnection = pending, Decision = decision, TrustPublisher = trustPublisher };
            _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.ProcessPendingConnection, payload, $"Processing: {decision} {pending.FileName}"));
            PendingConnections.Remove(pending);

            // A scoped System rule must not appear as a blanket program rule.
            if (!systemIcmp && !pending.IsWsl && (decision == "Allow" || decision == "Block"))
            {
                string action = $"{decision} ({pending.Direction})";
                FirewallActionsService.ParseActionString(action, out Actions parsedAction, out Directions parsedDirection);

                // Force svchost rules without services to be granular
                if (pending.FileName.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var granularRule = new AdvancedRuleViewModel
                    {
                        Name = $"MFW - svchost.exe ({pending.ServiceName}) - {pending.RemoteAddress}:{pending.RemotePort}",
                        Description = $"Granular {decision} rule for svchost.exe to prevent blanket OS breakage.",
                        IsEnabled = true,
                        Grouping = MFWConstants.MainRuleGroup,
                        Status = decision,
                        Direction = parsedDirection,
                        Protocol = int.TryParse(pending.Protocol, out int proto) ? proto : 256,
                        ApplicationName = pending.AppPath,
                        ServiceName = string.IsNullOrEmpty(pending.ServiceName) ? "*" : pending.ServiceName,
                        RemotePorts = string.IsNullOrEmpty(pending.RemotePort) ? "*" : pending.RemotePort,
                        RemoteAddresses = string.IsNullOrEmpty(pending.RemoteAddress) ? "*" : pending.RemoteAddress,
                        LocalPorts = "*",
                        LocalAddresses = "*",
                        Profiles = "All",
                        Type = RuleType.Advanced,
                        InterfaceTypes = "All"
                    };
                    CreateAdvancedRule(granularRule, "All", "");
                    return; // Exit early so we dont' make blanket rule
                }

                var newAggregatedRule = CreateStandardProgramRule(pending.FileName, pending.AppPath, parsedDirection, parsedAction);
                AddRuleAndRefresh(newAggregatedRule);
            }

            // Closing a matching popup must not enqueue a second, app-wide Ignore.
            DashboardActionProcessed?.Invoke(pending, systemIcmp);
        }

        public bool ToggleLockdownMode()
        {
            if (!_actionsService.ToggleLockdown())
            {
                return false;
            }

            if (IsLockedDown)
            {
                _eventListenerService.EnableAuditing();
                _eventListenerService.Start();
            }
            else
            {
                _eventListenerService.Stop();

                // Also close open and queued popups; opensnitchd still waits for an answer to its questions.
                void dismissPending()
                {
                    foreach (var pending in PendingConnections.ToList())
                    {
                        AnswerWslWithoutLockdown(pending, lockedDown: false);
                        PendingConnections.Remove(pending);
                        DashboardActionProcessed?.Invoke(pending, true);
                    }
                }
                if (_uiContext != null)
                {
                    _uiContext.Post(_ => dismissPending(), null);
                }
                else
                {
                    dismissPending();
                }
            }

            return true;
        }

        public void ProcessTemporaryDashboardAction(PendingConnectionViewModel pending, string decision, TimeSpan duration)
        {
            bool systemIcmp = SystemIcmpv6Rule.AppliesTo(pending);
            if (!systemIcmp)
            {
                _eventListenerService.SnoozeNotificationsForApp(pending.AppPath, duration);
                _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
            }

            var payload = new ProcessPendingConnectionPayload { PendingConnection = pending, Decision = decision, Duration = duration };
            _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.ProcessPendingConnection, payload, $"Processing Temp: {pending.FileName}"));
            PendingConnections.Remove(pending);
            DashboardActionProcessed?.Invoke(pending, systemIcmp);
        }

        public async Task ScanForSystemChangesAsync(CancellationToken token, IProgress<int>? progress = null)
        {
            var incrementalChanges = await Task.Run(() => _firewallSentryService.CheckForChanges(progress, token), token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (incrementalChanges.Count == 0)
            {
                return; // Nothing to update
            }

            var knownState = _snapshotService.LoadSnapshot();
            bool isFirstInitialization = knownState.Count == 0 && !_snapshotService.SnapshotExists();

            foreach (var change in incrementalChanges)
            {
                bool isFresh = change.Name != null && !knownState.Contains(change.Name);

                // Helper to identify Microsoft/OS rules 
                bool isWindowsRule = (change.Grouping?.StartsWith('@') == true) ||
                                     (change.Name?.StartsWith('@') == true) ||
                                     (change.Name?.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) == true) ||
                                     string.Equals(change.ApplicationName, "System", StringComparison.OrdinalIgnoreCase) ||
                                     (change.Publisher?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) == true) ||
                                     (change.ApplicationName?.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase) == true);

                if (change.Type == ChangeType.New && isFresh && !isFirstInitialization)
                {
                    if (isWindowsRule)
                    {
                        bool isAllowRule = string.Equals(change.Rule.Status, "Allow", StringComparison.OrdinalIgnoreCase);

                        // log rules
                        if (change.Rule.IsEnabled)
                        {
                            change.Intervention = isAllowRule ? "OS Allowed Rule (Retained)" : "OS Block Rule (Retained)";
                        }
                        else
                        {
                            change.Intervention = "Disabled (OS)";
                        }
                    }
                    else
                    {
                        // It's a Third-Party Rule
                        if (change.Rule.IsEnabled)
                        {
                            var payload = new ForeignRuleChangePayload { Change = change, Acknowledge = false };
                            _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.DisableForeignRule, payload, $"Blocking Third-Party Rule: {change.Name}"));
                            change.Rule.IsEnabled = false;
                            change.Intervention = "Blocked (Pending Review)";
                        }
                        else if (!change.Rule.IsEnabled)
                        {
                            change.Intervention = "Blocked (Pending Review)";
                        }

                        // Trigger popup
                        RulePopupRequired?.Invoke(change);
                    }
                }
                else if (change.Type == ChangeType.New)
                {
                    // Restore historical intervention context on app restart
                    if (isWindowsRule)
                    {
                        bool isAllowRule = string.Equals(change.Rule.Status, "Allow", StringComparison.OrdinalIgnoreCase);

                        // We no longer auto-disable any OS rules (Allow or Block).
                        // Just retain and log them to prevent breaking OS features/VPNs.
                        if (change.Rule.IsEnabled)
                        {
                            change.Intervention = isAllowRule ? "OS Allowed Rule (Retained)" : "OS Block Rule (Retained)";
                        }
                        else
                        {
                            change.Intervention = "Disabled (OS)";
                        }
                    }
                    else
                    {
                        change.Intervention = change.Rule.IsEnabled ? "User Allowed" : "User Blocked";
                    }
                }
            }

            // Update ui list
            foreach (var change in incrementalChanges)
            {
                if (change.Type == ChangeType.Deleted)
                {
                    SystemChanges.RemoveAll(c => c.Name == change.Name);
                }
                else
                {
                    // Preserve previous Intervention state if it's a modification
                    if (change.Type == ChangeType.Modified)
                    {
                        var existingRule = SystemChanges.FirstOrDefault(c => c.Name == change.Name);
                        if (existingRule != null && string.IsNullOrEmpty(change.Intervention))
                        {
                            change.Intervention = existingRule.Intervention;
                        }
                    }

                    // Add updated object
                    SystemChanges.RemoveAll(c => c.Name == change.Name);
                    SystemChanges.Add(change);
                }
            }

            var currentRuleNames = SystemChanges.Select(c => c.Name).ToList();
            _snapshotService.SaveSnapshot(currentRuleNames);

            SystemChangesUpdated?.Invoke();
        }

        public async Task RebuildBaselineAsync()
        {
            _snapshotService.DeleteSnapshot();
            _firewallSentryService.ResetBaseline();
            SystemChanges.Clear();
            await ScanForSystemChangesAsync(CancellationToken.None);
        }

        public void EnableForeignRule(FirewallRuleChange change)
        {
            if (change.Rule?.Name is not null)
            {
                var payload = new ForeignRuleChangePayload { Change = change, Acknowledge = false };
                _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.EnableForeignRule, payload, $"Enabling rule: {change.Name}"));

                change.Rule.IsEnabled = true;
                change.Intervention = "User Allowed (Popup)";
                SystemChangesUpdated?.Invoke();
            }
        }

        public void DisableForeignRule(FirewallRuleChange change)
        {
            if (change.Rule?.Name is not null)
            {
                var payload = new ForeignRuleChangePayload { Change = change, Acknowledge = false };
                _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.DisableForeignRule, payload, $"Disabling rule: {change.Name}"));

                change.Rule.IsEnabled = false;
                change.Intervention = "User Blocked (Popup)";
                SystemChangesUpdated?.Invoke();
            }
        }

        public void DeleteForeignRule(FirewallRuleChange change)
        {
            if (change.Rule?.Name is not null)
            {
                var payload = new ForeignRuleChangePayload { Change = change };
                _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.DeleteForeignRule, payload, $"Deleting rule: {change.Name}"));
                SystemChanges.Remove(change);
                SystemChangesUpdated?.Invoke();
            }
        }

        public void ApplyRuleChange(AggregatedRuleViewModel item, string action)
        {
            if (item.IsWsl)
            {
                // OpenSnitch filters outbound connections only; the bridge refreshes the row.
                FirewallActionsService.ParseActionString(action, out Actions wslAction, out Directions wslDirection);
                if (wslDirection.HasFlag(Directions.Outgoing))
                {
                    WslBridge?.SetAction(item.WslRuleName, wslAction == Actions.Allow);
                }
                return;
            }

            var firstRule = item.UnderlyingRules.FirstOrDefault();
            if (firstRule == null)
            {
                return;
            }

            switch (firstRule.Type)
            {
                case RuleType.Program:
                    var appPayload = new ApplyApplicationRulePayload { AppPaths = [firstRule.ApplicationName], Action = action };
                    _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.ApplyApplicationRule, appPayload, $"Applying: {action} to {item.Name}"));
                    break;
                case RuleType.Service:
                    var servicePayload = new ApplyServiceRulePayload { ServiceName = firstRule.ServiceName, Action = action };
                    _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.ApplyServiceRule, servicePayload, $"Applying: {action} to Service {item.Name}"));
                    break;
                case RuleType.UWP:
                    string pfn = string.Empty;

                    // Check if it's MFW-created UWP rule 
                    if (firstRule.Description != null && firstRule.Description.Contains(MFWConstants.UwpDescriptionPrefix))
                    {
                        pfn = firstRule.Description.Replace(MFWConstants.UwpDescriptionPrefix, "");
                    }
                    else
                    {
                        // Match from the cached UWP apps list by Name
                        var uwpApps = _dataService.LoadUwpAppsFromCache();
                        var matchingUwp = uwpApps.FirstOrDefault(u => string.Equals(u.Name, item.Name, StringComparison.OrdinalIgnoreCase));

                        if (matchingUwp != null)
                        {
                            pfn = matchingUwp.PackageFamilyName;
                        }
                        else
                        {
                            // Fallback, use the raw ApplicationName
                            pfn = firstRule.ApplicationName ?? string.Empty;
                        }
                    }

                    if (!string.IsNullOrEmpty(pfn))
                    {
                        var uwpApp = new UwpApp { Name = item.Name, PackageFamilyName = pfn };
                        var uwpPayload = new ApplyUwpRulePayload { UwpApps = [uwpApp], Action = action };
                        _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.ApplyUwpRule, uwpPayload, $"Applying: {action} to UWP {item.Name}"));
                    }
                    break;
            }

            FirewallActionsService.ParseActionString(action, out Actions parsedAction, out Directions parsedDirection);
            var ruleToUpdate = AllAggregatedRules.FirstOrDefault(r => r == item);
            if (ruleToUpdate != null)
            {
                if (parsedDirection.HasFlag(Directions.Incoming))
                {
                    ruleToUpdate.InboundStatus = parsedAction.ToString();
                }

                if (parsedDirection.HasFlag(Directions.Outgoing))
                {
                    ruleToUpdate.OutboundStatus = parsedAction.ToString();
                }
            }
            RulesListUpdated?.Invoke();
        }

        // OpenSnitch rules live in WSL: delete them through the bridge, not Windows Firewall.
        public void DeleteWslRule(AggregatedRuleViewModel rule)
        {
            WslBridge?.Delete(rule.WslRuleName);
            AllAggregatedRules.RemoveAll(r => r == rule);
        }

        

        public static AggregatedRuleViewModel CreateAggregatedRuleFromAdvancedRule(AdvancedRuleViewModel advancedRule)
        {
            return new AggregatedRuleViewModel
            {
                Name = advancedRule.Name,
                ApplicationName = advancedRule.ApplicationName,
                ServiceName = advancedRule.ServiceName,
                Description = advancedRule.Description,
                Grouping = advancedRule.Grouping,
                IsEnabled = advancedRule.IsEnabled,
                InboundStatus = advancedRule.Direction.HasFlag(Directions.Incoming) ? advancedRule.Status : "N/A",
                OutboundStatus = advancedRule.Direction.HasFlag(Directions.Outgoing) ? advancedRule.Status : "N/A",
                ProtocolName = advancedRule.ProtocolName,
                LocalPorts = advancedRule.LocalPorts,
                RemotePorts = advancedRule.RemotePorts,
                LocalAddresses = advancedRule.LocalAddresses,
                RemoteAddresses = advancedRule.RemoteAddresses,
                Profiles = advancedRule.Profiles,
                Type = advancedRule.Type,
                UnderlyingRules = [advancedRule]
            };
        }

        private static AggregatedRuleViewModel CreateStandardProgramRule(string name, string appPath, Directions direction, Actions action)
        {
            // MFW prefix to prevent Windows from deleting the rule.
            string safeName = name.StartsWith("MFW - ", StringComparison.OrdinalIgnoreCase) ? name : $"MFW - {name}";

            return new AggregatedRuleViewModel
            {
                Name = safeName,
                ApplicationName = appPath,
                InboundStatus = direction.HasFlag(Directions.Incoming) ? action.ToString() : "N/A",
                OutboundStatus = direction.HasFlag(Directions.Outgoing) ? action.ToString() : "N/A",
                Type = RuleType.Program,
                IsEnabled = true,
                Grouping = MFWConstants.MainRuleGroup,
                Profiles = "All",
                ProtocolName = "Any",
                LocalPorts = "Any",
                RemotePorts = "Any",
                LocalAddresses = "Any",
                RemoteAddresses = "Any",
                InterfaceTypes = "All",
                Description = "N/A",
                ServiceName = "N/A"
            };
        }

        public void CreateAdvancedRule(AdvancedRuleViewModel vm, string interfaceTypes, string icmpTypesAndCodes)
        {
            var payload = new CreateAdvancedRulePayload { ViewModel = vm, InterfaceTypes = interfaceTypes, IcmpTypesAndCodes = icmpTypesAndCodes };
            _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.CreateAdvancedRule, payload, $"Creating rule: {vm.Name}"));

            var newAggregatedRule = CreateAggregatedRuleFromAdvancedRule(vm);
            AddRuleAndRefresh(newAggregatedRule);
        }

        public void CreateProgramRule(string appPath, string action)
        {
            if (!string.IsNullOrEmpty(appPath))
            {
                _eventListenerService.SnoozeNotificationsForApp(appPath, TimeSpan.FromSeconds(5));
            }

            FirewallActionsService.ParseActionString(action, out Actions parsedAction, out Directions parsedDirection);

            var newAggregatedRule = CreateStandardProgramRule(Path.GetFileName(appPath), appPath, parsedDirection, parsedAction);
            AddRuleAndRefresh(newAggregatedRule);

            var payload = new ApplyApplicationRulePayload { AppPaths = [appPath], Action = action };
            _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.ApplyApplicationRule, payload, $"Applying {action} to {Path.GetFileName(appPath)}"));
        }

        private void OnBackgroundStatusChanged(string text)
        {
            StatusTextChanged?.Invoke(text);
        }

        private void OnRuleSetChanged()
        {
            ClearRulesCache();
            if (!_appSettings.AlertOnForeignRules)
            {
                return;
            }

            try { _sentryRefreshDebounceTimer?.Change(1000, Timeout.Infinite); }
            catch (ObjectDisposedException) { } // timer disposed during shutdown
        }

        private async void DebouncedSentryRefresh(object? state)
        {
            try
            {
                _activityLogger.LogDebug("Sentry: Debounce timer elapsed. Checking for foreign rules.");
                await ScanForSystemChangesAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _activityLogger.LogException("Error during sentry refresh", ex);
            }
        }

        public void AddWslPendingConnection(PendingConnectionViewModel pending)
        {
            // Wildcard rules also match \\wsl.localhost paths; answer opensnitchd instead of
            // creating a Windows rule, which would leave the daemon waiting and then allow.
            // OpenSnitch only asks about outbound connections, so an inbound-only wildcard does not apply.
            var wildcard = _wildcardRuleService.MatchOutbound(pending);
            if (wildcard != null)
            {
                pending.WslReply!(wildcard.Action.StartsWith("Block", StringComparison.OrdinalIgnoreCase) ? "BlockOnce" : "AllowOnce", default);
                return;
            }
            if (AnswerWslWithoutLockdown(pending, IsLockedDown)) return;
            OnPendingConnectionDetected(pending);
        }

        // Without Lockdown everything without a block rule may connect, so opensnitchd gets an answer and the
        // user no question. "Once" saves no rule: the program is asked about again when Lockdown is back on.
        public static bool AnswerWslWithoutLockdown(PendingConnectionViewModel pending, bool lockedDown)
        {
            if (lockedDown || pending.WslReply == null) return false;
            pending.WslReply("AllowOnce", default);
            return true;
        }

        private void OnPendingConnectionDetected(PendingConnectionViewModel pending)
        {
            void ProcessDetection()
            {
                static bool Same(string? left, string? right) =>
                    string.Equals(
                        left ?? string.Empty,
                        right ?? string.Empty,
                        StringComparison.OrdinalIgnoreCase);

                // Session history for each distinct application, direction, protocol, service, and remote endpoint.
                bool alreadyReported = ReportedBlockedAttempts.Any(attempt =>
                    Same(attempt.Protocol, pending.Protocol) &&
                    Same(attempt.ServiceName, pending.ServiceName) &&
                    Same(attempt.AppPath, pending.AppPath) &&
                    Same(attempt.Direction, pending.Direction) &&
                    Same(attempt.RemoteAddress, pending.RemoteAddress) &&
                    Same(attempt.RemotePort, pending.RemotePort));

                if (!alreadyReported)
                {
                    while (ReportedBlockedAttempts.Count >= 500)
                    {
                        ReportedBlockedAttempts.RemoveAt(0);
                    }

                    ReportedBlockedAttempts.Add(pending);
                }

                if (_eventListenerService.ShouldIgnoreNotification(pending.AppPath))
                {
                    pending.WslReply?.Invoke("Ignore", default);
                    _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
                    return;
                }

                bool alreadyPending = PendingConnections.Any(existing =>
                    existing.AppPath.Equals(
                        pending.AppPath,
                        StringComparison.OrdinalIgnoreCase) &&
                    existing.Direction.Equals(
                        pending.Direction,
                        StringComparison.OrdinalIgnoreCase));

                if (alreadyPending)
                {
                    _activityLogger.LogDebug(
                        $"Ignoring duplicate pending connection for " +
                        $"{pending.AppPath} (already in dashboard list)");
                    return;
                }

                AddPendingConnection(pending);

                if (_appSettings.IsPopupsEnabled)
                {
                    PopupRequired?.Invoke(pending);
                }
            }

            if (_uiContext != null)
            {
                _uiContext.Post(_ => ProcessDetection(), null);
            }
            else
            {
                ProcessDetection();
            }
        }

        public void ProcessSpecificAllow(PendingConnectionViewModel pending)
        {
            if (pending.IsWsl)
            {
                // opensnitch 1.5 cannot receive list rules over gRPC; allow the program instead.
                ProcessDashboardAction(pending, "Allow");
                return;
            }
            _eventListenerService.SnoozeNotificationsForApp(pending.AppPath, TimeSpan.FromSeconds(5));
            _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
            PendingConnections.Remove(pending);

            var vm = new AdvancedRuleViewModel
            {
                // MFW prefix to protect against OS overwrites
                Name = $"MFW - {pending.FileName} - {pending.RemoteAddress}:{pending.RemotePort}",
                Description = "Granular rule created by Minimal Firewall popup.",
                IsEnabled = true,
                Grouping = MFWConstants.MainRuleGroup,
                Status = "Allow",
                Direction = pending.Direction.Equals("Incoming", StringComparison.OrdinalIgnoreCase)?
                    Directions.Incoming : Directions.Outgoing, 
                Protocol = int.TryParse(pending.Protocol, out int proto)?
                    proto: 256, 
                ApplicationName = pending.AppPath,
                RemotePorts = pending.RemotePort,
                RemoteAddresses = pending.RemoteAddress,
                LocalPorts = "*",
                LocalAddresses = "*",
                Profiles = "All",
                Type = RuleType.Advanced,
                InterfaceTypes = "All"
            };

         var advPayload = new CreateAdvancedRulePayload { ViewModel = vm, InterfaceTypes = "All", IcmpTypesAndCodes = "" }; 
         _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.CreateAdvancedRule, advPayload, $"Creating rule for {pending.FileName}"));

            var newAggregatedRule = CreateAggregatedRuleFromAdvancedRule(vm);
            AddRuleAndRefresh(newAggregatedRule);

            DashboardActionProcessed?.Invoke(pending, false);
        }

        public async Task<bool> CreateWildcardRuleAsync(
            PendingConnectionViewModel pending,
            WildcardRule newRule)
        {
            if (pending.IsWsl)
            {
                if (!await _backgroundTaskService.AddWildcardRuleAsync(newRule))
                {
                    return false;
                }

                PendingConnections.Remove(pending);
                DashboardActionProcessed?.Invoke(pending, true);
                // The saved wildcard answers opensnitchd; if its limits exclude this connection, the user is asked again.
                AddWslPendingConnection(pending);
                return true;
            }

            if (newRule.IsIgnore)
            {
                if (!await _backgroundTaskService.AddWildcardRuleAsync(newRule))
                {
                    return false;
                }

                _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
                PendingConnections.Remove(pending);
                DashboardActionProcessed?.Invoke(pending, true);
                return true;
            }

            _backgroundTaskService.EnqueueTask(
                new FirewallTask(
                    FirewallTaskType.AddWildcardRule,
                    newRule,
                    "Saving wildcard definition..."));

            if (newRule.Action.StartsWith(
                    "Allow",
                    StringComparison.OrdinalIgnoreCase))
            {
                bool applied = await _backgroundTaskService.ApplyWildcardMatchAsync(new ApplyWildcardMatchPayload
                {
                    AppPath = pending.AppPath,
                    ServiceName = pending.ServiceName,
                    Rule = newRule
                });

                if (!applied)
                {
                    return false;
                }
            }

            _eventListenerService.SnoozeNotificationsForApp(pending.AppPath, TimeSpan.FromSeconds(10));
            _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
            PendingConnections.Remove(pending);
            DashboardActionProcessed?.Invoke(pending, false);
            return true;
        }

        private HashSet<RuleType> GetCurrentRuleTypeFilters()
        {
            var types = new HashSet<RuleType>();

            if (_appSettings.FilterPrograms)
            {
                types.Add(RuleType.Program);
            }

            if (_appSettings.FilterServices)
            {
                types.Add(RuleType.Service);
            }

            if (_appSettings.FilterUwp)
            {
                types.Add(RuleType.UWP);
            }

            if (_appSettings.FilterWildcards)
            {
                types.Add(RuleType.Wildcard);
            }

            types.Add(RuleType.Advanced);

            return types;
        }

        public async Task CleanUpOrphanedRulesAsync()
        {
            try
            {
                StatusTextChanged?.Invoke(
                    "Scanning for orphaned firewall rules...");

                List<string> deletedOrphanedRules =
                    await _actionsService.CleanUpOrphanedRulesAsync(
                        CancellationToken.None,
                        progress: null);

                StatusTextChanged?.Invoke(
                    "Scanning for exact duplicate firewall rules...");

                int deletedDuplicateCount =
                     FirewallRuleService.DeleteExactDuplicatefirewallRules();

                StatusTextChanged?.Invoke(
                    "Refreshing firewall rules...");

                ClearRulesCache();

                await RefreshRulesDataAsync(
                    CancellationToken.None,
                    progress: null);

                ApplyRulesFilters(
                    _appSettings.RulesSearchText,
                    GetCurrentRuleTypeFilters(),
                    _appSettings.FilterSystem);

                StatusTextChanged?.Invoke("Cleanup complete.");

                Messenger.MessageBox(
                    $"{deletedOrphanedRules.Count} orphaned rule(s) deleted.\r\n" +
                    $"{deletedDuplicateCount} exact duplicate rule(s) deleted.",
                    "Cleanup Complete",
                    MessageBoxButtons.OK,
                    MsgIcon.None);
            }
            catch (Exception ex)
            {
                StatusTextChanged?.Invoke("Cleanup failed.");

                _activityLogger.LogException(
                    "CleanUpOrphanedRulesAsync",
                    ex);

                Messenger.MessageBox(
                    "Cleanup did not complete.\r\n\r\n" +
                    $"{ex.GetType().Name}: {ex.Message}",
                    "Cleanup Error",
                    MessageBoxButtons.OK,
                    MsgIcon.Error);
            }
        }

        public void Dispose()
        {
            // Unsubscribe before disposing the timer
            _firewallSentryService.RuleSetChanged -= OnRuleSetChanged;
            _eventListenerService.PendingConnectionDetected -= OnPendingConnectionDetected;
            _backgroundTaskService.StatusChanged -= OnBackgroundStatusChanged;
            _sentryRefreshDebounceTimer?.Dispose();
            _dnsRefreshTimer?.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
