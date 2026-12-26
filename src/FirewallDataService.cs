using NetFwTypeLib;
using System.IO;
using System.Linq;
using MinimalFirewall.TypedObjects;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MinimalFirewall
{
    public enum firewallRulestatus { None, MfwAllow, MfwBlock }

    public class FirewallDataService(FirewallRuleService firewallRuleService, WildcardRuleService wildcardRuleService, UwpService uwpService, RuleTimestampService ruleTimestampService)
    {
        [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHLoadIndirectString(string pszSource, System.Text.StringBuilder pszOutBuf, uint cchOutBuf, IntPtr ppvReserved);
        private readonly FirewallRuleService _firewallRuleService = firewallRuleService;
        private readonly WildcardRuleService _wildcardRuleService = wildcardRuleService;
        private readonly UwpService _uwpService = uwpService;
        private readonly RuleTimestampService _ruleTimestampService = ruleTimestampService;
        private readonly SlidingCache _localCache = new();
        private readonly object _eventRulesLock = new();
        private readonly Func<Task<List<AdvancedRuleViewModel>>>? _loadEventRules;
        private Task<EventRuleIndex>? _eventRulesRefresh;
        private long _eventRulesGeneration;
        private long _eventRulesRefreshGeneration;
        private const string ServicesCacheKey = "ServicesList";
        private const string AllFirewallRulesCacheKey = "AllFirewallRulesList";
        private const string AggregatedRulesCacheKey = "AggregatedRulesList";
        private const string EventMatchRulesCacheKey = "EventMatchRulesList";
        private static readonly char[] _separators = [',', ' '];

        private sealed record AggregatedRuleSnapshot(
            List<AdvancedRuleViewModel> Source, List<AggregatedRuleViewModel> Rules);

        internal FirewallDataService(WildcardRuleService wildcardRuleService,
            Func<Task<List<AdvancedRuleViewModel>>> loadEventRules)
            : this(null!, wildcardRuleService, null!, null!)
        {
            _loadEventRules = loadEventRules;
        }

        public void ClearAggregatedRulesCache()
        {
            _localCache.Remove(AggregatedRulesCacheKey);
        }

        public void InvalidateRuleCache()
        {
            _localCache.Remove(AllFirewallRulesCacheKey);
            _localCache.Remove(AggregatedRulesCacheKey);
            lock (_eventRulesLock)
            {
                _localCache.Remove(EventMatchRulesCacheKey);
                _eventRulesGeneration++;
            }
        }

        public List<ServiceViewModel> GetCachedServicesWithExePaths()
        {
            if (_localCache.TryGetValue(ServicesCacheKey, out List<ServiceViewModel>? services) && services != null)
            {
                return services;
            }

            services = SystemDiscoveryService.GetServicesWithExePaths();
            _localCache.Set(ServicesCacheKey, services, TimeSpan.FromMinutes(10));
            return services;
        }

        public List<UwpApp> LoadUwpAppsFromCache()
        {
            return _uwpService.LoadUwpAppsFromCache();
        }

        private Task<List<AdvancedRuleViewModel>> FetchAllFirewallRulesAsync(CancellationToken token)
        {
            return Task.Run(() =>
            {
                // process and immediately destroys the COM object.
                var firewallRules = FirewallRuleService.GetAllRulesMapped(CreateAdvancedRuleViewModel);

                if (token.IsCancellationRequested)
                {
                    return [];
                }

                // Stamp first-seen times, prune stale entries, persist if dirty.
                // First refresh after install treats all observed rules as baseline (Unknown).
                var now = DateTime.UtcNow;
                bool isBaseline = _ruleTimestampService.IsBaselineSession;
                var activeNames = new List<string>(firewallRules.Count);
                foreach (var rule in firewallRules)
                {
                    if (string.IsNullOrEmpty(rule.Name))
                    {
                        continue;
                    }

                    rule.DateAdded = _ruleTimestampService.EnsureStamped(rule.Name, now, isBaseline);
                    activeNames.Add(rule.Name);
                }
                _ruleTimestampService.PruneTo(activeNames);
                _ruleTimestampService.Flush();
                if (isBaseline)
                {
                    _ruleTimestampService.EndBaselineSession();
                }

                return firewallRules;
            }, token);
        }

        private static string MergeDistinct(IEnumerable<string> items)
        {
            var distinctItems = items
                .Where(p => !string.IsNullOrWhiteSpace(p) && p != "*")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return distinctItems.Count > 0
                ? string.Join(", ", distinctItems)
                : "*";
        }

        public async Task<List<AdvancedRuleViewModel>>
            GetAllFirewallRulesAsync(CancellationToken token)
        {
            if (_localCache.TryGetValue(
                AllFirewallRulesCacheKey,
                out List<AdvancedRuleViewModel>? cached) &&
                cached != null)
            {
                return cached;
            }

            var result = await FetchAllFirewallRulesAsync(token);

            if (!token.IsCancellationRequested)
            {
                _localCache.Set(
                    AllFirewallRulesCacheKey,
                    result,
                    TimeSpan.FromMinutes(10));
            }

            return result;
        }

        private async Task<EventRuleIndex> LoadEventRuleIndexAsync()
        {
            var rules = await (_loadEventRules?.Invoke() ?? FetchAllFirewallRulesAsync(CancellationToken.None))
                .ConfigureAwait(false);
            return new EventRuleIndex(rules);
        }

        private async Task<EventRuleIndex> GetEventMatchRulesAsync()
        {
            while (true)
            {
                Task<EventRuleIndex> refresh;
                long refreshGeneration;
                lock (_eventRulesLock)
                {
                    if (_localCache.TryGetValue(EventMatchRulesCacheKey, out EventRuleIndex? cached) &&
                        cached != null)
                    {
                        return cached;
                    }

                    // Let an invalidated scan finish before starting its replacement.
                    if (_eventRulesRefresh == null)
                    {
                        _eventRulesRefreshGeneration = _eventRulesGeneration;
                        _eventRulesRefresh = LoadEventRuleIndexAsync();
                    }
                    refresh = _eventRulesRefresh;
                    refreshGeneration = _eventRulesRefreshGeneration;
                }

                EventRuleIndex rules;
                try
                {
                    rules = await refresh;
                }
                catch
                {
                    lock (_eventRulesLock)
                    {
                        if (_eventRulesRefresh == refresh)
                        {
                            _eventRulesRefresh = null;
                        }
                        if (refreshGeneration != _eventRulesGeneration)
                        {
                            continue;
                        }
                    }
                    throw;
                }

                lock (_eventRulesLock)
                {
                    if (_eventRulesRefresh == refresh)
                    {
                        _eventRulesRefresh = null;
                        if (refreshGeneration == _eventRulesGeneration)
                        {
                            _localCache.Set(EventMatchRulesCacheKey, rules, TimeSpan.FromSeconds(15));
                            return rules;
                        }
                    }
                }
            }
        }

        private static string NormalizeRuleKey(string? value)
        {
            return string.IsNullOrWhiteSpace(value)
                ? string.Empty
                : value.Trim().ToUpperInvariant();
        }

        private static string NormalizeRulePathKey(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            if (path == "*" || path.StartsWith('@'))
            {
                return path.ToUpperInvariant();
            }

            string normalizedPath = PathResolver.NormalizePath(path);

            return normalizedPath
                .Trim()
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
        }

        public async Task<List<AggregatedRuleViewModel>> GetAggregatedRulesAsync(
            CancellationToken token, IProgress<int>? progress = null, List<AdvancedRuleViewModel>? allFirewallRules = null)
        {
            if (_localCache.TryGetValue(AggregatedRulesCacheKey,
                    out AggregatedRuleSnapshot? cached) && cached != null &&
                (allFirewallRules == null || ReferenceEquals(cached.Source, allFirewallRules)))
            {
                progress?.Report(100);
                return cached.Rules;
            }

            allFirewallRules ??= await GetAllFirewallRulesAsync(token);
            if (token.IsCancellationRequested)
            {
                return [];
            }

            var aggregatedRules = await Task.Run(() =>
            {
                int totalRules = allFirewallRules.Count;
                if (totalRules == 0)
                {
                    progress?.Report(100);
                    return [];
                }

                // Keep each domain rule separate so its domains, ports and addresses stay together.
                var ruleGroups = allFirewallRules
                    .Where(r => r.IsEnabled)
                    .GroupBy(r => (
                        Grouping: NormalizeRuleKey(r.Grouping),
                        ApplicationName: NormalizeRulePathKey(r.ApplicationName),
                        ServiceName: NormalizeRuleKey(r.ServiceName),
                        r.Protocol,
                        DomainRule: r.HasDomainTag ? r : null))
                    .ToList();

                var aggRules = new List<AggregatedRuleViewModel>();
                int processedCount = 0;

                foreach (var group in ruleGroups)
                {
                    if (token.IsCancellationRequested)
                    {
                        return [];
                    }

                    var groupList = group.ToList();
                    aggRules.Add(CreateAggregatedViewModelForRuleGroup(groupList));
                    processedCount += groupList.Count;
                    progress?.Report((processedCount * 100) / totalRules);
                }

                // Translate UWP names 
                var uwpApps = LoadUwpAppsFromCache();
                foreach (var agg in aggRules)
                {
                    if (agg.Type == RuleType.UWP)
                    {
                        var firstRule = agg.UnderlyingRules.FirstOrDefault();
                        string? resolvedName = null;

                        // Ask Windows to natively translate the internal ms-resource string (e.g., gets "Live Captions" instead of "Livtop")
                        var resourceStrings = new[] { agg.Description, agg.Grouping, firstRule?.Description, firstRule?.Grouping };
                        foreach (var resString in resourceStrings)
                        {
                            if (!string.IsNullOrWhiteSpace(resString) && resString.StartsWith("@{"))
                            {
                                var outBuf = new System.Text.StringBuilder(1024);
                                if (SHLoadIndirectString(resString, outBuf, (uint)outBuf.Capacity, IntPtr.Zero) == 0)
                                {
                                    resolvedName = outBuf.ToString();
                                    break; 
                                }
                            }
                        }

                        // Use Windows name if available
                        if (!string.IsNullOrWhiteSpace(resolvedName) && !resolvedName.StartsWith("@"))
                        {
                            agg.Name = resolvedName;
                            continue;
                        }

                        // Fallback to cache and name-stripping 
                        var identifiers = new List<string> { agg.Name, agg.Grouping, agg.Description };
                        if (firstRule != null)
                        {
                            identifiers.Add(firstRule.Name);
                            if (!string.IsNullOrEmpty(firstRule.ApplicationName) && !firstRule.ApplicationName.StartsWith("S-1-15-2"))
                            {
                                identifiers.Add(firstRule.ApplicationName);
                            }
                        }

                        UwpApp? matchedApp = null;

                        foreach (var id in identifiers)
                        {
                            if (string.IsNullOrWhiteSpace(id)) continue;

                            string rawPackageString = id.Replace("@{", "").Split('?')[0].Trim('}');
                            if (string.IsNullOrWhiteSpace(rawPackageString) || rawPackageString == "*") continue;

                            matchedApp = uwpApps.FirstOrDefault(u =>
                            {
                                if (string.IsNullOrEmpty(u.PackageFamilyName)) return false;
                                if (string.Equals(u.PackageFamilyName, rawPackageString, StringComparison.OrdinalIgnoreCase)) return true;

                                string uwpBase = u.PackageFamilyName.Split('_')[0];
                                string uwpHash = u.PackageFamilyName.Split('_').Last();

                                return rawPackageString.StartsWith(uwpBase, StringComparison.OrdinalIgnoreCase) &&
                                       rawPackageString.EndsWith(uwpHash, StringComparison.OrdinalIgnoreCase);
                            });

                            if (matchedApp != null) break;
                        }

                        if (matchedApp != null && !string.IsNullOrWhiteSpace(matchedApp.Name))
                        {
                            agg.Name = matchedApp.Name;
                        }
                        else
                        {
                            string fallback = identifiers.FirstOrDefault(i => i != null && i.Contains('_'))?.Replace("@{", "")?.Split('?')[0]?.Trim('}') ?? agg.Name;
                            if (fallback.Contains('_'))
                            {
                                agg.Name = fallback.Split('_')[0];
                            }
                        }
                    }
                }

                progress?.Report(100);
                return aggRules.OrderBy(r => r.Name).ToList();
            }, token);

            if (token.IsCancellationRequested)
            {
                return [];
            }

            _localCache.Set(AggregatedRulesCacheKey,
                new AggregatedRuleSnapshot(allFirewallRules, aggregatedRules), TimeSpan.FromMinutes(5));

            return aggregatedRules;
        }

        private static AggregatedRuleViewModel CreateAggregatedViewModelForRuleGroup(List<AdvancedRuleViewModel> group)
        {
            var firstRule = group[0];
            var commonName = GetCommonName(group);
            if (string.IsNullOrEmpty(commonName) || commonName.StartsWith('@'))
            {
                commonName = firstRule.Grouping ?? string.Empty;
            }

            var aggRule = new AggregatedRuleViewModel
            {
                Name = commonName,
                ApplicationName = firstRule.ApplicationName ?? string.Empty,
                ServiceName = firstRule.ServiceName ?? string.Empty,
                Protocol = firstRule.Protocol,
                ProtocolName = GetProtocolName(firstRule.Protocol),
                Type = DetermineRuleType(firstRule),
                UnderlyingRules = [.. group],
                IsEnabled = group.TrueForAll(r => r.IsEnabled),
                Profiles = firstRule.Profiles,
                Grouping = firstRule.Grouping ?? "",
                Description = firstRule.Description ?? "",
                DateAdded = group.Where(r => r.DateAdded.HasValue).Min(r => (DateTime?)r.DateAdded),
                AutoAllowedPublisher = group.Select(r => r.AutoAllowedPublisher).FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? ""
            };

            bool hasInAllow = group.Exists(r => r.Status == "Allow" && r.Direction.HasFlag(Directions.Incoming));
            bool hasOutAllow = group.Exists(r => r.Status == "Allow" && r.Direction.HasFlag(Directions.Outgoing));
            bool hasInBlock = group.Exists(r => r.Status == "Block" && r.Direction.HasFlag(Directions.Incoming));
            bool hasOutBlock = group.Exists(r => r.Status == "Block" && r.Direction.HasFlag(Directions.Outgoing));

            aggRule.InboundStatus = hasInAllow ? "Allow" : (hasInBlock ? "Block" : "-");
            if (hasInAllow && hasInBlock)
            {
                aggRule.InboundStatus = "Allow, Block";
            }

            aggRule.OutboundStatus = hasOutAllow ? "Allow" : (hasOutBlock ? "Block" : "-");
            if (hasOutAllow && hasOutBlock)
            {
                aggRule.OutboundStatus = "Allow, Block";
            }

            aggRule.LocalPorts = MergeDistinct(group.Select(r => r.LocalPorts));
            aggRule.RemotePorts = MergeDistinct(group.Select(r => r.RemotePorts));
            aggRule.LocalAddresses = MergeDistinct(group.Select(r => r.LocalAddresses));
            aggRule.RemoteAddresses = MergeDistinct(group.Select(r => r.RemoteAddresses));

            return aggRule;
        }

        private static string GetCommonName(List<AdvancedRuleViewModel> group)
        {
            if (group.Count == 0)
            {
                return string.Empty;
            }

            if (group.Count == 1)
            {
                return group[0].Name ?? string.Empty;
            }

            var names = group.Select(r => r.Name ?? string.Empty).ToList();
            string first = names[0];
            int commonPrefixLength = first.Length;

            foreach (string name in names.Skip(1))
            {
                commonPrefixLength = Math.Min(commonPrefixLength, name.Length);
                for (int i = 0; i < commonPrefixLength; i++)
                {
                    if (first[i] != name[i])
                    {
                        commonPrefixLength = i;
                        break;
                    }
                }
            }

            string commonPrefix = first[..commonPrefixLength].Trim();
            if (commonPrefix.EndsWith('-') || commonPrefix.EndsWith('('))
            {
                commonPrefix = commonPrefix[..^1].Trim();
            }

            return string.IsNullOrEmpty(commonPrefix) ? (group[0].Grouping ?? string.Empty) : commonPrefix;
        }


        private static RuleType DetermineRuleType(AdvancedRuleViewModel rule)
        {
            if ((rule.Description != null && rule.Description.StartsWith(MFWConstants.UwpDescriptionPrefix, StringComparison.Ordinal)) ||
                 (rule.ApplicationName != null && rule.ApplicationName.StartsWith('@')) ||
                (rule.Name != null && rule.Name.StartsWith('@')))
            {
                return RuleType.UWP;
            }

            if (!string.IsNullOrEmpty(rule.ServiceName) && rule.ServiceName != "*")
            {
                return RuleType.Service;
            }

            if (!string.IsNullOrEmpty(rule.ApplicationName) && rule.ApplicationName != "*")
            {
                bool hasSpecifics = (!string.IsNullOrEmpty(rule.LocalPorts) && rule.LocalPorts != "*") ||
                                     (!string.IsNullOrEmpty(rule.RemotePorts) && rule.RemotePorts != "*") ||
                                     (!string.IsNullOrEmpty(rule.LocalAddresses) && rule.LocalAddresses != "*") ||
                                     (!string.IsNullOrEmpty(rule.RemoteAddresses) && rule.RemoteAddresses != "*");
                return hasSpecifics ? RuleType.Advanced : RuleType.Program;
            }
            return RuleType.Advanced;
        }

        private static string GetStr(string? val, string def) => string.IsNullOrEmpty(val) ? def : val;

        public async Task<firewallRulestatus> CheckfirewallRulestatusAsync(
          PendingConnectionViewModel pending)
        {
            if (!Enum.TryParse<Directions>(
                    pending.Direction,
                    true,
                    out var eventDirection) ||
                eventDirection is not
                    (Directions.Incoming or Directions.Outgoing))
            {
                Debug.WriteLine(
                    $"[CheckMfwRuleStatus] Invalid direction: {pending.Direction}");
                return firewallRulestatus.None;
            }

            if (!int.TryParse(pending.Protocol, out int eventProtocol) ||
                eventProtocol is < 0 or > 255)
            {
                Debug.WriteLine(
                    $"[CheckMfwRuleStatus] Invalid protocol: {pending.Protocol}");
                return firewallRulestatus.None;
            }

            string eventApp = string.IsNullOrWhiteSpace(pending.AppPath)
                ? string.Empty
                : PathResolver.NormalizePath(pending.AppPath);

            HashSet<string>? eventServices = GetEventServices(
                pending.ServiceName);

            var ruleIndex = await GetEventMatchRulesAsync();

            bool foundAllow = false;
            int? activeProfiles = null;

            foreach (AdvancedRuleViewModel rule in ruleIndex.GetCandidates(eventApp, eventServices))
            {
                if (!rule.IsEnabled ||
                    !rule.Direction.HasFlag(eventDirection) ||
                    !ProtocolMatches(rule.Protocol, eventProtocol) ||
                    !RuleRestrictionsCoverEvent(
                        rule,
                        pending,
                        eventProtocol))
                {
                    continue;
                }

                if (!RuleCanBeProvenFrom5157(rule, eventProtocol))
                {
                    continue;
                }

                if (!rule.Profiles.Equals(
                        "All",
                        StringComparison.OrdinalIgnoreCase))
                {
                    activeProfiles ??=
                        FirewallRuleService.GetCurrentProfileTypes();

                    if (!CoversProfiles(
                            rule.Profiles,
                            activeProfiles.Value))
                    {
                        Debug.WriteLine(
                            $"[CheckMfwRuleStatus] Rule '{rule.Name}' " +
                            $"profiles '{rule.Profiles}' do not cover " +
                            $"active profiles {activeProfiles.Value}.");

                        continue;
                    }
                }

                if (rule.Status.Equals(
                        "Block",
                        StringComparison.OrdinalIgnoreCase))
                {
                    Debug.WriteLine(
                        $"[CheckMfwRuleStatus] Matching block rule " +
                        $"'{rule.Name}' covers {pending.AppPath}.");

                    return firewallRulestatus.MfwBlock;
                }

                if (rule.Status.Equals(
                        "Allow",
                        StringComparison.OrdinalIgnoreCase))
                {
                    foundAllow = true;

                    Debug.WriteLine(
                        $"[CheckMfwRuleStatus] Matching allow rule " +
                        $"'{rule.Name}' covers {pending.AppPath}.");
                }
            }

            if (foundAllow)
            {
                return firewallRulestatus.MfwAllow;
            }

            Debug.WriteLine(
                $"[CheckMfwRuleStatus] No proven match for " +
                $"{pending.AppPath}; notification remains eligible.");

            return firewallRulestatus.None;
        }

        private static HashSet<string>? GetEventServices(
    string? serviceNames)
        {
            if (string.IsNullOrWhiteSpace(serviceNames) ||
                serviceNames.Equals(
                    "Unknown Service",
                    StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            HashSet<string> services = serviceNames
                .Split(
                    _separators,
                    StringSplitOptions.RemoveEmptyEntries |
                    StringSplitOptions.TrimEntries)
                .Where(service =>
                    !service.Equals(
                        "Unknown Service",
                        StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return services.Count == 0 ? null : services;
        }

        private sealed class EventRuleIndex
        {
            private readonly List<AdvancedRuleViewModel> _rules;
            private readonly Dictionary<string, Dictionary<string, List<int>>> _byExecutable =
                new(StringComparer.OrdinalIgnoreCase);

            public EventRuleIndex(List<AdvancedRuleViewModel> rules)
            {
                _rules = rules;
                for (int index = 0; index < rules.Count; index++)
                {
                    var rule = rules[index];
                    string executable = TargetKey(rule.ApplicationName);
                    string service = TargetKey(rule.ServiceName);
                    if (executable.Length == 0 && service.Length == 0)
                    {
                        continue;
                    }

                    if (!_byExecutable.TryGetValue(executable, out var byService))
                    {
                        byService = new(StringComparer.OrdinalIgnoreCase);
                        _byExecutable.Add(executable, byService);
                    }
                    if (!byService.TryGetValue(service, out var bucket))
                    {
                        bucket = [];
                        byService.Add(service, bucket);
                    }
                    bucket.Add(index);
                }
            }

            private static string TargetKey(string? target) =>
                string.IsNullOrWhiteSpace(target) || target == "*" ? string.Empty : target;

            public IEnumerable<AdvancedRuleViewModel> GetCandidates(string executable, HashSet<string>? services)
            {
                using var buckets = GetBuckets(executable, services).GetEnumerator();
                if (!buckets.MoveNext())
                {
                    yield break;
                }

                var first = buckets.Current;
                IEnumerable<int> candidates = first;
                if (buckets.MoveNext())
                {
                    // Preserve firewall enumeration order when targets overlap.
                    var combined = new List<int>(first);
                    do
                    {
                        combined.AddRange(buckets.Current);
                    } while (buckets.MoveNext());
                    combined.Sort();
                    candidates = combined;
                }

                foreach (int index in candidates)
                {
                    yield return _rules[index];
                }
            }

            private IEnumerable<List<int>> GetBuckets(string executable, HashSet<string>? services)
            {
                if (executable.Length != 0)
                {
                    foreach (var bucket in GetServiceBuckets(executable, services))
                    {
                        yield return bucket;
                    }
                }
                // An empty executable key holds service-only rules.
                foreach (var bucket in GetServiceBuckets(string.Empty, services))
                {
                    yield return bucket;
                }
            }

            private IEnumerable<List<int>> GetServiceBuckets(string executable, HashSet<string>? services)
            {
                if (!_byExecutable.TryGetValue(executable, out var byService))
                {
                    yield break;
                }
                if (byService.TryGetValue(string.Empty, out var executableOnly))
                {
                    yield return executableOnly;
                }
                if (services != null)
                {
                    foreach (string service in services)
                    {
                        if (byService.TryGetValue(service, out var bucket))
                        {
                            yield return bucket;
                        }
                    }
                }
            }
        }

        // False when a limit cannot be checked against the connection, so the user is asked instead.
        internal static bool WildcardCoversConnection(
            WildcardRule rule,
            PendingConnectionViewModel pending)
        {
            if (!int.TryParse(pending.Protocol, out int protocol))
            {
                protocol = -1;
            }

            return ProtocolMatches(rule.Protocol, protocol) &&
                Covers(rule.LocalPorts, pending.LocalPort, PortMatches) &&
                Covers(rule.RemotePorts, pending.RemotePort, PortMatches) &&
                Covers(rule.RemoteAddresses, pending.RemoteAddress,
                    (ruleValue, eventValue) => AddressMatches(ruleValue, eventValue, allowLocalSubnet: true));
        }

        private static bool ProtocolMatches(
            int ruleProtocol,
            int eventProtocol)
        {
            return ruleProtocol == 256 ||
                   ruleProtocol == eventProtocol;
        }

        private static bool RuleRestrictionsCoverEvent(
            AdvancedRuleViewModel rule,
            PendingConnectionViewModel pending,
            int eventProtocol)
        {
            if (eventProtocol is 6 or 17)
            {
                if (!Covers(
                        rule.LocalPorts,
                        pending.LocalPort,
                        PortMatches) ||
                    !Covers(
                        rule.RemotePorts,
                        pending.RemotePort,
                        PortMatches))
                {
                    return false;
                }
            }

            bool allowLocalSubnet =
                  IsMfwRule(rule);

            return
                Covers(
                    rule.LocalAddresses,
                    pending.LocalAddress,
                    (ruleValue, eventValue) =>
                        AddressMatches(
                            ruleValue,
                            eventValue,
                            allowLocalSubnet)) &&
                Covers(
                    rule.RemoteAddresses,
                    pending.RemoteAddress,
                    (ruleValue, eventValue) =>
                        AddressMatches(
                            ruleValue,
                            eventValue,
                            allowLocalSubnet));
        }

        private static bool RuleCanBeProvenFrom5157(
            AdvancedRuleViewModel rule,
            int eventProtocol)
        {
            // This event context does not identify a package SID.
            if (!string.IsNullOrWhiteSpace(rule.LocalAppPackageId) ||
                FirewallPackageScope.IsTagged(rule.Description))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(rule.InterfaceTypes) &&
                !rule.InterfaceTypes.Equals(
                    "All",
                    StringComparison.OrdinalIgnoreCase))
            {
                Debug.WriteLine(
                    $"[CheckMfwRuleStatus] Rule '{rule.Name}' has " +
                    $"interface restriction '{rule.InterfaceTypes}', " +
                    "which Event 5157 does not prove.");

                return false;
            }

            if (eventProtocol is 1 or 58 &&
                !IsAny(rule.IcmpTypesAndCodes))
            {
                Debug.WriteLine(
                    $"[CheckMfwRuleStatus] Rule '{rule.Name}' has " +
                    $"ICMP restrictions '{rule.IcmpTypesAndCodes}', " +
                    "which this Event 5157 context does not prove.");

                return false;
            }

            return true;
        }

        private static bool IsAny(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ||
                   value.Trim() == "*";
        }

        private static bool Covers(
            string? ruleValues,
            string? eventValue,
            Func<string, string, bool> matches)
        {
            if (IsAny(ruleValues))
            {
                return true;
            }

            if (IsAny(eventValue))
            {
                return false;
            }

            return ruleValues!
                .Split(
                    _separators,
                    StringSplitOptions.RemoveEmptyEntries |
                    StringSplitOptions.TrimEntries)
                .Any(ruleValue =>
                    matches(ruleValue, eventValue!.Trim()));
        }
        private static bool PortMatches(
            string rulePort,
            string eventPort)
        {
            if (!ushort.TryParse(
                    eventPort.Trim(),
                    out ushort eventPortNumber) ||
                !PortRange.TryParse(
                    rulePort.Trim(),
                    out PortRange? range))
            {
                return false;
            }

            return range.Contains(eventPortNumber);
        }

        internal static bool CoversProfiles(
            string? ruleProfiles,
            int activeProfiles)
        {
            const int knownProfiles =
                (int)NET_FW_PROFILE_TYPE2_
                    .NET_FW_PROFILE2_DOMAIN |
                (int)NET_FW_PROFILE_TYPE2_
                    .NET_FW_PROFILE2_PRIVATE |
                (int)NET_FW_PROFILE_TYPE2_
                    .NET_FW_PROFILE2_PUBLIC;

            int activeMask = activeProfiles & knownProfiles;

            if (activeMask == 0)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(ruleProfiles))
            {
                return false;
            }

            if (ruleProfiles.Trim().Equals(
                    "All",
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            int ruleMask = 0;

            foreach (string profile in ruleProfiles.Split(
                         ',',
                         StringSplitOptions.RemoveEmptyEntries |
                         StringSplitOptions.TrimEntries))
            {
                ruleMask |= profile.ToUpperInvariant() switch
                {
                    "DOMAIN" =>
                        (int)NET_FW_PROFILE_TYPE2_
                            .NET_FW_PROFILE2_DOMAIN,

                    "PRIVATE" =>
                        (int)NET_FW_PROFILE_TYPE2_
                            .NET_FW_PROFILE2_PRIVATE,

                    "PUBLIC" =>
                        (int)NET_FW_PROFILE_TYPE2_
                            .NET_FW_PROFILE2_PUBLIC,

                    _ => 0
                };
            }

            return ruleMask != 0 &&
                   (ruleMask & activeMask) == activeMask;
        }

        private static bool AddressMatches(
            string ruleAddress,
            string eventAddress,
            bool allowLocalSubnet)
        {
            if (!IPAddress.TryParse(
                    eventAddress.Trim(),
                    out IPAddress? eventIp))
            {
                return false;
            }

            eventIp = RemoveScopeId(eventIp);

            if (ruleAddress.Equals(
                    "LocalSubnet",
                    StringComparison.OrdinalIgnoreCase))
            {
                return allowLocalSubnet &&
                       IsOnLocalSubnet(eventIp);
            }

            return IPAddressRange.TryParse(
                       ruleAddress.Trim(),
                       out IPAddressRange? range) &&
                   range.Contains(eventIp);
        }
        private static IPAddress RemoveScopeId(IPAddress address)
        {
            return address.AddressFamily == AddressFamily.InterNetworkV6 &&
                   address.ScopeId != 0
                ? new IPAddress(address.GetAddressBytes())
                : address;
        }

        private static bool IsOnLocalSubnet(IPAddress address)
        {
            if (IPAddress.IsLoopback(address))
            {
                return true;
            }

            foreach (NetworkInterface adapter in
                     NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in
                         adapter.GetIPProperties().UnicastAddresses)
                {
                    IPAddress localAddress =
                        RemoveScopeId(unicast.Address);

                    if (localAddress.AddressFamily != address.AddressFamily)
                    {
                        continue;
                    }

                    int prefixLength = unicast.PrefixLength;
                    int maximumPrefixLength =
                        address.AddressFamily == AddressFamily.InterNetwork
                            ? 32
                            : 128;

                    if (prefixLength is < 0 ||
                        prefixLength > maximumPrefixLength)
                    {
                        continue;
                    }

                    if (PrefixMatches(
                            localAddress,
                            address,
                            prefixLength))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsMfwRule(
            AdvancedRuleViewModel rule)
        {
            return
                rule.Grouping.EndsWith(
                    MFWConstants.firewallRulesuffix,
                    StringComparison.OrdinalIgnoreCase) ||
                rule.Grouping.Equals(
                    MFWConstants.MainRuleGroup,
                    StringComparison.OrdinalIgnoreCase) ||
                rule.Grouping.Equals(
                    MFWConstants.WildcardRuleGroup,
                    StringComparison.OrdinalIgnoreCase) ||
                rule.Grouping.Equals(
                    "Minimal Firewall",
                    StringComparison.OrdinalIgnoreCase) ||
                rule.Grouping.Equals(
                    "Minimal Firewall (Wildcard)",
                    StringComparison.OrdinalIgnoreCase);
        }

        private static bool PrefixMatches(
            IPAddress first,
            IPAddress second,
            int prefixLength)
        {
            byte[] firstBytes = first.GetAddressBytes();
            byte[] secondBytes = second.GetAddressBytes();

            if (firstBytes.Length != secondBytes.Length)
            {
                return false;
            }

            int wholeBytes = prefixLength / 8;
            int remainingBits = prefixLength % 8;

            for (int i = 0; i < wholeBytes; i++)
            {
                if (firstBytes[i] != secondBytes[i])
                {
                    return false;
                }
            }

            if (remainingBits == 0)
            {
                return true;
            }

            int mask = 0xFF << (8 - remainingBits);
            return (firstBytes[wholeBytes] & mask) ==
                   (secondBytes[wholeBytes] & mask);
        }


        public void ClearCaches()
        {
            _localCache.Remove(ServicesCacheKey);
            InvalidateRuleCache();
        }


        public static AdvancedRuleViewModel CreateAdvancedRuleViewModel(INetFwRule2 rule)
        {
            // Read COM properties once to avoid repeated interop calls
            var rawAppName = rule.ApplicationName;
            var rawProtocol = rule.Protocol;

            string appName = string.IsNullOrEmpty(rawAppName) ? string.Empty : rawAppName;
            string rawDescription = rule.Description ?? "N/A";
            string autoAllowedPublisher = string.Empty;
            if (rawDescription.StartsWith(MFWConstants.AutoAllowPublisherPrefix, StringComparison.OrdinalIgnoreCase))
            {
                int endIdx = rawDescription.IndexOf(']', MFWConstants.AutoAllowPublisherPrefix.Length);
                if (endIdx > 0)
                {
                    autoAllowedPublisher = rawDescription.Substring(MFWConstants.AutoAllowPublisherPrefix.Length, endIdx - MFWConstants.AutoAllowPublisherPrefix.Length);
                }
                rawDescription = string.Empty;
            }

            return new AdvancedRuleViewModel
            {
                Name = rule.Name ?? "Unnamed Rule",
                Description = rawDescription,
                IsEnabled = rule.Enabled,
                Status = rule.Action == NET_FW_ACTION_.NET_FW_ACTION_ALLOW ? "Allow" : "Block",
                Direction = (Directions)rule.Direction,
                ApplicationName = appName == "*" ? "*" : PathResolver.NormalizePath(appName),
                LocalAppPackageId = FirewallPackageScope.Read(rule),
                LocalPorts = GetStr(rule.LocalPorts, "*"),
                RemotePorts = GetStr(rule.RemotePorts, "*"),
                Protocol = (int)rawProtocol,
                ProtocolName = GetProtocolName(rawProtocol),
                ServiceName = GetStr(rule.serviceName, string.Empty) == "*" ? string.Empty : GetStr(rule.serviceName, string.Empty),
                LocalAddresses = GetStr(rule.LocalAddresses, "*"),
                RemoteAddresses = GetStr(rule.RemoteAddresses, "*"),
                Profiles = GetProfileString(rule.Profiles),
                Grouping = rule.Grouping ?? string.Empty,
                InterfaceTypes = rule.InterfaceTypes ?? "All",
                IcmpTypesAndCodes = rule.IcmpTypesAndCodes ?? "",
                AutoAllowedPublisher = autoAllowedPublisher
            };
        }

        private static string GetProtocolName(int protocolValue)
        {
            return protocolValue switch
            {
                6 => "TCP",
                17 => "UDP",
                1 => "ICMPv4",
                58 => "ICMPv6",
                2 => "IGMP",
                256 => "Any",
                _ => protocolValue.ToString(),
            };
        }


        private static string GetProfileString(int profiles)
        {
            if (profiles == (int)NET_FW_PROFILE_TYPE2_.NET_FW_PROFILE2_ALL)
            {
                return "All";
            }

            List<string> profileNames = [];
            if ((profiles & (int)NET_FW_PROFILE_TYPE2_.NET_FW_PROFILE2_DOMAIN) != 0)
            {
                profileNames.Add("Domain");
            }

            if ((profiles & (int)NET_FW_PROFILE_TYPE2_.NET_FW_PROFILE2_PRIVATE) != 0)
            {
                profileNames.Add("Private");
            }

            if ((profiles & (int)NET_FW_PROFILE_TYPE2_.NET_FW_PROFILE2_PUBLIC) != 0)
            {
                profileNames.Add("Public");
            }

            return string.Join(", ", profileNames);
        }
    }
}
