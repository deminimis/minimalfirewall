using System.Management;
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
        private ManagementEventWatcher? _watcher;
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

        public void Start()
        {
            if (!FirewallRuntime.IsPolicyOwner) return;
            if (_isStarted)
            {
                return;
            }

            try
            {
                var scope = new ManagementScope(@"root\StandardCimv2");
                // Listen for rule change
                var query = new WqlEventQuery(
                    "SELECT * FROM __InstanceOperationEvent WITHIN 3 " +
                    "WHERE TargetInstance ISA 'MSFT_NetFirewallRule' AND " +
                    "(__Class = '__InstanceCreationEvent' OR __Class = '__InstanceModificationEvent' OR __Class = '__InstanceDeletionEvent')");

                _watcher = new ManagementEventWatcher(scope, query);
                _watcher.EventArrived += OnFirewallRuleChangeEvent;
                _watcher.Start();
                _isStarted = true;
            }
            catch (ManagementException ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SENTRY ERROR] Failed to start WMI watcher: {ex.Message}");
            }
        }

        public void Stop()
        {
            // Events are not tracked while stopped, so the next scan must rebuild the baseline.
            ResetBaseline();

            if (!_isStarted || _watcher == null)
            {
                return;
            }

            try
            {
                _watcher.EventArrived -= OnFirewallRuleChangeEvent;
                _watcher.Stop();
                _watcher.Dispose();
            }
            catch (ManagementException ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SENTRY ERROR] Failed to stop WMI watcher: {ex.Message}");
            }
            finally
            {
                _watcher = null;
                _isStarted = false;
            }
        }

        private void OnFirewallRuleChangeEvent(object sender, EventArrivedEventArgs e)
        {
            try
            {
                // Release unmanaged COM handles immediately
                using var newEvent = e.NewEvent;
                var eventClass = newEvent.ClassPath.ClassName;

                using var targetInstance = (ManagementBaseObject)newEvent["TargetInstance"];

                string ruleName = targetInstance["InstanceID"]?.ToString() ?? string.Empty;
                string grouping = targetInstance["DisplayGroup"]?.ToString() ?? string.Empty;

                if (string.IsNullOrEmpty(ruleName) || IsMfwRule(grouping))
                {
                    return;
                }

                ChangeType type = eventClass switch
                {
                    "__InstanceCreationEvent" => ChangeType.New,
                    "__InstanceModificationEvent" => ChangeType.Modified,
                    "__InstanceDeletionEvent" => ChangeType.Deleted,
                    _ => ChangeType.Modified
                };

                lock (_scanLock)
                {
                    _pendingChanges.Enqueue((ruleName, type));
                }
                RuleSetChanged?.Invoke();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SENTRY ERROR] Failed to parse WMI event: {ex.Message}");
            }
        }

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
                            Rule = new AdvancedRuleViewModel { Name = changeEvent.Name }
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
