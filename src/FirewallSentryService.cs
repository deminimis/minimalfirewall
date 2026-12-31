using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.IO;
using MinimalFirewall.TypedObjects;
using System.Collections.Generic;
using System;
using System.Threading;
using NetFwTypeLib;

namespace MinimalFirewall
{
    public partial class FirewallSentryService : IDisposable
    {
        private readonly FirewallRuleService firewallService;
        private readonly AppSettings _appSettings;
        // Windows keeps one value per local firewall rule here. A registry notification costs
        // nothing while no rule changes; the former WMI query read every rule every 3 seconds.
        private const string RulesKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        private const int RegNotifyChangeLastSet = 0x4;
        private const int RegNotifyThreadAgnostic = 0x10000000;
        private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

        internal readonly record struct KnownRule(string Name, string Group, int ContentHash);

        private readonly object _sync = new();
        private readonly AutoResetEvent _signal = new(false);
        private RegistryKey? _key;
        private RegisteredWaitHandle? _wait;
        private System.Threading.Timer? _settle;
        private Dictionary<string, KnownRule> _known = [];
        private bool _isStarted = false;

        // Lightweight incremental queue
        private readonly object _scanLock = new();
        private readonly Queue<(string Name, ChangeType Type)> _pendingChanges = new();
        private bool _isFirstScan = true;
        private int _baselineVersion;

        public event Action? RuleSetChanged;

        public void ResetBaseline()
        {
            lock (_scanLock)
            {
                _isFirstScan = true;
                _pendingChanges.Clear();
                _baselineVersion++;
            }
        }

        public FirewallSentryService(
    FirewallRuleService firewallService,
    AppSettings appSettings)
        {
            this.firewallService = firewallService;
            _appSettings = appSettings;
        }

        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle hKey, bool watchSubtree, int notifyFilter, SafeWaitHandle hEvent, bool asynchronous);

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int SHLoadIndirectString(string source, [Out] char[] buffer, int length, IntPtr reserved);

        public void Start()
        {
            lock (_sync)
            {
                if (_isStarted)
                {
                    return;
                }

                _isStarted = true;
                _settle = new System.Threading.Timer(_ => ReadChanges());
                _wait = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) => Schedule(SettleDelay),
                    null, Timeout.InfiniteTimeSpan, executeOnlyOnce: false);

