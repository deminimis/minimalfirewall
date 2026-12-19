using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Xml;
using System.Collections.Concurrent;
using MinimalFirewall.TypedObjects;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Threading.Channels;
using System.Windows.Forms;
using System;
using System.Security.Principal;

namespace MinimalFirewall
{
    public partial class FirewallEventListenerService : IDisposable
    {
        private const int BlockedConnectionEventId = 5157;
        private const string SecurityLogName = "Security";
        private const string WfpAuditSubcategoryGuid = "{0CCE9226-69AE-11D9-BED3-505054503030}";

        // WFP_DIRECTION values are culture-invariant:
        // 0 = outbound, 1 = inbound.
        private const int FwpDirectionOutbound = 0;
        private const int FwpDirectionInbound = 1;


        private const string DirectionInboundCode = "%%14592";
        private const string DirectionOutboundCode = "%%14593";
        private const string DirectionInbound = "Incoming";
        private const string DirectionOutbound = "Outgoing";
        private static readonly IPAddress Ipv6AllNodesMulticast = IPAddress.Parse("ff02::1");
        private readonly FirewallDataService _dataService;
        private readonly WildcardRuleService _wildcardRuleService;
        private readonly Func<bool> _isLockdownEnabled;
        private readonly AppSettings _appSettings;
        private readonly PublisherWhitelistService _whitelistService;
        public BackgroundFirewallTaskService? BackgroundTaskService { get; set; }
        private readonly Action<string> _logAction;

        private readonly ConcurrentDictionary<string, DateTime> _snoozedApps = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> _ignoredApps = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Guid> _pendingNotifications = new(StringComparer.OrdinalIgnoreCase);
        private readonly Channel<(string Xml, int? Direction, DateTime ObservedAt)> _eventQueue =
            Channel.CreateBounded<(string, int?, DateTime)>(new BoundedChannelOptions(256)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });
        private readonly CancellationTokenSource _eventStop = new();
        private Task? _eventWorker;
        private volatile bool _disposed;
        private int _droppedEvents;
        internal int DroppedEventCount => Volatile.Read(ref _droppedEvents);

        private EventLogWatcher? _eventWatcher;
        private readonly string _currentAssemblyName;

        public FirewallActionsService? ActionsService { get; set; }
        public event Action<PendingConnectionViewModel>? PendingConnectionDetected;

        public FirewallEventListenerService(
            FirewallDataService dataService,
            WildcardRuleService wildcardRuleService,
            Func<bool> isLockdownEnabled,
            Action<string> logAction,
            AppSettings appSettings,
            PublisherWhitelistService whitelistService)
        {
            _dataService = dataService;
            _wildcardRuleService = wildcardRuleService;
            _isLockdownEnabled = isLockdownEnabled;
            _logAction = logAction;
            _appSettings = appSettings;
            _whitelistService = whitelistService;

            _currentAssemblyName = System.Reflection.Assembly.GetExecutingAssembly().GetName().Name ?? "MinimalFirewall";
        }

