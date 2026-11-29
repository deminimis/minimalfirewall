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
        private const string SecurityLogName = "Security";
        private const string WfpAuditSubcategoryGuid = "{0CCE9226-69AE-11D9-BED3-505054503030}";

        // WFP Raw Direction Codes (Culture Invariant)
        // 0 is always Inbound, 1 is always Outbound, regardless of Windows Language.
        private const int FwpDirectionInbound = 0;
        private const int FwpDirectionOutbound = 1;

        private const string DirectionInboundCode = "%%14592";
        private const string DirectionOutboundCode = "%%14593";
        private const string DirectionInbound = "Incoming";
        private const string DirectionOutbound = "Outgoing";
        private readonly FirewallDataService _dataService;
        private readonly WildcardRuleService _wildcardRuleService;
        private readonly Func<bool> _isLockdownEnabled;
        private readonly AppSettings _appSettings;
        private readonly PublisherWhitelistService _whitelistService;
        public BackgroundFirewallTaskService? BackgroundTaskService { get; set; }
        private readonly Action<string> _logAction;

        private readonly ConcurrentDictionary<string, DateTime> _snoozedApps = new(StringComparer.OrdinalIgnoreCase);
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
                string rawAppPath = GetValueFromXml(xmlContent, "Application");
                string layerId = GetValueFromXml(xmlContent, "LayerRTID");

                // Direction extraction using LayerId (bypasses OS language localization issues)
                if (layerId == "48" || layerId == "50")
                {
                    direction = DirectionOutbound;
                }
                else if (layerId == "44" || layerId == "46")
                {
                    direction = DirectionInbound;
                }
                else if (rawDirectionCode.HasValue)
                {
                    direction = ParseDirectionFromCode(rawDirectionCode.Value);
                }
                else
                {
                    direction = ParseDirection(GetValueFromXml(xmlContent, "Direction"));
                }

                string sourceAddress = GetValueFromXml(xmlContent, "SourceAddress");
                string sourcePort = GetValueFromXml(xmlContent, "SourcePort");
                string destAddress = GetValueFromXml(xmlContent, "DestAddress");
                string destPort = GetValueFromXml(xmlContent, "DestPort");

                string remoteAddress = direction == DirectionInbound ? sourceAddress : destAddress;
                string remotePort = direction == DirectionInbound ? sourcePort : destPort;
                string protocol = GetValueFromXml(xmlContent, "Protocol");
                string filterId = GetValueFromXml(xmlContent, "FilterRTID");
                string xmlServiceName = GetValueFromXml(xmlContent, "ServiceName");
                string pidStr = GetValueFromXml(xmlContent, "ProcessID");

                // filter noise (e.g. broadcasts, multicasts)
                if (IsNetworkNoise(remoteAddress))
                {
                    return;
                }

                string serviceName = (xmlServiceName == "N/A" || string.IsNullOrEmpty(xmlServiceName)) ?
                                     string.Empty : xmlServiceName;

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

                firewallRulestatus existingRuleStatus = await _dataService.CheckfirewallRulestatusAsync(appPath, serviceName, direction);
                if (_disposed)
                {
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }
                if (existingRuleStatus == firewallRulestatus.MfwBlock)
                {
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
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }

                if (CheckWildcardMatch(appPath, serviceName))
                {
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }

                if (await CheckAutoAllowTrustedAsync(appPath, direction, target.UserSid))
                {
                    _pendingNotifications.TryRemove(notificationKey, out _);
                    return;
                }
                if (_disposed)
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

                var pendingVm = new PendingConnectionViewModel
                {
                    ServiceEventId = eventId,
                    SourceSessionId = target.SessionId,
                    TargetSessionId = target.SessionId,
                    TargetUserSid = target.UserSid,
                    SourceUserSid = target.UserSid,
                    ObservedAt = observedAt,
                    ProcessId = pidStr,
                    CommandLine = commandLine,
                    ParentProcessId = parentPid,
                    ParentProcessName = parentName,
                    ProcessOwner = owner,
                    AppPath = appPath,
                    Direction = direction,
                    ServiceName = serviceName,
                    Protocol = protocol,
                    RemotePort = remotePort,
                    RemoteAddress = remoteAddress,
                    FilterId = filterId,
                    LayerId = layerId
                };

                PendingConnectionDetected?.Invoke(pendingVm);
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
            if (!path.Contains('\\') && !path.Equals("System", StringComparison.OrdinalIgnoreCase))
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

        private bool CheckWildcardMatch(string appPath, string serviceName)
        {
            var matchingRule = _wildcardRuleService.Match(appPath);
            if (matchingRule != null)
            {
                if (matchingRule.Action.StartsWith("Allow", StringComparison.OrdinalIgnoreCase) && ActionsService != null)
                {
                    ActionsService.ApplyWildcardMatch(appPath, serviceName, matchingRule);
                }
                return true;
            }
            return false;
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

        private bool IsNetworkNoise(string remoteIp)
        {
            if (string.IsNullOrEmpty(remoteIp))
            {
                return false;
            }

            // Filter out Broadcasts 
            if (remoteIp == "255.255.255.255")
            {
                return true;
            }

            // Filter out Multicasts
            if (remoteIp.StartsWith("224.") || remoteIp.StartsWith("239."))
            {
                return true;
            }

            // Filter out IPv6 Multicasts 
            if (remoteIp.StartsWith("ff", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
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

        public void ClearPendingNotification(string appPath, string direction, string remoteAddress, string remotePort, string protocol)
        {
            ClearPendingNotification(appPath, direction);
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

            string key = sessionId.HasValue ? $"{appPath}|{sessionId.Value}|{userSid}" : appPath;
            _snoozedApps[key] = duration == TimeSpan.MaxValue
                ? DateTime.MaxValue
                : DateTime.UtcNow.Add(duration);
        }

        public void ClearAllSnoozes()
        {
            _snoozedApps.Clear();
            _logAction("[EventListener] Cleared all snoozes.");
        }

        private bool ShouldProcessEvent(string appPath, int sessionId, string userSid)
        {
            if (string.IsNullOrEmpty(appPath))
            {
                return false;
            }

            foreach (string key in new[] { appPath, $"{appPath}|{sessionId}|{userSid}" })
            {
                if (_snoozedApps.TryGetValue(key, out DateTime snoozeUntil))
                {
                    if (DateTime.UtcNow < snoozeUntil) return false;

                    _snoozedApps.TryRemove(key, out _);
                }
            }

            return _isLockdownEnabled();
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
