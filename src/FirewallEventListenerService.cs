using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Xml;
using System.Collections.Concurrent;
using MinimalFirewall.TypedObjects;
using System.Collections.Generic;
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
        private const int EventQueueCapacity = 512;
        private const int EventWorkerCount = 4;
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

        private EventLogWatcher? _eventWatcher;
        private volatile ProcessingSession _processingSession = new();
        private Task? _eventWorkers;
        private volatile bool _disposed;
        private readonly string _currentAssemblyName;

        internal sealed class ProcessingSession
        {
            internal readonly Channel<BlockedEvent> Events = Channel.CreateBounded<BlockedEvent>(
                new BoundedChannelOptions(EventQueueCapacity) { FullMode = BoundedChannelFullMode.Wait });
            internal readonly ConcurrentDictionary<string, PendingNotification> PendingNotifications = new(StringComparer.OrdinalIgnoreCase);
            internal readonly ConcurrentDictionary<uint, Lazy<string>> ServiceLookups = new();
            internal volatile bool IsStopped;

            internal void Stop()
            {
                IsStopped = true;
                Events.Writer.TryComplete();
            }
        }

        internal sealed class PendingNotification
        {
            internal volatile bool IsPublished;
            internal Guid EventId { get; init; }
        }

        internal sealed record BlockedEvent(Dictionary<string, string> Fields, int? RawDirectionCode)
        {
            internal DateTime ObservedAt { get; init; } = DateTime.UtcNow;
            internal string this[string name] => Fields.TryGetValue(name, out string? value) ? value : string.Empty;
        }

        public FirewallActionsService? ActionsService { get; set; }
        public event Action<PendingConnectionViewModel>? PendingConnectionDetected;
        internal event Action<PendingConnectionViewModel>? BlockedConnectionReported;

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
            if (!FirewallRuntime.IsPolicyOwner || _disposed || _eventWatcher?.Enabled == true)
            {
                return;
            }

            var session = _processingSession;
            try
            {
                var query = new EventLogQuery(SecurityLogName, PathType.LogName, $"*[System[(EventID={BlockedConnectionEventId})]]");
                _eventWatcher = new EventLogWatcher(query);
                _eventWatcher.EventRecordWritten += OnEventRecordWritten;
                _eventWorkers = Task.WhenAll(Enumerable.Range(0, EventWorkerCount)
                    .Select(_ => Task.Run(() => ProcessEventsAsync(session))));

                _eventWatcher.Enabled = true;
                _logAction($"[EventListener] Event watcher started successfully (Listening for {BlockedConnectionEventId}).");
            }
            catch (EventLogException ex)
            {
                StopWatching();
                _logAction($"[EventListener ERROR] Permission denied reading Security log: {ex.Message}");
                if (FirewallRuntime.IsService)
                    throw new InvalidOperationException("The firewall service could not subscribe to the Security log.", ex);
                MessageBox.Show("Could not start firewall event listener. Please run as Administrator.", "Permission Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        public void Stop()
        {
            StopWatching();
            DisableAuditing();
        }

        private void StopWatching()
        {
            // Disposing the watcher can wait for an active callback. Release any writer
            // waiting for queue space before disposing it, without blocking on workers.
            _processingSession.Stop();
            if (_eventWatcher != null)
            {
                _eventWatcher.Dispose();
                _eventWatcher.EventRecordWritten -= OnEventRecordWritten;
                _eventWatcher = null;
                _logAction("[EventListener] Event watcher stopped and disposed.");
            }

            _processingSession = new ProcessingSession();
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
            var session = _processingSession;
            if (e.EventRecord is not { } record)
            {
                if (!session.IsStopped && e.EventException is { } error)
                {
                    _logAction($"[EventListener ERROR] Security log subscription: {error.Message}");
                }
                return;
            }

            try
            {
                BlockedEvent blockedEvent;
                using (record)
                {
                    if (session.IsStopped || !FirewallRuntime.IsPolicyOwner)
                    {
                        return;
                    }

                    blockedEvent = ParseBlockedEvent(record.ToXml()) with
                    {
                        ObservedAt = record.TimeCreated?.ToUniversalTime() ?? DateTime.UtcNow
                    };
                    if (ParseDirection(blockedEvent["Direction"]) is not (DirectionInbound or DirectionOutbound))
                    {
                        blockedEvent = blockedEvent with { RawDirectionCode = ReadRawDirection(record) };
                    }
                }

                // Keep unread events in the Windows Security log when the workers are busy.
                // Waiting here also avoids queuing a task (or retaining a native handle) per event.
                if (!session.Events.Writer.TryWrite(blockedEvent))
                {
                    session.Events.Writer.WriteAsync(blockedEvent).AsTask().GetAwaiter().GetResult();
                }
            }
            catch (ChannelClosedException) when (session.IsStopped) { }
            catch (EventLogException ex)
            {
                _logAction($"[EventListener ERROR] Could not read blocked event: {ex.Message}");
            }
        }

        private static int? ReadRawDirection(EventRecord record)
        {
            try
            {
                var properties = record.Properties;
                return properties.Count > 2 && properties[2].Value is { } value
                    ? Convert.ToInt32(value)
                    : null;
            }
            catch (Exception ex) when (ex is EventLogException or FormatException or InvalidCastException or OverflowException)
            {
                return null;
            }
        }

        internal async Task ProcessEventsAsync(ProcessingSession session)
        {
            await foreach (var blockedEvent in session.Events.Reader.ReadAllAsync())
            {
                if (session.IsStopped)
                {
                    break;
                }

                await ProcessFirewallBlockEventAsync(blockedEvent, session);
            }
        }

        internal async Task ProcessFirewallBlockEventAsync(BlockedEvent blockedEvent, ProcessingSession session)
        {
            string? notificationKey = null;
            PendingNotification? ownedNotification = null;

            try
            {
                // Parse official Event 5157 fields.
                string rawAppPath = blockedEvent["Application"];
                string sourceAddress = blockedEvent["SourceAddress"];
                string sourcePort = blockedEvent["SourcePort"];
                string destAddress = blockedEvent["DestAddress"];
                string destPort = blockedEvent["DestPort"];
                string filterRtid = blockedEvent["FilterRTID"];
                string layerRtid = blockedEvent["LayerRTID"];
                string layerId = blockedEvent["LayerId"];

                // Older field names are retained as fallbacks.
                string legacyLocalAddress = blockedEvent["LocalAddress"];
                string legacyLocalPort = blockedEvent["LocalPort"];
                string legacyRemoteAddress = blockedEvent["RemoteAddress"];
                string legacyRemotePort = blockedEvent["RemotePort"];

                if (string.IsNullOrEmpty(filterRtid))
                {
                    filterRtid = blockedEvent["FilterId"];
                }

                string primaryLayerId = !string.IsNullOrEmpty(layerRtid)
                    ? layerRtid
                    : layerId;

                // Prefer the event's explicit Direction field.
                string direction = ParseDirection(blockedEvent["Direction"]);
                int? rawDirectionCode = blockedEvent.RawDirectionCode;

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

                string protocol = blockedEvent["Protocol"];
                string filterId = filterRtid;
                string xmlServiceName = blockedEvent["ServiceName"];
                string pidStr = blockedEvent["ProcessID"];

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

                string appPath = ResolveAppPath(rawAppPath);

                // Filter system
                if (!IsValidAppPath(appPath))
                {
                    return;
                }

                if (session.IsStopped)
                {
                    return;
                }

                (int SessionId, string UserSid) target;
                if (FirewallRuntime.IsService) target = ServiceNotifications.LocateProcess(pidStr, blockedEvent.ObservedAt);
                else
                {
                    using var process = Process.GetCurrentProcess();
                    using var identity = WindowsIdentity.GetCurrent();
                    target = (process.SessionId, identity.User?.Value ?? "");
                }
                Guid eventId = FirewallRuntime.IsService ? Guid.NewGuid() : Guid.Empty;
                bool IsSnoozed() => HasActiveSnooze(_snoozedApps, appPath) ||
                    HasActiveSnooze(_snoozedApps, SessionKey(appPath, target.SessionId, target.UserSid));

                bool isServiceHost = Path.GetFileName(appPath).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase);
                notificationKey = $"{appPath}|{direction}|{target.SessionId}|{target.UserSid}";
                bool keepServiceHostHistory = isServiceHost && direction == DirectionOutbound;
                if (!keepServiceHostHistory &&
                    (IsSnoozed() ||
                     (session.PendingNotifications.TryGetValue(notificationKey, out var pending) && pending.IsPublished)))
                {
                    return;
                }

                if (!_isLockdownEnabled() || session.IsStopped || ShouldIgnoreNotification(appPath, target.SessionId, target.UserSid))
                {
                    return;
                }

                var reservation = new PendingNotification { EventId = eventId };
                if (!IsSnoozed() && session.PendingNotifications.TryAdd(notificationKey, reservation))
                {
                    ownedNotification = reservation;
                }
                else if (!keepServiceHostHistory)
                {
                    return;
                }

                serviceName = ResolveServiceName(session, isServiceHost, serviceName, pidStr);

                // Don't ignore svchost without service
                if (isServiceHost && string.IsNullOrEmpty(serviceName))
                {
                    serviceName = "Unknown Service";
                }

                // Ignore Noisy Services
                if (IsNoisyService(serviceName))
                {
                    return;
                }

                // Create pending connection context for conservative rule matching
                var pendingContext = new PendingConnectionViewModel
                {
                    ServiceEventId = eventId,
                    SourceSessionId = target.SessionId,
                    TargetSessionId = target.SessionId,
                    TargetUserSid = target.UserSid,
                    SourceUserSid = target.UserSid,
                    ObservedAt = blockedEvent.ObservedAt,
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
                    LayerId = primaryLayerId,
                    FilterOrigin = blockedEvent["FilterOrigin"].Trim(),
                    InterfaceIndex = blockedEvent["InterfaceIndex"]
                };

                firewallRulestatus existingRuleStatus = await _dataService.CheckfirewallRulestatusAsync(pendingContext);
                if (session.IsStopped)
                {
                    return;
                }

                if (existingRuleStatus == firewallRulestatus.MfwBlock)
                {
                    _logAction($"[EventListener] Suppressed popup: Existing MFW block rule matches for {appPath}");
                    return;
                }

                if (existingRuleStatus == firewallRulestatus.MfwAllow)
                {
                    // A local rule that looks applicable does not outweigh an actual WFP block.
                    // Retain outbound failures for troubleshooting without asking for another Allow.
                    if (direction == DirectionOutbound)
                    {
                        _logAction($"[EventListener] Outbound block despite an apparent allow for {appPath} " +
                            $"(service: '{serviceName}', protocol: {protocol}, remote: {remoteAddress}:{remotePort}, " +
                            $"filter origin: '{pendingContext.FilterOrigin}', filter ID: {filterId}, " +
                            $"interface index: {pendingContext.InterfaceIndex}).");
                        BlockedConnectionReported?.Invoke(pendingContext);
                    }
                    else
                    {
                        if (filterId == "0")
                        {
                            _dataService.InvalidateRuleCache();
                            SnoozeNotificationsForApp(appPath, TimeSpan.FromSeconds(10));
                        }
                        _logAction($"[EventListener] Suppressed popup: Existing MFW allow rule matches for {appPath}");
                    }
                    return;
                }

                // Another service can share the image path of a pending alert. Keep
                // its outbound block actionable from history without queuing another popup.
                if (ownedNotification == null)
                {
                    BlockedConnectionReported?.Invoke(pendingContext);
                    return;
                }

                WildcardRule? wildcard = _wildcardRuleService.Match(appPath);
                if (wildcard != null)
                {
                    if (await TryApplyWildcardMatchAsync(appPath, serviceName, wildcard))
                    {
                        if (!session.IsStopped)
                        {
                            SnoozeNotificationsForApp(appPath, TimeSpan.FromSeconds(10));
                        }
                        _logAction($"[EventListener] Suppressed popup: Wildcard rule matches for {appPath}");

                        return;
                    }

                    _logAction($"[Wildcard] Could not apply match for {appPath}; showing the blocked connection.");
                }
                else if (CheckAutoAllowTrusted(session, appPath, direction, target.UserSid))
                {
                    _logAction($"[EventListener] Suppressed popup: Auto-allowed trusted publisher for {appPath}");
                    return;
                }

                if (session.IsStopped || ShouldIgnoreNotification(appPath, target.SessionId, target.UserSid))
                {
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

                pendingContext.CommandLine = commandLine;
                pendingContext.ParentProcessId = parentPid;
                pendingContext.ParentProcessName = parentName;
                pendingContext.ProcessOwner = owner;

                _logAction($"[EventListener] Showing popup/dashboard for blocked connection: {appPath} ({direction}) to {remoteAddress}:{remotePort}");
                if (!session.IsStopped && PendingConnectionDetected is { } detected)
                {
                    detected.Invoke(pendingContext);
                    ownedNotification.IsPublished = true;
                }
            }
            catch (Exception ex)
            {
                _logAction($"[FATAL ERROR IN EVENT HANDLER] {ex.Message}");
            }
            finally
            {
                if (notificationKey != null && ownedNotification is { IsPublished: false })
                {
                    session.PendingNotifications.TryRemove(
                        new KeyValuePair<string, PendingNotification>(notificationKey, ownedNotification));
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

        private string ResolveServiceName(ProcessingSession session, bool isServiceHost, string currentService, string processId)
        {
            if (!string.IsNullOrEmpty(currentService))
            {
                return currentService;
            }

            if (!isServiceHost || SystemDiscoveryService.ParseProcessId(processId) is not { } pid)
            {
                return string.Empty;
            }

            // Share concurrent lookups for the same PID, but never cache a service list:
            // hosted services can change even while the process is still running.
            var lookup = session.ServiceLookups.GetOrAdd(pid, _ => new Lazy<string>(() =>
            {
                string resolved = SystemDiscoveryService.GetServicesByPID(processId);
                _logAction($"[EventListener] svchost.exe detected. PID: {processId}, Resolved: '{resolved}'");
                return resolved;
            }));
            try
            {
                return lookup.Value;
            }
            finally
            {
                session.ServiceLookups.TryRemove(new KeyValuePair<uint, Lazy<string>>(pid, lookup));
            }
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

        private bool CheckAutoAllowTrusted(ProcessingSession session, string appPath, string direction, string sourceUserSid)
        {
            bool checkWhitelist = _appSettings.AutoAllowWhitelistedPublishers;
            bool checkOsTrust = _appSettings.AutoAllowSystemSignedApps;

            if (!checkWhitelist && !checkOsTrust)
            {
                return false;
            }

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
            if (BackgroundTaskService is not { } backgroundTasks)
            {
                _logAction($"[AutoAllow] Cannot create rule (no BackgroundTaskService): {appPath}");
                return false;
            }

            if (session.IsStopped)
            {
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
            return backgroundTasks.EnqueueTask(new FirewallTask(FirewallTaskType.ApplyApplicationRule, appPayload));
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
            return SystemDiscoveryService.ParseProcessId(processId) == 4;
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
                    FileName = Path.Combine(Environment.SystemDirectory, "auditpol.exe"),
                    WorkingDirectory = Environment.SystemDirectory,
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
                    FileName = Path.Combine(Environment.SystemDirectory, "auditpol.exe"),
                    WorkingDirectory = Environment.SystemDirectory,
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
            var notifications = _processingSession.PendingNotifications;
            foreach (var entry in notifications)
            {
                if (entry.Value.EventId == pending.ServiceEventId)
                    notifications.TryRemove(entry);
            }
        }

        public void ClearPendingNotification(string appPath, string direction)
        {
            if (string.IsNullOrEmpty(appPath) || string.IsNullOrEmpty(direction))
            {
                return;
            }

            string broadKey = $"{appPath}|{direction}";
            var pendingNotifications = _processingSession.PendingNotifications;
            pendingNotifications.TryRemove(broadKey, out _);

            string keyPrefix = broadKey + "|";
            foreach (var key in pendingNotifications.Keys)
            {
                if (key.StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    pendingNotifications.TryRemove(key, out _);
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

        internal static BlockedEvent ParseBlockedEvent(string xml, int? rawDirectionCode = null)
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using var stringReader = new StringReader(xml);
                using var xmlReader = XmlReader.Create(stringReader, new XmlReaderSettings { ConformanceLevel = ConformanceLevel.Fragment });
                while (xmlReader.Read())
                {
                    if (xmlReader.NodeType == XmlNodeType.Element && xmlReader.Name == "Data" &&
                        xmlReader.GetAttribute("Name") is { } name && !fields.ContainsKey(name))
                    {
                        string value = string.Empty;
                        if (!xmlReader.IsEmptyElement && xmlReader.Read() && xmlReader.NodeType == XmlNodeType.Text)
                        {
                            value = xmlReader.Value;
                        }
                        fields.Add(name, value);
                    }
                }
            }
            catch (XmlException ex)
            {
                Debug.WriteLine($"[XML PARSE ERROR] {ex.Message}");
            }
            return new BlockedEvent(fields, rawDirectionCode);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            try { _eventWorkers?.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
            GC.SuppressFinalize(this);
        }
    }
}