        public void Start()
        {
            if (!FirewallRuntime.IsPolicyOwner || _disposed) return;
            var stop = _eventStop.Token;
            _eventWorker ??= Task.Run(() => ProcessEventQueueAsync(stop));
            if (_eventWatcher != null)
            {
                if (!_eventWatcher.Enabled)
                {
                    _eventWatcher.Enabled = true;
                    _logAction("[EventListener] Event watcher re-enabled.");
                }
                return;
            }


            try
            {
                var query = new EventLogQuery(SecurityLogName, PathType.LogName, $"*[System[(EventID={BlockedConnectionEventId})]]");
                _eventWatcher = new EventLogWatcher(query);
                _eventWatcher.EventRecordWritten += OnEventRecordWritten;
                _eventWatcher.Enabled = true;
                _logAction($"[EventListener] Event watcher started successfully (Listening for {BlockedConnectionEventId}).");
            }
            catch (EventLogException ex)
            {
                _logAction($"[EventListener ERROR] Permission denied reading Security log: {ex.Message}");
                _eventWatcher?.Dispose();
                _eventWatcher = null;
                if (FirewallRuntime.IsService)
                    throw new InvalidOperationException("The firewall service could not subscribe to the Security log.", ex);
                MessageBox.Show("Could not start firewall event listener. Please run as Administrator.", "Permission Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        public void Stop()
        {
            if (!FirewallRuntime.IsPolicyOwner) return;
            if (_eventWatcher != null)
            {
                _eventWatcher.Enabled = false;
                _eventWatcher.EventRecordWritten -= OnEventRecordWritten;
                _eventWatcher.Dispose();
                _eventWatcher = null;
                _logAction("[EventListener] Event watcher stopped and disposed.");
            }

            // Release all locks so the next lockdown session is clean
            _pendingNotifications.Clear();
            DisableWfpAuditing();
        }

        public void EnableAuditing()
        {
            if (!FirewallRuntime.IsPolicyOwner) return;
            EnsureWfpAuditingEnabled();
        }

        public void DisableAuditing()
        {
            if (!FirewallRuntime.IsPolicyOwner) return;
            DisableWfpAuditing();
        }


        private void OnEventRecordWritten(object? sender, EventRecordWrittenEventArgs e)
        {
            using var record = e.EventRecord;
            if (record == null || _disposed || !FirewallRuntime.IsPolicyOwner)
            {
                return;
            }

            try
            {
                string xmlContent = record.ToXml();
                DateTime observedAt = record.TimeCreated?.ToUniversalTime() ?? DateTime.UtcNow;

                // Culture-Invariant - Extract raw Direction integer from properties
                int? rawDirectionCode = null;
                if (record.Properties != null && record.Properties.Count > 2)
                {
                    try
                    {
                        if (record.Properties[2].Value != null)
                        {
                            rawDirectionCode = Convert.ToInt32(record.Properties[2].Value);
                        }
                    }
                    catch { /* Ignore cast errors, fall back to XML parsing */ }
                }

                if (!_eventQueue.Writer.TryWrite((xmlContent, rawDirectionCode, observedAt)))
                {
                    int dropped = Interlocked.Increment(ref _droppedEvents);
                    if ((dropped & (dropped - 1)) == 0)
                        _logAction($"[EventListener] Event queue full; {dropped} blocked events dropped.");
                }
            }
            catch (EventLogException) { /* Ignore log read errors */ }
        }

        private async Task ProcessEventQueueAsync(CancellationToken stop)
        {
            try
            {
                await foreach (var item in _eventQueue.Reader.ReadAllAsync(stop))
                    await ProcessFirewallBlockEventAsync(item.Xml, item.Direction, item.ObservedAt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }

        private async Task ProcessFirewallBlockEventAsync(string xmlContent, int? rawDirectionCode, DateTime observedAt)
        {
            if (_disposed) return;
            string appPath = string.Empty;
            string direction = string.Empty;
            string notificationKey = string.Empty;

            try
            {
                // Parse official Event 5157 fields.
                string rawAppPath = GetValueFromXml(xmlContent, "Application");
                string sourceAddress = GetValueFromXml(xmlContent, "SourceAddress");
                string sourcePort = GetValueFromXml(xmlContent, "SourcePort");
                string destAddress = GetValueFromXml(xmlContent, "DestAddress");
                string destPort = GetValueFromXml(xmlContent, "DestPort");
                string filterRtid = GetValueFromXml(xmlContent, "FilterRTID");
                string layerRtid = GetValueFromXml(xmlContent, "LayerRTID");
                string layerId = GetValueFromXml(xmlContent, "LayerId");

                // Older field names are retained as fallbacks.
                string legacyLocalAddress = GetValueFromXml(xmlContent, "LocalAddress");
                string legacyLocalPort = GetValueFromXml(xmlContent, "LocalPort");
                string legacyRemoteAddress = GetValueFromXml(xmlContent, "RemoteAddress");
                string legacyRemotePort = GetValueFromXml(xmlContent, "RemotePort");

                if (string.IsNullOrEmpty(filterRtid))
                {
                    filterRtid = GetValueFromXml(xmlContent, "FilterId");
                }

                string primaryLayerId = !string.IsNullOrEmpty(layerRtid)
                    ? layerRtid
                    : layerId;

                // Prefer the event's explicit Direction field.
                direction = ParseDirection(
                    GetValueFromXml(xmlContent, "Direction"));

                // Fall back to the culture-invariant FWP_DIRECTION value.
                if (direction is not (DirectionInbound or DirectionOutbound) &&
                    rawDirectionCode.HasValue)
                {
                    direction = ParseDirectionFromCode(rawDirectionCode.Value);
                }

                // Final fallback for events where Direction could not be read.
                if (direction is not (DirectionInbound or DirectionOutbound))
                {
                    direction = primaryLayerId switch
                    {
                        "44" or "46" => DirectionInbound,
                        "48" or "50" => DirectionOutbound,
                        _ => "Unknown"
                    };
                }

                if (direction is not (DirectionInbound or DirectionOutbound))
                {
                    _logAction(
                        $"[EventListener] Suppressed malformed 5157 event: " +
                        $"direction could not be determined. Layer='{primaryLayerId}', " +
                        $"rawDirection='{rawDirectionCode?.ToString() ?? "(none)"}'.");
                    return;
                }

                // For outbound events, Source is local and Destination is remote.
                // For inbound events, Source is remote and Destination is local.
                string localAddress;
                string localPort;
                string remoteAddress;
                string remotePort;

                if (direction == DirectionInbound)
                {
                    localAddress = FirstEventValue(
                        destAddress,
                        legacyLocalAddress);
                    localPort = FirstEventValue(
                        destPort,
                        legacyLocalPort);
                    remoteAddress = FirstEventValue(
                        sourceAddress,
                        legacyRemoteAddress);
                    remotePort = FirstEventValue(
                        sourcePort,
                        legacyRemotePort);
                }
                else
                {
                    localAddress = FirstEventValue(
                        sourceAddress,
                        legacyLocalAddress);
                    localPort = FirstEventValue(
                        sourcePort,
                        legacyLocalPort);
                    remoteAddress = FirstEventValue(
                        destAddress,
                        legacyRemoteAddress);
                    remotePort = FirstEventValue(
                        destPort,
                        legacyRemotePort);
                }

                string protocol = GetValueFromXml(xmlContent, "Protocol");
                string filterId = filterRtid;
                string xmlServiceName = GetValueFromXml(xmlContent, "ServiceName");
                string pidStr = GetValueFromXml(xmlContent, "ProcessID");

                // filter noise (e.g. broadcasts, multicasts)
                if (IsNetworkNoise(remoteAddress))
                {
                    return;
                }

                string serviceName = (xmlServiceName == "N/A" || string.IsNullOrEmpty(xmlServiceName)) ?
                                     string.Empty : xmlServiceName;

                // Issue #173: On inbound events the multicast destination is the local address.
                // These kernel events are still recorded in Windows Security, but need no app decision.
                if (direction == DirectionInbound && serviceName.Length == 0 &&
                    IsSystemIcmpv6ToAllNodes(rawAppPath, pidStr, protocol, remoteAddress, localAddress))
                {
                    return;
                }

                if (!string.IsNullOrEmpty(rawAppPath) && rawAppPath.Contains(_currentAssemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                appPath = ResolveAppPath(rawAppPath);

                // Filter system
                if (!IsValidAppPath(appPath))
                {
                    return;
                }

                (int SessionId, string UserSid) target;
                if (FirewallRuntime.IsService) target = ServiceNotifications.LocateProcess(pidStr, observedAt);
                else
                {
                    using var process = Process.GetCurrentProcess();
                    using var identity = WindowsIdentity.GetCurrent();
                    target = (process.SessionId, identity.User?.Value ?? "");
                }
                Guid eventId = FirewallRuntime.IsService ? Guid.NewGuid() : Guid.Empty;
                notificationKey = $"{appPath}|{direction}|{target.SessionId}|{target.UserSid}";
                if (!_pendingNotifications.TryAdd(notificationKey, eventId))
                {
                    return;
                }

                // check if snoozed/locked down
                if (!ShouldProcessEvent(appPath, target.SessionId, target.UserSid))
                {
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }

                serviceName = ResolveServiceName(appPath, serviceName, pidStr);

                // Don't ignore svchost without service
                if (Path.GetFileName(appPath).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrEmpty(serviceName))
                {
                    serviceName = "Unknown Service";
                }

                // Ignore Noisy Services
                if (IsNoisyService(serviceName))
                {
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }

                // Create pending connection context for conservative rule matching
                var pendingContext = new PendingConnectionViewModel
                {
                    ProcessId = pidStr,
                    AppPath = appPath,
                    Direction = direction,
                    ServiceName = serviceName,
                    Protocol = protocol,
                    RemotePort = remotePort,
                    RemoteAddress = remoteAddress,
                    LocalPort = localPort,
                    LocalAddress = localAddress,
                    FilterId = filterId,
                    LayerId = primaryLayerId
                };

                firewallRulestatus existingRuleStatus = await _dataService.CheckfirewallRulestatusAsync(pendingContext);
                if (_disposed)
                {
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }
                if (existingRuleStatus == firewallRulestatus.MfwBlock)
                {
                    _logAction($"[EventListener] Suppressed popup: Existing MFW block rule matches for {appPath}");
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }

                if (existingRuleStatus == firewallRulestatus.MfwAllow)
                {
                    if (filterId == "0")
                    {
                        _dataService.InvalidateRuleCache();
                        SnoozeNotificationsForApp(appPath, TimeSpan.FromSeconds(10));
                    }
                    _logAction($"[EventListener] Suppressed popup: Existing MFW allow rule matches for {appPath}");
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }

                WildcardRule? wildcard = _wildcardRuleService.Match(appPath);
                if (wildcard != null)
                {
                    if (await TryApplyWildcardMatchAsync(appPath, serviceName, wildcard))
                    {
                        SnoozeNotificationsForApp(appPath, TimeSpan.FromSeconds(10));
                        _logAction($"[EventListener] Suppressed popup: Wildcard rule matches for {appPath}");
                        _pendingNotifications.TryRemove(notificationKey, out _);
                        return;
                    }

                    _logAction($"[Wildcard] Could not apply match for {appPath}; showing the blocked connection.");
                }
                else if (await CheckAutoAllowTrustedAsync(appPath, direction, target.UserSid))
                {
                    _logAction($"[EventListener] Suppressed popup: Auto-allowed trusted publisher for {appPath}");
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }

                if (_disposed || ShouldIgnoreNotification(appPath, target.SessionId, target.UserSid))
                {
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }

                string commandLine = string.Empty;
                string parentPid = string.Empty;
                string parentName = string.Empty;
                string owner = string.Empty;

                if (!string.IsNullOrEmpty(pidStr) && pidStr != "0")
                {
                    var procDetails = SystemDiscoveryService.GetExtendedProcessDetailsByPID(pidStr);
                    commandLine = procDetails.CommandLine;
                    parentPid = procDetails.ParentProcessId;
                    parentName = procDetails.ParentProcessName;
                    owner = procDetails.ProcessOwner;
                }

                pendingContext.ServiceEventId = eventId;
                pendingContext.SourceSessionId = target.SessionId;
                pendingContext.TargetSessionId = target.SessionId;
                pendingContext.TargetUserSid = target.UserSid;
                pendingContext.SourceUserSid = target.UserSid;
                pendingContext.ObservedAt = observedAt;
                pendingContext.CommandLine = commandLine;
                pendingContext.ParentProcessId = parentPid;
                pendingContext.ParentProcessName = parentName;
                pendingContext.ProcessOwner = owner;

                _logAction($"[EventListener] Showing popup/dashboard for blocked connection: {appPath} ({direction}) to {remoteAddress}:{remotePort}");
                PendingConnectionDetected?.Invoke(pendingContext);
            }
            catch (Exception ex)
            {
                _logAction($"[FATAL ERROR IN EVENT HANDLER] {ex.Message}");
                if (!string.IsNullOrEmpty(appPath) && !string.IsNullOrEmpty(direction))
                {
                    _pendingNotifications.TryRemove(notificationKey, out _);
                }
            }
        }

        private static string FirstEventValue(
            string primary,
            string fallback)
        {
            return string.IsNullOrWhiteSpace(primary) ||
                   primary is "-" or "N/A"
                ? fallback
                : primary;
        }

        private string ResolveAppPath(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !rawPath.Contains('\\'))
            {
                return rawPath;
            }

            string finalPath = rawPath;
            try
            {
                string converted = PathResolver.ConvertDevicePathToDrivePath(rawPath);
                if (!string.IsNullOrEmpty(converted))
                {
                    finalPath = converted;
                }

                finalPath = PathResolver.NormalizePath(finalPath);
            }
            catch { /* Keep original on failure */ }
            return finalPath;
        }

        private bool IsValidAppPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            // Strucural filtering
            if (!path.Contains('\\') && !PathResolver.IsSystemApplication(path))
            {
                return false;
            }

            return true;
        }

        private string ResolveServiceName(string appPath, string currentService, string pid)
        {
            if (!string.IsNullOrEmpty(currentService))
            {
                return currentService;
            }

            if (Path.GetFileName(appPath).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(pid) &&
                pid != "0")
            {
                string resolved = SystemDiscoveryService.GetServicesByPID(pid);
                _logAction($"[EventListener] svchost.exe detected. PID: {pid}, Resolved: '{resolved}'");
                return resolved;
            }
            return string.Empty;
        }

        private bool IsNoisyService(string serviceName)
        {
            if (string.IsNullOrEmpty(serviceName))
            {
                return false;
            }

            // Do NOT ignore Dhcp or Dnscache. 
            return serviceName.Equals("Ssdpsrv", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<bool> TryApplyWildcardMatchAsync(string appPath, string serviceName, WildcardRule rule)
        {
            // A block wildcard only suppresses notifications; it needs no concrete rule.
            if (!rule.Action.StartsWith("Allow", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var backgroundTasks = BackgroundTaskService;
            if (backgroundTasks == null)
            {
                return false;
            }

            return await backgroundTasks.ApplyWildcardMatchAsync(new ApplyWildcardMatchPayload
            {
                AppPath = appPath,
                ServiceName = serviceName,
                Rule = rule
            });
        }

        private async Task<bool> CheckAutoAllowTrustedAsync(string appPath, string direction, string sourceUserSid)
        {
            bool checkWhitelist = _appSettings.AutoAllowWhitelistedPublishers;
            bool checkOsTrust = _appSettings.AutoAllowSystemSignedApps;

            if (!checkWhitelist && !checkOsTrust)
            {
                return false;
            }

            return await Task.Run(() =>
            {
                if (_disposed) return false;
                if ((FirewallRuntime.IsService && IsUnsafeSourceProfile(appPath, sourceUserSid)) || IsInExcludedFolder(appPath))
                {
                    _logAction($"[AutoAllow] Skipped (excluded folder): {appPath}");
                    return false;
                }

                if (!File.Exists(appPath))
                {
                    return false;
                }

                string? matchedPublisher = null;
                string? publisherName = null;
                string? trustedPublisherName = null;

                // Path 1: user-whitelisted publishers (gated by AutoAllowWhitelistedPublishers)
                // Uses IsSignatureTrusted (not GetPublisherInfo) so that self-signed certs
                // with spoofed CNs cannot bypass the whitelist.
                if (checkWhitelist &&
                    SignatureValidationService.IsSignatureTrusted(appPath, out publisherName) &&
                    !string.IsNullOrEmpty(publisherName) &&
                    _whitelistService.IsTrusted(publisherName))
                {
                    matchedPublisher = publisherName;
                }

                // Path 2: OS-CA signature trust (gated by AutoAllowSystemSignedApps)
                if (matchedPublisher == null && checkOsTrust &&
                    SignatureValidationService.IsSignatureTrusted(appPath, out trustedPublisherName) &&
                    !string.IsNullOrEmpty(trustedPublisherName))
                {
                    matchedPublisher = trustedPublisherName;
                }

                if (matchedPublisher == null)
                {
                    _logAction($"[AutoAllow] Not trusted: {appPath} (publisher='{publisherName}', trustedPublisher='{trustedPublisherName}', whitelistCheck={checkWhitelist}, osTrustCheck={checkOsTrust})");
                    return false;
                }

                // Must have background task service to create the rule — don't suppress popup if we can't
                if (BackgroundTaskService == null)
                {
                    _logAction($"[AutoAllow] Cannot create rule (no BackgroundTaskService): {appPath}");
                    return false;
                }

                _logAction($"[AutoAllow] Auto-allowing '{matchedPublisher}': {appPath}");
                string allowAction = $"Allow ({direction})";
                var appPayload = new ApplyApplicationRulePayload
                {
                    AppPaths = [appPath],
                    Action = allowAction,
                    AutoAllowedPublisher = matchedPublisher
                };
                return !_disposed && BackgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.ApplyApplicationRule, appPayload));
            });
        }

        private bool IsInExcludedFolder(string appPath)
        {
            if (string.IsNullOrEmpty(appPath))
            {
                return false;
            }

            var excludedFolders = _appSettings.AutoAllowExclusions;
            if (excludedFolders == null || excludedFolders.Count == 0)
            {
                return false;
            }

            string? dir = Path.GetDirectoryName(appPath);
            if (dir == null)
            {
                return false;
            }

            foreach (var excludedFolder in excludedFolders)
            {
                if (string.IsNullOrEmpty(excludedFolder))
                {
                    continue;
                }

                try
                {
                    string resolved = Environment.ExpandEnvironmentVariables(excludedFolder).TrimEnd('\\') + "\\";
                    string normalizedDir = dir.TrimEnd('\\') + "\\";

                    if (normalizedDir.StartsWith(resolved, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WARN] IsInExcludedFolder failed for excluded folder '{excludedFolder}': {ex.Message}");
                }
            }

            return false;
        }

        internal static bool IsSystemProcessId(string processId)
        {
            // Event 5157 can represent the process ID as a decimal or hexadecimal pointer.
            bool hexPid = processId.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            return uint.TryParse(hexPid ? processId.AsSpan(2) : processId.AsSpan(),
                hexPid ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out uint pid) && pid == 4;
        }

        private static bool IsSystemIcmpv6ToAllNodes(
            string application, string processId, string protocol, string sourceIp, string destinationIp)
        {
            if (protocol != "58" || !PathResolver.IsSystemApplication(application) || !IsSystemProcessId(processId))
            {
                return false;
            }

            // 5157 has no dedicated ICMP type field. Match only the reported link-local
            // source and all-nodes destination pattern, without inferring a type from ports.
            if (!IPAddress.TryParse(sourceIp, out var source) || !source.IsIPv6LinkLocal ||
                !IPAddress.TryParse(destinationIp, out var destination) || !destination.IsIPv6Multicast)
            {
                return false;
            }

            destination.ScopeId = 0; // The interface zone does not change the multicast group.
            return destination.Equals(Ipv6AllNodesMulticast);
        }

        private static bool IsNetworkNoise(string remoteIp)
        {
            if (!IPAddress.TryParse(
                    remoteIp,
                    out IPAddress? address))
            {
                return false;
            }

            if (address.Equals(IPAddress.Broadcast))
            {
                return true;
            }

            byte[] bytes = address.GetAddressBytes();

            if (address.AddressFamily ==
                    System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return bytes[0] is >= 224 and <= 239;
            }

            return address.AddressFamily ==
                       System.Net.Sockets.AddressFamily.InterNetworkV6 &&
                   bytes[0] == 0xFF;
        }

        private void EnsureWfpAuditingEnabled()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "auditpol.exe",
                    Arguments = $"/set /subcategory:\"{WfpAuditSubcategoryGuid}\" /success:disable /failure:enable",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden

                };
                using var p = Process.Start(psi);
                p?.WaitForExit(1000);
            }
            catch (Exception ex)
            {
                _logAction($"[EventListener] Failed to set audit policy: {ex.Message}");
            }
        }

        private void DisableWfpAuditing()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "auditpol.exe",
                    Arguments = $"/set /subcategory:\"{WfpAuditSubcategoryGuid}\" /success:disable /failure:disable",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(1000);
                _logAction($"[EventListener] Audit policy disabled (Cleaned up).");
            }
            catch (Exception ex)
            {
                _logAction($"[EventListener] Failed to clean up audit policy: {ex.Message}");
            }
        }

        public void ClearPendingNotification(PendingConnectionViewModel pending)
        {
            if (pending.ServiceEventId == Guid.Empty)
            {
                ClearPendingNotification(pending.AppPath, pending.Direction);
                return;
            }
            foreach (var entry in _pendingNotifications)
            {
                if (entry.Value == pending.ServiceEventId)
                    _pendingNotifications.TryRemove(entry.Key, out _);
            }
        }

        public void ClearPendingNotification(string appPath, string direction)
        {
            if (string.IsNullOrEmpty(appPath) || string.IsNullOrEmpty(direction))
            {
                return;
            }

            string broadKey = $"{appPath}|{direction}";
            _pendingNotifications.TryRemove(broadKey, out _);

            string keyPrefix = broadKey + "|";
            foreach (var key in _pendingNotifications.Keys)
            {
                if (key.StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingNotifications.TryRemove(key, out _);
                }
            }
        }

        public void SnoozeNotificationsForApp(string appPath, TimeSpan duration, int? sessionId = null, string userSid = "")
        {
            if (string.IsNullOrWhiteSpace(appPath) || duration <= TimeSpan.Zero)
            {
                return;
            }

            _snoozedApps[SessionKey(appPath, sessionId, userSid)] = duration == TimeSpan.MaxValue
                ? DateTime.MaxValue
                : DateTime.UtcNow.Add(duration);
        }

        internal void IgnoreNotificationsForApp(string appPath, TimeSpan duration, int? sessionId = null, string userSid = "")
        {
            if (string.IsNullOrWhiteSpace(appPath) || duration <= TimeSpan.Zero)
            {
                return;
            }

            DateTime deadline = duration == TimeSpan.MaxValue
                ? DateTime.MaxValue
                : DateTime.UtcNow.Add(duration);
            _ignoredApps.AddOrUpdate(SessionKey(appPath, sessionId, userSid), deadline, (_, existing) => existing > deadline ? existing : deadline);
        }

        internal bool ShouldIgnoreNotification(string appPath, int? sessionId = null, string userSid = "") =>
            HasActiveSnooze(_ignoredApps, appPath) ||
            HasActiveSnooze(_ignoredApps, SessionKey(appPath, sessionId, userSid)) || _wildcardRuleService.ShouldIgnoreNotification(appPath);

        public void ClearAllSnoozes()
        {
            _snoozedApps.Clear();
            _ignoredApps.Clear();
            _logAction("[EventListener] Cleared all snoozes.");
        }

        private bool ShouldProcessEvent(string appPath, int sessionId, string userSid)
        {
            if (string.IsNullOrEmpty(appPath))
            {
                return false;
            }

            return !HasActiveSnooze(_snoozedApps, appPath) &&
                !HasActiveSnooze(_snoozedApps, SessionKey(appPath, sessionId, userSid)) &&
                !HasActiveSnooze(_ignoredApps, appPath) &&
                !HasActiveSnooze(_ignoredApps, SessionKey(appPath, sessionId, userSid)) &&
                _isLockdownEnabled();
        }

        private static string SessionKey(string appPath, int? sessionId, string userSid) =>
            sessionId.HasValue ? $"{appPath}|{sessionId.Value}|{userSid}" : appPath;

        private static bool HasActiveSnooze(ConcurrentDictionary<string, DateTime> snoozes, string key)
        {
            while (snoozes.TryGetValue(key, out DateTime snoozeUntil))
            {
                if (DateTime.UtcNow < snoozeUntil)
                {
                    return true;
                }

                if (snoozes.TryRemove(new KeyValuePair<string, DateTime>(key, snoozeUntil)))
                {
                    break;
                }
            }

            return false;
        }

        internal static bool IsUnsafeSourceProfile(string path, string userSid)
        {
            if (string.IsNullOrEmpty(userSid)) return true;
            if (userSid is "S-1-5-18" or "S-1-5-19" or "S-1-5-20") return false;
            try
            {
                using var profile = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + userSid);
                if (profile?.GetValue("ProfileImagePath") is not string root) return true;
                root = Environment.ExpandEnvironmentVariables(root);
                string[] folders = ["Downloads", "Desktop", @"AppData\Local\Temp", @"AppData\Local\Microsoft\Windows\INetCache", @"AppData\Roaming\Microsoft\Windows\Start Menu"];
                if (folders.Any(folder => path.StartsWith(Path.Combine(root, folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) return true;
                using var shell = Microsoft.Win32.Registry.Users.OpenSubKey(userSid + @"\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
                foreach (string name in new[] { "Desktop", "{374DE290-123F-4565-9164-39C4925E467B}", "Start Menu", "Cache" })
                {
                    if (shell?.GetValue(name, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) is not string value) continue;
                    value = value.Replace("%USERPROFILE%", root, StringComparison.OrdinalIgnoreCase)
                        .Replace("%LOCALAPPDATA%", Path.Combine(root, "AppData", "Local"), StringComparison.OrdinalIgnoreCase)
                        .Replace("%APPDATA%", Path.Combine(root, "AppData", "Roaming"), StringComparison.OrdinalIgnoreCase);
                    value = Environment.ExpandEnvironmentVariables(value);
                    if (value.Contains('%') || path.StartsWith(Path.TrimEndingDirectorySeparator(value) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { return true; }
        }

        private static string ParseDirectionFromCode(int directionCode)
        {
            return directionCode switch
            {
                FwpDirectionInbound => DirectionInbound,
                FwpDirectionOutbound => DirectionOutbound,
                _ => "Unknown" // Fallback, from 0/1
            };
        }

        private static string ParseDirection(string rawDirection)
        {
            if (string.IsNullOrEmpty(rawDirection))
            {
                return "Unknown";
            }

            if (rawDirection.Contains("14592") || rawDirection.Equals("Incoming", StringComparison.OrdinalIgnoreCase) || rawDirection.Equals("Inbound", StringComparison.OrdinalIgnoreCase))
            {
                return DirectionInbound;
            }

            if (rawDirection.Contains("14593") || rawDirection.Equals("Outgoing", StringComparison.OrdinalIgnoreCase) || rawDirection.Equals("Outbound", StringComparison.OrdinalIgnoreCase))
            {
                return DirectionOutbound;
            }

            return rawDirection; 
        }

        private static string GetValueFromXml(string xml, string elementName)
        {
            try
            {
                using var stringReader = new StringReader(xml);
                using var xmlReader = XmlReader.Create(stringReader, new XmlReaderSettings { ConformanceLevel = ConformanceLevel.Fragment });
                while (xmlReader.Read())
                {
                    if (xmlReader.NodeType == XmlNodeType.Element && xmlReader.Name == "Data")
                    {
                        if (xmlReader.GetAttribute("Name") == elementName)
                        {
                            if (xmlReader.IsEmptyElement)
                            {
                                return string.Empty;
                            }
                            xmlReader.Read();
                            if (xmlReader.NodeType == XmlNodeType.Text)
                            {
                                return xmlReader.Value;
                            }
                            return string.Empty;
                        }
                    }
                }
            }
            catch (XmlException ex)
            {
                Debug.WriteLine($"[XML PARSE ERROR] {ex.Message}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[UNEXPECTED XML ERROR] {ex.Message}");
            }
            return string.Empty;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _eventQueue.Writer.TryComplete();
            _eventStop.Cancel();
            Stop();
            if (_eventWorker != null)
            {
                try { _eventWorker.Wait(TimeSpan.FromSeconds(5)); }
                catch (AggregateException) { }
            }
            _eventStop.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