                if (Arm())
                {
                    _known = ReadRules(_key!);
                }
                else
                {
                    Schedule(RetryDelay);
                }
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (_isStarted)
                {
                    _isStarted = false;
                    _wait?.Unregister(null);
                    _settle?.Dispose();
                    _key?.Dispose();
                    _wait = null;
                    _settle = null;
                    _key = null;
                    _known = [];
                }
            }

            // Events are not tracked while stopped, so the next scan must rebuild the baseline.
            ResetBaseline();
        }

        private void Schedule(TimeSpan delay)
        {
            lock (_sync)
            {
                _settle?.Change(delay, Timeout.InfiniteTimeSpan);
            }
        }

        // A notification fires once, so it is armed again before each read: a later change signals again.
        // A policy reset can delete the key, so a failed attempt opens it again.
        private bool Arm()
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    _key ??= Registry.LocalMachine.OpenSubKey(RulesKey);
                    if (_key != null && RegNotifyChangeKeyValue(_key.Handle, false,
                        RegNotifyChangeLastSet | RegNotifyThreadAgnostic, _signal.SafeWaitHandle, true) == 0)
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    Debug.WriteLine($"[SENTRY ERROR] Failed to watch the firewall rules: {ex.Message}");
                }

                _key?.Dispose();
                _key = null;
            }

            return false;
        }

        private void ReadChanges()
        {
            bool changed = false;

            lock (_sync)
            {
                if (!_isStarted)
                {
                    return;
                }

                try
                {
                    if (!Arm())
                    {
                        Schedule(RetryDelay);
                        return;
                    }

                    var current = ReadRules(_key!);
                    lock (_scanLock)
                    {
                        foreach (var change in FindChanges(_known, current))
                        {
                            _pendingChanges.Enqueue(change);
                            changed = true;
                        }
                    }
                    _known = current;
                }
                catch (IOException ex)
                {
                    // The key was deleted while it was read.
                    Debug.WriteLine($"[SENTRY ERROR] Failed to read the firewall rules: {ex.Message}");
                    Schedule(RetryDelay);
                }
            }

            if (changed)
            {
                RuleSetChanged?.Invoke();
            }
        }

        private static Dictionary<string, KnownRule> ReadRules(RegistryKey key)
        {
            var rules = new Dictionary<string, KnownRule>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in key.GetValueNames())
            {
                if (key.GetValue(id) is string text)
                {
                    rules[id] = ParseRule(text);
                }
            }
            return rules;
        }

        // Format: v2.33|Action=Allow|Active=TRUE|...|Name=Display name|EmbedCtxt=Group|
        internal static KnownRule ParseRule(string text)
        {
            string name = string.Empty;
            string group = string.Empty;
            foreach (var range in text.AsSpan().Split('|'))
            {
                var field = text.AsSpan()[range];
                if (field.StartsWith("Name=", StringComparison.Ordinal))
                {
                    name = field[5..].ToString();
                }
                else if (field.StartsWith("EmbedCtxt=", StringComparison.Ordinal))
                {
                    group = field[10..].ToString();
                }
            }
            return new KnownRule(name, group, text.GetHashCode());
        }

        internal static List<(string Name, ChangeType Type)> FindChanges(
            Dictionary<string, KnownRule> previous,
            Dictionary<string, KnownRule> current)
        {
            var changes = new List<(string Name, ChangeType Type)>();

            foreach (var (id, rule) in current)
            {
                bool existed = previous.TryGetValue(id, out var old);
                if ((existed && old == rule) || rule.Name.Length == 0 || IsMfwRule(rule.Group))
                {
                    continue;
                }

                if (existed && old.Name != rule.Name)
                {
                    AddRemoval(old);
                    existed = false;
                }

                changes.Add((rule.Name, existed ? ChangeType.Modified : ChangeType.New));
            }

            foreach (var (id, rule) in previous)
            {
                if (!current.ContainsKey(id))
                {
                    AddRemoval(rule);
                }
            }

            return changes;

            // Rules can share a name, and the audit list holds one entry per name.
            void AddRemoval(KnownRule rule)
            {
                if (rule.Name.Length > 0 && !IsMfwRule(rule.Group) &&
                    !current.Values.Any(other => other.Name == rule.Name && !IsMfwRule(other.Group)))
                {
                    changes.Add((rule.Name, ChangeType.Deleted));
                }
            }
        }

        // The firewall API resolves names such as "@FirewallAPI.dll,-29257", but a deleted rule can no longer be read there.
        private static string ResolveName(string name)
        {
            if (!name.StartsWith('@'))
            {
                return name;
            }

            var buffer = new char[1024];
            return SHLoadIndirectString(name, buffer, buffer.Length, IntPtr.Zero) == 0
                ? new string(buffer, 0, Array.IndexOf(buffer, '\0'))
                : name;
        }

        // IsBaseline reports a full scan, whose result replaces the known rule list instead of updating it.
        internal (List<FirewallRuleChange> Changes, bool IsBaseline) CheckForChanges(IProgress<int>? progress)
        {
            int version;
            bool fullScan;
            (string Name, ChangeType Type)[] events = [];
            lock (_scanLock)
            {
                version = _baselineVersion;
                fullScan = _isFirstScan;
                if (!fullScan)
                {
                    events = _pendingChanges.ToArray();
                    _pendingChanges.Clear();
                }
            }

            if (fullScan)
            {
                var baseline = PerformFullBaselineScan(progress);
                lock (_scanLock)
                {
                    if (_baselineVersion == version)
                    {
                        _isFirstScan = false;
                    }
                }
                return (baseline, true);
            }

            return (ReadIncrementalChanges(events, progress), false);
        }

        private List<FirewallRuleChange> ReadIncrementalChanges(
            (string Name, ChangeType Type)[] events, IProgress<int>? progress)
        {
            var changes = new List<FirewallRuleChange>(events.Length);
            INetFwPolicy2? policy = null;
            INetFwRules? rules = null;
            try
            {
                for (int i = 0; i < events.Length; i++)
                {
                    var changeEvent = events[i];
                    progress?.Report((i * 100) / events.Length);
                    if (changeEvent.Type == ChangeType.Deleted)
                    {
                        changes.Add(new FirewallRuleChange
                        {
                            Type = ChangeType.Deleted,
                            Rule = new AdvancedRuleViewModel { Name = ResolveName(changeEvent.Name) }
                        });
                        continue;
                    }

                    INetFwRule2? comRule = null;
                    try
                    {
                        policy ??= FirewallRuleService.GetLocalPolicy();
                        rules ??= policy?.Rules;
                        comRule = rules?.Item(changeEvent.Name) as INetFwRule2;
                        if (comRule == null)
                        {
                            continue;
                        }

                        var ruleVm = FirewallDataService.CreateAdvancedRuleViewModel(comRule);
                        var changeObj = new FirewallRuleChange { Type = changeEvent.Type, Rule = ruleVm };
                        EnrichWithPublisher(changeObj, ruleVm.ApplicationName);
                        changes.Add(changeObj);
                    }
                    catch (FileNotFoundException)
                    {
                        Debug.WriteLine($"[SENTRY WARN] Rule '{changeEvent.Name}' no longer exists.");
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[SENTRY ERROR] Could not read rule '{changeEvent.Name}': {ex.Message}");
                    }
                    finally
                    {
                        if (comRule != null)
                        {
                            Marshal.ReleaseComObject(comRule);
                        }
                    }
                }
            }
            finally
            {
                if (rules != null)
                {
                    Marshal.ReleaseComObject(rules);
                }
                if (policy != null)
                {
                    Marshal.ReleaseComObject(policy);
                }
            }

            progress?.Report(100);
            return changes;
        }

        private List<FirewallRuleChange> PerformFullBaselineScan(IProgress<int>? progress)
        {
            var changes = new List<FirewallRuleChange>();
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (policyType == null)
            {
                return changes;
            }

            var firewallPolicy = (INetFwPolicy2?)Activator.CreateInstance(policyType);
            INetFwRules? comRules = null;
            try
            {
                comRules = firewallPolicy?.Rules;
                if (comRules == null)
                {
                    return changes;
                }
                int totalRules = comRules.Count;
                if (totalRules == 0) { progress?.Report(100); return changes; }

                int processedRules = 0;
                foreach (INetFwRule2 rule in comRules)
                {
                    processedRules++;
                    progress?.Report((processedRules * 100) / totalRules);

                    if (rule == null)
                    {
                        continue;
                    }

                    try
                    {
                        string ruleName = rule.Name;
                        if (string.IsNullOrEmpty(ruleName) || IsMfwRule(rule.Grouping))
                        {
                            continue;
                        }

                        var ruleVm = FirewallDataService.CreateAdvancedRuleViewModel(rule);
                        var changeObj = new FirewallRuleChange { Type = ChangeType.New, Rule = ruleVm };
                        EnrichWithPublisher(changeObj, ruleVm.ApplicationName);
                        changes.Add(changeObj);
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(rule);
                    }
                }
            }
            finally
            {
                if (comRules != null)
                {
                    Marshal.ReleaseComObject(comRules);
                }

                if (firewallPolicy != null)
                {
                    Marshal.ReleaseComObject(firewallPolicy);
                }
            }
            return changes;
        }

        private void EnrichWithPublisher(
    FirewallRuleChange changeObj,
    string? appPath)
        {
            // Do not verify anything unless the user has enabled at least one feature that requires it.
            if (!_appSettings.AutoAllowWhitelistedPublishers &&
                !_appSettings.AutoAllowSystemSignedApps)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(appPath))
            {
                return;
            }

            if (string.Equals(
                appPath,
                "System",
                StringComparison.OrdinalIgnoreCase))
            {
                changeObj.Publisher = "Microsoft Corporation (System)";
                return;
            }

            try
            {
                string expandedPath =
                    Environment.ExpandEnvironmentVariables(appPath.Trim());

                if (File.Exists(expandedPath) &&
                    SignatureValidationService.GetPublisherInfo(
                        expandedPath,
                        out string? publisher))
                {
                    changeObj.Publisher = publisher ?? string.Empty;
                }
            }
            catch
            {
                // Ignore invalid paths/permission  
            }
        }

        private static bool IsMfwRule(string grouping)
        {
            if (string.IsNullOrEmpty(grouping))
            {
                return false;
            }

            return grouping.EndsWith(MFWConstants.firewallRulesuffix) ||
                   grouping == MFWConstants.MainRuleGroup ||
                   grouping == MFWConstants.WildcardRuleGroup;
        }

        public void Dispose()
        {
            Stop();
            GC.SuppressFinalize(this);
        }
    }
}
