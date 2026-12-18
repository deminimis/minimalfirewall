using NetFwTypeLib;
using System.Data;
using System.IO;
using MinimalFirewall.TypedObjects;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System;
using System.Threading;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace MinimalFirewall
{
    public partial class FirewallActionsService(
        FirewallRuleService firewallService,
        UserActivityLogger activityLogger,
        FirewallEventListenerService eventListenerService,
        FirewallSentryService sentryService,
        PublisherWhitelistService whitelistService,
        WildcardRuleService wildcardRuleService,
        FirewallDataService dataService) : IDisposable
    {
        public FirewallSentryService SentryService => sentryService;

        private readonly PublisherWhitelistService _whitelistService = whitelistService;
        private readonly TemporaryRuleManager _temporaryRuleManager = new();
        private readonly WildcardRuleService _wildcardRuleService = wildcardRuleService;
        private readonly FirewallDataService _dataService = dataService;

        

        // Timer cleanup management
        private readonly ConcurrentDictionary<string, System.Threading.Timer> _temporaryRuleTimers = new();
        private bool _disposed;

        // COM Type caching for performance
        private static readonly Type? FwRuleType = Type.GetTypeFromProgID("HNetCfg.FWRule");
        private static readonly Type? FwPolicyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
        private const string CryptoRuleName = "Minimal Firewall System - Certificate Checks";
        private const string DhcpRuleName = "Minimal Firewall System - DHCP Client";
        private const string BlockAllOutboundRuleName = "Minimal Firewall System - Block All Outbound";
        private const string BlockAllInboundRuleName = "Minimal Firewall System - Block All Inbound";
        private const string TemporaryRulePrefix = "MFW - Temp Allow - ";
        private const string TemporaryAllowAllRulePrefix = TemporaryRulePrefix + "All Outbound - ";

        public BackgroundFirewallTaskService? BackgroundTaskService { get; set; }

        public LockdownGuard LockdownGuard { get; } = new(activityLogger);

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    foreach (var timer in _temporaryRuleTimers.Values)
                    {
                        timer.Dispose();
                    }
                    _temporaryRuleTimers.Clear();
                    LockdownGuard.Dispose();
                }
                _disposed = true;
            }
        }

        public void CleanupTemporaryRulesOnStartup()
        {
            FirewallRuntime.EnsurePolicyWriter();
            // An allow-all rule belongs only to the process session that created it
            try
            {
                RemoveTemporaryAllowAllRules();
            }
            catch (Exception ex) when (
                ex is COMException or
                InvalidOperationException or
                UnauthorizedAccessException)
            {
                activityLogger.LogException(
                    "CleanupTemporaryAllowAllRulesOnStartup",
                    ex);
            }

            var expiredRules = _temporaryRuleManager.GetExpiredRules();

            if (expiredRules.Count != 0)
            {
                var ruleNamesToRemove = expiredRules.Keys.ToList();

                try
                {
                    FirewallRuleService.DeleteRulesByName(ruleNamesToRemove);

                    foreach (var ruleName in ruleNamesToRemove)
                    {
                        _temporaryRuleManager.Remove(ruleName);

                        if (_temporaryRuleTimers.TryRemove(
                                ruleName,
                                out var timer))
                        {
                            timer.Dispose();
                        }
                    }

                    activityLogger.LogDebug(
                        $"Cleaned up {ruleNamesToRemove.Count} " +
                        "expired temporary rules on startup.");
                }
                catch (Exception ex) when (
                    ex is COMException or
                    InvalidOperationException or
                    UnauthorizedAccessException)
                {
                    // Keep the tracking records so cleanup can retry next startup
                    activityLogger.LogException(
                        "CleanupTemporaryRulesOnStartup",
                        ex);
                }
            }

            // Re-arm temporary rules that remain active after an application restart
            foreach (var (ruleName, expiryUtc) in
                     _temporaryRuleManager.GetActiveRules())
            {
                if (_temporaryRuleTimers.ContainsKey(ruleName))
                {
                    continue;
                }

                TimeSpan remaining = expiryUtc - DateTime.UtcNow;

                if (remaining < TimeSpan.Zero)
                {
                    remaining = TimeSpan.Zero;
                }

                try
                {
                    SetupRuleTimer(ruleName, remaining);
                }
                catch (Exception ex) when (
                    ex is ArgumentException or
                    ArgumentOutOfRangeException or
                    InvalidOperationException)
                {
                    activityLogger.LogException(
                        $"Re-arm temporary rule timer '{ruleName}'",
                        ex);
                }
            }
        }

        // The allow-all rule disables lockdown for every program, so it must not
        // survive an application exit or a restart.
        private int _allowAllExitHookInstalled;
        private int _allowAllOperationInProgress;

        private void EnsureAllowAllRemovedOnExit()
        {
            if (Interlocked.Exchange(ref _allowAllExitHookInstalled, 1) == 0)
            {
                Application.ApplicationExit += (_, _) =>
                {
                    try
                    {
                        RemoveTemporaryAllowAllRules();
                    }
                    catch (Exception ex)
                    {
                        // Application shutdown must continue even if firewall cleanup fails.
                        activityLogger.LogException(
                            "RemoveTemporaryAllowAllRules on application exit",
                            ex);
                    }
                };
            }
        }

        public void RemoveTemporaryAllowAllRules()
        {
            // Inspect the actual Windows Firewall collection. The tracking file may be
            // missing, corrupt, stale, or may not have been written after rule creation.
            var firewallRuleNames =
                FirewallRuleService.GetRuleNamesByPrefix(
                    TemporaryAllowAllRulePrefix);

            // Also include tracked names so stale manager entries and timers are
            // cleaned even when their firewall rules are already gone.
            var trackedRuleNames = _temporaryRuleManager
                .GetRulesByPrefix(TemporaryAllowAllRulePrefix)
                .Keys;

            var names = firewallRuleNames
                .Concat(trackedRuleNames)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (names.Count == 0)
            {
                return;
            }

            // Delete actual firewall rules first. Do not remove tracking information
            // if deletion fails, because a later startup must be able to retry.
            if (firewallRuleNames.Count != 0)
            {
                FirewallRuleService.DeleteRulesByName(firewallRuleNames);
            }

            foreach (var name in names)
            {
                _temporaryRuleManager.Remove(name);

                if (_temporaryRuleTimers.TryRemove(name, out var timer))
                {
                    timer.Dispose();
                }
            }

            activityLogger.LogChange(
                "Temporary Rule Removed",
                $"Removed {firewallRuleNames.Count} temporary allow-all outbound rule(s).");
        }

        public void CreateTemporaryAllowAllOutbound(TimeSpan duration)
        {
            if (FirewallRuntime.UsesService)
            {
                FirewallRuntime.Client!.Execute(new() { Operation = ServiceOperation.TemporaryAllowAll, Number = checked((int)duration.TotalMinutes) });
                return;
            }
            if (!FirewallRuntime.CanQueueMutation()) return;
            FirewallRuntime.EnsurePolicyWriter();
            if (duration <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(duration),
                    "The temporary allow duration must be greater than zero.");
            }

            // Prevent repeated tray clicks from leaving overlapping allow-all rules.
            if (Interlocked.Exchange(ref _allowAllOperationInProgress, 1) != 0)
            {
                return;
            }

            string ruleName =
                $"{TemporaryAllowAllRulePrefix}{Guid.NewGuid():N}";

            bool firewallRuleCreated = false;

            try
            {
                // Replace an existing allowance instead of stacking 
                RemoveTemporaryAllowAllRules();

                BuildAndCreateRule(
                    ruleName,
                    "Temporarily allows all outbound traffic.",
                    MFWConstants.MainRuleGroup,
                    Directions.Outgoing,
                    Actions.Allow,
                    ProtocolTypes.Any.Value,
                    "",
                    "",
                    RuleType.Program);

                firewallRuleCreated = true;

                DateTime expiryUtc = DateTime.UtcNow.Add(duration);
                _temporaryRuleManager.Add(ruleName, expiryUtc);

                SetupRuleTimer(ruleName, duration);
                EnsureAllowAllRemovedOnExit();

                activityLogger.LogChange(
                    "Temporary Rule Created",
                    $"Allowed all outbound traffic for " +
                    $"{duration.TotalMinutes:0.##} minutes.");
            }
            catch (Exception ex) when (
                ex is COMException or
                InvalidOperationException or
                UnauthorizedAccessException or
                IOException or
                ArgumentOutOfRangeException)
            {
                // Roll back every part of a partial creation
                try
                {
                    if (firewallRuleCreated)
                    {
                        FirewallRuleService.DeleteRulesByName([ruleName]);
                    }
                }
                catch (Exception rollbackEx) when (
                    rollbackEx is COMException or
                    InvalidOperationException or
                    UnauthorizedAccessException)
                {
                    activityLogger.LogException(
                        $"Rollback temporary allow-all rule '{ruleName}'",
                        rollbackEx);
                }

                _temporaryRuleManager.Remove(ruleName);

                if (_temporaryRuleTimers.TryRemove(ruleName, out var timer))
                {
                    timer.Dispose();
                }

                activityLogger.LogException(
                    "CreateTemporaryAllowAllOutbound",
                    ex);

                SafeShowMessageBox(
                    "Failed to allow all outbound traffic.\n" +
                    "Any partially created rule was scheduled for cleanup.\n" +
                    "Check debug_log.txt for details.",
                    "Allow All Outbound",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                Volatile.Write(ref _allowAllOperationInProgress, 0);
            }
        }

        private static bool IsMfwRule(INetFwRule2 rule)
        {
            string grouping = rule.Grouping;
            if (string.IsNullOrEmpty(grouping))
            {
                return false;
            }

            return grouping.EndsWith(
                   MFWConstants.firewallRulesuffix,
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   grouping,
                   MFWConstants.MainRuleGroup,
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   grouping,
                   MFWConstants.WildcardRuleGroup,
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   grouping,
                   "Minimal Firewall",
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   grouping,
                   "Minimal Firewall (Wildcard)",
                   StringComparison.OrdinalIgnoreCase);
        }

        private void FindAndQueueDeleteForGeneralBlockRule(string appPath)
        {
            string normalizedAppPath = PathResolver.NormalizePath(appPath);
            var rulesToDelete = new List<string>();
            var allRules = FirewallRuleService.GetAllRules();
            try
            {
                foreach (var rule in allRules)
                {
                    if (rule == null)
                    {
                        continue;
                    }

                    // assign to local variables to avoid reading COM
                    if (rule.Protocol != 256)
                    {
                        continue;
                    }

                    if (rule.Action != NET_FW_ACTION_.NET_FW_ACTION_BLOCK)
                    {
                        continue;
                    }

                    // Do this ONLY if the primitive types match.
                    if (!IsMfwRule(rule))
                    {
                        continue;
                    }

                    if (rule.LocalPorts != "*")
                    {
                        continue;
                    }

                    if (rule.RemotePorts != "*")
                    {
                        continue;
                    }

                    string appName = rule.ApplicationName;
                    if (string.Equals(PathResolver.NormalizePath(appName), normalizedAppPath, StringComparison.OrdinalIgnoreCase))
                    {
                        rulesToDelete.Add(rule.Name);
                    }
                }
            }
            finally
            {
                foreach (var rule in allRules)
                {
                    if (rule != null)
                    {
                        Marshal.ReleaseComObject(rule);
                    }
                }
            }

            if (rulesToDelete.Count != 0)
            {
                activityLogger.LogDebug($"Auto-deleting general block rule(s) for {appPath} to apply new Allow rule: {string.Join(", ", rulesToDelete)}");
                try
                {
                    FirewallRuleService.DeleteRulesByName(rulesToDelete);
                    foreach (var name in rulesToDelete)
                    {
                        activityLogger.LogChange("Rule Auto-Deleted", name);
                    }
                }
                catch (COMException ex)
                {
                    activityLogger.LogException($"Auto-deleting rules for {appPath}", ex);
                }
            }
        }

        public void ReplaceApplicationRules(
            string appPath,
            Directions directions,
            string action)
                {
                    FirewallRuleService.ReplaceApplicationRules(
                        appPath,
                        directions,
                        action);

                    string directionText =
                        directions == (Directions.Incoming | Directions.Outgoing)
                            ? "both directions"
                            : directions == Directions.Incoming
                                ? "inbound"
                                : "outbound";

                    activityLogger.LogChange(
                        "Application Rules Replaced",
                        $"{appPath}: {directionText} replaced with {action}.");
                }

        public void ApplyApplicationRuleChange(List<string> appPaths, string action, string? wildcardSourcePath = null, string? autoAllowedPublisher = null, string remoteAddresses = "*")
        {
            if (FirewallRuntime.UsesService)
            {
                FirewallRuntime.Client!.Execute(ServiceRequest.FromTask(new FirewallTask(FirewallTaskType.ApplyApplicationRule,
                    new ApplyApplicationRulePayload { AppPaths = appPaths, Action = action, WildcardSourcePath = wildcardSourcePath, AutoAllowedPublisher = autoAllowedPublisher })));
                return;
            }
            FirewallRuntime.EnsurePolicyWriter();
            if (appPaths == null) return;

            var normalizedAppPaths = appPaths.Select(PathResolver.NormalizePath).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (action.StartsWith("Allow", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var appPath in normalizedAppPaths)
                {
                    FindAndQueueDeleteForGeneralBlockRule(appPath);
                }
            }

            foreach (var appPath in normalizedAppPaths)
            {
                if (!File.Exists(appPath) && !appPath.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) && !appPath.Contains("SystemApps", StringComparison.OrdinalIgnoreCase))
                {
                    activityLogger.LogDebug($"[Validation] Skipped creating rule for non-existent path: {appPath}");
                    continue;
                }

                var rulesToRemove = new List<string>();
                if (string.IsNullOrEmpty(wildcardSourcePath))
                {
                    if (action.Contains("Inbound") || action.Contains("(All)"))
                    {
                        rulesToRemove.AddRange(FirewallRuleService.GetRuleNamesByPathAndDirection(appPath, NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_IN));
                    }
                    if (action.Contains("Outbound") || action.Contains("(All)"))
                    {
                        rulesToRemove.AddRange(FirewallRuleService.GetRuleNamesByPathAndDirection(appPath, NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_OUT));
                    }
                }

                if (rulesToRemove.Count != 0)
                {
                    FirewallRuleService.DeleteRulesByName(rulesToRemove);
                }

                string appName = Path.GetFileNameWithoutExtension(appPath);
                void createRule(string baseName, Directions dir, Actions act)
                {
                    string description;
                    if (!string.IsNullOrEmpty(wildcardSourcePath))
                    {
                        description = $"{MFWConstants.WildcardDescriptionPrefix}{wildcardSourcePath}]";
                    }
                    else if (!string.IsNullOrEmpty(autoAllowedPublisher))
                    {
                        description = $"{MFWConstants.AutoAllowPublisherPrefix}{autoAllowedPublisher}]";
                    }
                    else
                    {
                        description = "";
                    }
                    CreateApplicationRule(baseName, appPath, dir, act, ProtocolTypes.Any.Value, description, remoteAddresses);
                }

                ApplyRuleAction(appName, action, createRule);

                activityLogger.LogChange("Rule Changed", action + " for " + appPath);
            }
        }

        private static void ProcessTcpAndUdpRules(Directions parsedDirection, Action<Directions, int, string> ruleCreationAction)
        {
            (int Code, string Suffix)[] protocols = [(6, " - TCP"), (17, " - UDP")];
            foreach (var (Code, Suffix) in protocols)
            {
                if (parsedDirection.HasFlag(Directions.Incoming))
                {
                    ruleCreationAction(Directions.Incoming, Code, Suffix);
                }
                if (parsedDirection.HasFlag(Directions.Outgoing))
                {
                    ruleCreationAction(Directions.Outgoing, Code, Suffix);
                }
            }
        }

        public void ApplyServiceRuleChange(string serviceName, string action, string? appPath = null, string remoteAddresses = "*")
        {
            if (string.IsNullOrEmpty(serviceName))
            {
                return;
            }

            if (!ParseActionString(action, out Actions parsedAction, out Directions parsedDirection))
            {
                return;
            }

            var rulesToRemove = new List<string>();
            if (parsedDirection.HasFlag(Directions.Incoming))
            {
                rulesToRemove.AddRange(FirewallRuleService.DeleteConflictingServiceRules(serviceName, (NET_FW_ACTION_)parsedAction, NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_IN));
            }
            if (parsedDirection.HasFlag(Directions.Outgoing))
            {
                rulesToRemove.AddRange(FirewallRuleService.DeleteConflictingServiceRules(serviceName, (NET_FW_ACTION_)parsedAction, NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_OUT));
            }

            ProcessTcpAndUdpRules(parsedDirection, (dir, proto, suffix) =>
            {
                string dirStr = dir == Directions.Incoming ? "In" : "Out";
                CreateServiceRule($"{serviceName} - {dirStr}{suffix}", serviceName, dir, parsedAction, proto, appPath, remoteAddresses);
            });

            activityLogger.LogChange("Service Rule Changed", action + " for " + serviceName);
        }

        public void ApplyUwpRuleChange(List<UwpApp> uwpApps, string action)
        {
            var validApps = new List<UwpApp>();
            var cachedUwpApps = _dataService.LoadUwpAppsFromCache();
            var cachedPfnSet = new HashSet<string>(cachedUwpApps.Select(a => a.PackageFamilyName), StringComparer.OrdinalIgnoreCase);

            foreach (var app in uwpApps)
            {
                if (cachedPfnSet.Contains(app.PackageFamilyName))
                {
                    validApps.Add(app);
                }
                else
                {
                    activityLogger.LogDebug($"[Validation] Skipped creating rule for non-existent UWP app: {app.Name} ({app.PackageFamilyName})");
                }
            }

            if (validApps.Count == 0)
            {
                return;
            }

            var packageFamilyNames = validApps.Select(app => app.PackageFamilyName).ToList();
            var rulesToRemove = FirewallRuleService.DeleteUwpRules(packageFamilyNames);
            foreach (var app in validApps)
            {
                void createRule(string name, Directions dir, Actions act) => CreateUwpRule(name, app.PackageFamilyName, dir, act, ProtocolTypes.Any.Value);
                ApplyRuleAction(app.Name, action, createRule);
                activityLogger.LogChange("UWP Rule Changed", action + " for " + app.Name);
            }

            if (rulesToRemove.Count != 0)
            {
                FirewallRuleService.DeleteRulesByName(rulesToRemove);
            }
        }

        private void ExecuteRuleDeletion(List<string> items, Action<List<string>> deleteAction, string logPrefix)
        {
            if (items.Count == 0)
            {
                return;
            }

            try
            {
                deleteAction(items);
                foreach (var item in items)
                {
                    activityLogger.LogChange($"{logPrefix} Deleted", item);
                }
            }
            catch (COMException ex)
            {
                activityLogger.LogException($"Delete{logPrefix.Replace(" ", "")}s for {string.Join(",", items)}", ex);
            }
        }

        public void DeleteSelectedRule(AdvancedRuleViewModel rule)
        {
            if (rule == null)
            {
                throw new InvalidOperationException(
                    "The selected rule definition was missing.");
            }

            if (!FirewallRuleService.TryDeleteExactRule(
                    rule,
                    out string errorMessage))
            {
                throw new InvalidOperationException(errorMessage);
            }

            activityLogger.LogChange(
                "Selected Rule Deleted",
                rule.Name);
        }

        public void DeleteApplicationRules(List<string> appPaths)
        {
            if (appPaths == null || appPaths.Count == 0)
            {
                return;
            }

            foreach (string appPath in appPaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                FirewallRuleService.DeleteAllRulesForApplication(appPath);

                activityLogger.LogChange(
                    "Application Rules Deleted",
                    appPath);
            }
        }

        public void DeleteUwpRules(List<string> packageFamilyNames) =>
            ExecuteRuleDeletion(
                packageFamilyNames,
                items => { FirewallRuleService.DeleteUwpRules(items); },
                "UWP Rule");

        public void DeleteAdvancedRules(List<string> ruleNames) =>
            ExecuteRuleDeletion(
                ruleNames,
                items => { FirewallRuleService.DeleteRulesByName(items); },
                "Advanced Rule");

        public void DeleteRulesForWildcard(WildcardRule wildcard)
        {
            if (wildcard == null || wildcard.IsIgnore)
            {
                return;
            }

            try
            {
                string description = GetWildcardDescription(wildcard);
                List<string> deleted =
                    FirewallRuleService.DeleteRulesByDescription(description);

                string previousDescription =
                    $"{MFWConstants.WildcardDescriptionPrefix}{GetWildcardKey(wildcard)}]";
                deleted.AddRange(FirewallRuleService.DeleteRulesByDescription(previousDescription));

                // Older rules were tagged only by folder, which can be shared by several definitions.
                if (deleted.Count == 0)
                {
                    string legacyDescription =
                        $"{MFWConstants.WildcardDescriptionPrefix}" +
                        $"{wildcard.FolderPath}]";

                    deleted =
                        FirewallRuleService.DeleteRulesByDescription(
                            legacyDescription);
                }

                activityLogger.LogChange(
                    "Wildcard Rules Deleted",
                    $"Deleted {deleted.Count} generated rule(s) for " +
                    $"{wildcard.FolderPath}");
            }
            catch (Exception ex) when (
                ex is COMException or InvalidOperationException)
            {
                activityLogger.LogException(
                    $"DeleteRulesForWildcard for {wildcard.FolderPath}",
                    ex);
                throw;
            }
        }



        // Consolidated helper for System Rules (Crypto/DHCP)
        private void ManageSystemRule(string ruleName, string description, string applicationName, string serviceName, int protocol, string remotePorts, string localPorts, bool enable,
            NET_FW_RULE_DIRECTION_ direction = NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_OUT, NET_FW_ACTION_ action = NET_FW_ACTION_.NET_FW_ACTION_ALLOW)
        {
            FirewallRuntime.EnsurePolicyWriter();
            INetFwRule2? rule = null;
            try
            {
                rule = FirewallRuleService.GetRuleByName(ruleName);
                if (enable)
                {
                    if (rule == null)
                    {
                        if (FwRuleType == null)
                        {
                            throw new InvalidOperationException("Could not load HNetCfg.FWRule type.");
                        }

                        var newRule = (INetFwRule2)Activator.CreateInstance(FwRuleType)!;

                        newRule.Name = ruleName;
                        newRule.Description = description;
                        newRule.Direction = direction;
                        newRule.Action = action;
                        newRule.Grouping = MFWConstants.MainRuleGroup;
                        newRule.Enabled = true;
                        newRule.InterfaceTypes = "All"; 
                        newRule.Protocol = protocol;

                        if (protocol == 6 || protocol == 17)
                        {
                            newRule.RemotePorts = remotePorts;
                            newRule.LocalPorts = localPorts;
                        }

                        if (!string.IsNullOrEmpty(applicationName))
                        {
                            newRule.ApplicationName = applicationName;
                        }

                        if (!string.IsNullOrEmpty(serviceName))
                        {
                            newRule.serviceName = serviceName;
                        }

                        FirewallRuleService.CreateRule(newRule);
                        activityLogger.LogDebug($"Created system rule: {ruleName}");
                    }
                    else if (!rule.Enabled)
                    {
                        rule.Enabled = true;
                        activityLogger.LogDebug($"Enabled system rule: {ruleName}");
                    }
                }
                else
                {
                    if (rule != null)
                    {
                        FirewallRuleService.DeleteRulesByName([ruleName]);
                        activityLogger.LogDebug($"Disabled/Deleted system rule: {ruleName}");
                    }
                }
            }
            catch (COMException ex)
            {
                activityLogger.LogException($"ManageSystemRule '{ruleName}' (enable: {enable})", ex);
            }
            finally
            {
                if (rule != null)
                {
                    Marshal.ReleaseComObject(rule);
                }
            }
        }

        // Block rules take precedence over allow rules in Windows Firewall, so two
        // program-less block rules cut all traffic without touching the user's rules.
        private static bool IsExpectedBlockAllRule(
            string ruleName,
            NET_FW_RULE_DIRECTION_ expectedDirection)
        {
            INetFwRule2? rule = null;

            try
            {
                rule = FirewallRuleService.GetRuleByName(ruleName);

                return rule != null &&
                       rule.Enabled &&
                       rule.Direction == expectedDirection &&
                       rule.Action == NET_FW_ACTION_.NET_FW_ACTION_BLOCK &&
                       rule.Protocol == ProtocolTypes.Any.Value &&
                       string.IsNullOrWhiteSpace(rule.ApplicationName) &&
                       string.IsNullOrWhiteSpace(rule.serviceName);
            }
            catch (COMException)
            {
                return false;
            }
            finally
            {
                if (rule != null)
                {
                    Marshal.ReleaseComObject(rule);
                }
            }
        }

        public bool IsBlockAllTrafficEnabled()
        {
            return
                IsExpectedBlockAllRule(
                    BlockAllOutboundRuleName,
                    NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_OUT) &&
                IsExpectedBlockAllRule(
                    BlockAllInboundRuleName,
                    NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_IN);
        }

        public void SetBlockAllTraffic(bool enable)
        {
            if (FirewallRuntime.UsesService)
            {
                try
                {
                    var response = FirewallRuntime.Client!.Execute(new() { Operation = ServiceOperation.SetBlockAllTraffic, Flag = enable });
                    FirewallRuntime.Client.NotifyState(response.State);
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
                catch (Exception ex)
                {
                    activityLogger.LogException("SetBlockAllTraffic", ex);
                    SafeShowMessageBox(ex.Message, "Block All Traffic", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return;
            }
            if (!FirewallRuntime.CanQueueMutation()) return;
            const string description =
                "Blocks all network traffic, including allowed programs, until " +
                "turned off from the Minimal Firewall tray menu.";

            ManageSystemRule(
                BlockAllOutboundRuleName,
                description,
                "",
                "",
                ProtocolTypes.Any.Value,
                "*",
                "*",
                enable,
                NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_OUT,
                NET_FW_ACTION_.NET_FW_ACTION_BLOCK);

            ManageSystemRule(
                BlockAllInboundRuleName,
                description,
                "",
                "",
                ProtocolTypes.Any.Value,
                "*",
                "*",
                enable,
                NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_IN,
                NET_FW_ACTION_.NET_FW_ACTION_BLOCK);

            if (IsBlockAllTrafficEnabled() != enable)
            {
                if (enable)
                {
                    // Do not leave a partial block-all configuration behind 
                    ManageSystemRule(
                        BlockAllOutboundRuleName,
                        description,
                        "",
                        "",
                        ProtocolTypes.Any.Value,
                        "*",
                        "*",
                        false);

                    ManageSystemRule(
                        BlockAllInboundRuleName,
                        description,
                        "",
                        "",
                        ProtocolTypes.Any.Value,
                        "*",
                        "*",
                        false);
                }

                SafeShowMessageBox(
                    enable
                        ? "Block All Traffic could not be fully enabled. Any partially " +
                          "created Block All rules were removed.\nCheck debug_log.txt " +
                          "for details."
                        : "Block All Traffic could not be fully disabled. One of its " +
                          "rules may still exist.\nCheck debug_log.txt for details.",
                    "Block All Traffic",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);

                return;
            }

            activityLogger.LogChange(
                "Block All Traffic",
                enable ? "Enabled" : "Disabled");
        }

        private static bool IsBlockAllRuleName(string name) =>
            string.Equals(
                name,
                BlockAllOutboundRuleName,
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                name,
                BlockAllInboundRuleName,
                StringComparison.OrdinalIgnoreCase);

        private void ManageCryptoServiceRule(bool enable)
        {
            ManageSystemRule(
                CryptoRuleName,
                "Allows Windows to check for certificate revocation online. Essential for the 'auto-allow trusted' feature in Lockdown Mode.",
                "svchost.exe",
                "CryptSvc",
                ProtocolTypes.TCP.Value,
                "80,443", // Remote
                "*",      // Local
                enable
            );
        }

        private void ManageDhcpClientRule(bool enable)
        {
            ManageSystemRule(
                DhcpRuleName,
                "Allows the DHCP Client (Dhcp) service to get an IP address from your router. Essential for network connectivity in Lockdown Mode.",
                "svchost.exe",
                "Dhcp",
                ProtocolTypes.UDP.Value,
                "67",  // Remote
                "68",  // Local
                enable
            );
        }

        // Thread-safe wrapper for MessageBox
        private static void SafeShowMessageBox(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            if (FirewallRuntime.IsService) throw new InvalidOperationException(caption + ": " + text);
            if (Application.OpenForms.Count > 0)
            {
                var form = Application.OpenForms[0];
                if (form.InvokeRequired)
                {
                    form.Invoke(new Action(() => MessageBox.Show(form, text, caption, buttons, icon)));
                    return;
                }
            }
            MessageBox.Show(text, caption, buttons, icon);
        }

        public bool ToggleLockdown()
        {
            if (FirewallRuntime.UsesService)
            {
                try
                {
                    var response = FirewallRuntime.Client!.Execute(new() { Operation = ServiceOperation.ToggleLockdown });
                    FirewallRuntime.Client.NotifyState(response.State);
                    return true;
                }
                catch (Exception ex) { activityLogger.LogException("ToggleLockdown", ex); return false; }
            }
            if (!FirewallRuntime.CanQueueMutation()) return false;
            FirewallRuntime.EnsurePolicyWriter();
            bool wasLocked =
                FirewallRuleService.GetDefaultOutboundAction() ==
                NET_FW_ACTION_.NET_FW_ACTION_BLOCK;

            bool lockDown = !wasLocked;
            var requestedAction = lockDown
                ? NET_FW_ACTION_.NET_FW_ACTION_BLOCK
                : NET_FW_ACTION_.NET_FW_ACTION_ALLOW;

            var previousAction = wasLocked
                ? NET_FW_ACTION_.NET_FW_ACTION_BLOCK
                : NET_FW_ACTION_.NET_FW_ACTION_ALLOW;

            activityLogger.LogDebug(
                $"Toggling Lockdown. Current state: " +
                $"{(wasLocked ? "Locked" : "Unlocked")}. New state: " +
                $"{(lockDown ? "Locked" : "Unlocked")}.");

            LockdownGuard.Expect(lockDown);

            void RestorePreviousState()
            {
                LockdownGuard.Expect(wasLocked);

                try
                {
                    FirewallRuleService.SetDefaultOutboundAction(previousAction);
                }
                catch (Exception ex) when (
                    ex is COMException or
                    InvalidOperationException or
                    UnauthorizedAccessException)
                {
                    activityLogger.LogException(
                        "Restore previous outbound policy",
                        ex);
                }

                try
                {
                    AdminTaskService.SetAuditPolicy(wasLocked);
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    activityLogger.LogException(
                        "Restore previous audit policy",
                        ex);
                }

                ManageCryptoServiceRule(wasLocked);
                ManageDhcpClientRule(wasLocked);
                ManageWslRules(wasLocked);
            }

            try
            {
                AdminTaskService.SetAuditPolicy(lockDown);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                activityLogger.LogException("SetAuditPolicy", ex);
            }

            ManageCryptoServiceRule(lockDown);
            ManageDhcpClientRule(lockDown);
            ManageWslRules(lockDown);

            if (lockDown &&
                !AdminTaskService.IsWfpConnectionAuditPolicyEnabled())
            {
                RestorePreviousState();

                SafeShowMessageBox(
                    "Failed to verify that Windows Security Auditing was enabled.\n\n" +
                    "The Lockdown dashboard will not be able to detect blocked " +
                    "connections.\n\n" +
                    "Potential Causes:\n" +
                    "1. A local or domain Group Policy is preventing this change.\n" +
                    "2. Other security software is blocking this action.\n\n" +
                    "The previous firewall state was restored.",
                    "Lockdown Mode Failed",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);

                activityLogger.LogDebug(
                    "Lockdown Mode failed because the audit policy could not " +
                    "be verified. The previous state was restored.");

                return false;
            }

            try
            {
                FirewallRuleService.SetDefaultOutboundAction(requestedAction);
            }
            catch (Exception ex) when (
                ex is COMException or
                InvalidOperationException or
                UnauthorizedAccessException)
            {
                activityLogger.LogException(
                    "SetDefaultOutboundAction",
                    ex);

                RestorePreviousState();

                SafeShowMessageBox(
                    "Failed to change the default outbound policy.\n" +
                    "The previous firewall state was restored.\n\n" +
                    "Check debug_log.txt for details.",
                    "Lockdown Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);

                return false;
            }

            var mismatched =
                FirewallRuleService.GetProfilesNotMatchingOutbound(
                    requestedAction);

            if (mismatched.Count > 0)
            {
                string profiles = string.Join(", ", mismatched);

                activityLogger.LogDebug(
                    $"Lockdown verification failed. Profiles not set to " +
                    $"{(lockDown ? "Block" : "Allow")}: {profiles}");

                RestorePreviousState();

                SafeShowMessageBox(
                    "The default outbound policy was not applied to these " +
                    $"profiles: {profiles}.\n\n" +
                    "A Group Policy, insufficient permissions, or other " +
                    "security software may be overriding it.\n\n" +
                    "The previous firewall state was restored.",
                    "Lockdown Mode Warning",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);

                return false;
            }

            if (lockDown)
            {
                eventListenerService.Start();
            }
            else
            {
                eventListenerService.Stop();
                ReenablefirewallRules();

                activityLogger.LogDebug(
                    "All MFW rules re-enabled upon disabling Lockdown mode.");
            }

            activityLogger.LogChange(
                "Lockdown Mode",
                lockDown ? "Enabled" : "Disabled");

            return true;
        }


        public void ManageWslRules(bool enable)
        {
            // Host-side WSL/Hyper-V prerequisites.
            ManageSystemRule(
                "Minimal Firewall System - WSL Relay (ICS)",
                "Allows Internet Connection Sharing for WSL2/Hyper-V.",
                "svchost.exe",
                "SharedAccess",
                ProtocolTypes.Any.Value,
                "*",
                "*",
                enable
            );

            ManageSystemRule(
                "Minimal Firewall System - Kernel/Hyper-V",
                "Allows System traffic required by the WSL2 virtual network.",
                "System",
                "",
                ProtocolTypes.Any.Value,
                "*",
                "*",
                enable
            );

            ManageSystemRule(
                "Minimal Firewall System - DNS Client",
                "Allows the Windows DNS Client to resolve names for WSL.",
                "svchost.exe",
                "Dnscache",
                ProtocolTypes.UDP.Value,
                "53",
                "*",
                enable
            );

            ManageSystemRule(
                "Minimal Firewall System - DNS Client (TCP)",
                "Allows TCP DNS fallback, DNS-over-HTTPS, and DNS-over-TLS.",
                "svchost.exe",
                "Dnscache",
                ProtocolTypes.TCP.Value,
                "53,443,853",
                "*",
                enable
            );

            // WSL2 networking is filtered by Hyper-V Firewall separately 
            ManageWslHyperVFirewallRule(enable);
        }

        private void ManageWslHyperVFirewallRule(bool enable)
        {
            const string wslVmCreatorId =
                "{40E0AC32-46A5-438A-A0B2-2B479E8F2E90}";

            const string ruleName =
                "MinimalFirewall-WSL-Outbound-Allow";

            string script;

            if (enable)
            {
                script = string.Join(
                    Environment.NewLine,
                    "$ErrorActionPreference = 'Stop'",
                    "",
                    "if (-not (Get-Command 'Get-NetFirewallHyperVRule' -ErrorAction SilentlyContinue))",
                    "{",
                    "    Write-Output 'Hyper-V Firewall cmdlets are not available on this Windows version.'",
                    "    exit 0",
                    "}",
                    "",
                    $"$existingRule = Get-NetFirewallHyperVRule -Name '{ruleName}' -ErrorAction SilentlyContinue",
                    "",
                    "if ($null -eq $existingRule)",
                    "{",
                    $"    New-NetFirewallHyperVRule -Name '{ruleName}' -DisplayName 'Minimal Firewall - WSL Outbound Allow' -Direction Outbound -Action Allow -Enabled True -VMCreatorId '{wslVmCreatorId}' -Protocol Any | Out-Null",
                    "    Write-Output 'Created WSL Hyper-V outbound allow rule.'",
                    "}",
                    "else",
                    "{",
                    $"    Set-NetFirewallHyperVRule -Name '{ruleName}' -Direction Outbound -Action Allow -Enabled True -VMCreatorId '{wslVmCreatorId}' -Protocol Any | Out-Null",
                    "    Write-Output 'Updated WSL Hyper-V outbound allow rule.'",
                    "}"
                );
            }
            else
            {
                script = string.Join(
                    Environment.NewLine,
                    "$ErrorActionPreference = 'Stop'",
                    "",
                    "if (-not (Get-Command 'Get-NetFirewallHyperVRule' -ErrorAction SilentlyContinue))",
                    "{",
                    "    exit 0",
                    "}",
                    "",
                    $"$existingRule = Get-NetFirewallHyperVRule -Name '{ruleName}' -ErrorAction SilentlyContinue",
                    "",
                    "if ($null -ne $existingRule)",
                    "{",
                    $"    Remove-NetFirewallHyperVRule -Name '{ruleName}' -Confirm:$false",
                    "    Write-Output 'Removed WSL Hyper-V outbound allow rule.'",
                    "}"
                );
            }

            try
            {
                string encodedCommand = Convert.ToBase64String(
                    System.Text.Encoding.Unicode.GetBytes(script));

                string powerShellPath = Path.Combine(
                    Environment.SystemDirectory,
                    "WindowsPowerShell",
                    "v1.0",
                    "powershell.exe");

                ProcessHelper.RunHiddenCommand(
                    powerShellPath,
                    $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encodedCommand}",
                    out string output,
                    out string error);

                if (!string.IsNullOrWhiteSpace(output))
                {
                    activityLogger.LogDebug(
                        $"[WSL Hyper-V Firewall] {output.Trim()}");
                }

                if (!string.IsNullOrWhiteSpace(error))
                {
                    activityLogger.LogDebug(
                        $"[WSL Hyper-V Firewall Error] {error.Trim()}");
                }
            }
            catch (Exception ex) when (
                ex is IOException or
                UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or
                InvalidOperationException)
            {
                activityLogger.LogException(
                    "ManageWslHyperVFirewallRule",
                    ex);
            }
        }

        public void ProcessPendingConnection(PendingConnectionViewModel pending, string decision, TimeSpan duration = default, bool trustPublisher = false)
        {
            FirewallRuntime.EnsurePolicyWriter();
            if (pending == null) return;
            activityLogger.LogDebug($"Processing Pending Connection for '{pending.AppPath}'. Decision: {decision}, Duration: {duration}, Trust Publisher: {trustPublisher}");
            if (decision != "Ignore" && SystemIcmpv6Rule.AppliesTo(pending))
            {
                // Keep the notification pending until the write finishes. A System-wide
                // snooze would hide unrelated peers and protocols, even on failure.
                try
                {
                    // Bypass executable validation and general rule replacement for this one pair.
                    SystemIcmpv6Rule.Apply(pending, decision, duration,
                        rule => CreateSingleAdvancedRule(rule, rule.InterfaceTypes, rule.IcmpTypesAndCodes, requireExactRule: true),
                        _temporaryRuleManager, SetupRuleTimer, name => FirewallRuleService.DeleteRulesByName([name]));
                    _dataService.InvalidateRuleCache();
                }
                catch (Exception ex)
                {
                    SafeShowMessageBox($"Could not apply the System ICMPv6 decision.\n\n{ex.Message}",
                        "Minimal Firewall", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    throw;
                }
                finally
                {
                    eventListenerService.ClearPendingNotification(pending);
                }
                return;
            }

            var shortSnoozeDuration = TimeSpan.FromSeconds(10);
            var longSnoozeDuration = TimeSpan.FromMinutes(2);
            // Never widen a local-network-only decision by trusting the publisher.
            trustPublisher &= decision != "AllowLocalNetwork";
            if (trustPublisher && SignatureValidationService.IsSignatureTrusted(pending.AppPath, out var publisherName) && !string.IsNullOrEmpty(publisherName))
            {
                _whitelistService.Add(publisherName);
                activityLogger.LogChange("Publisher Whitelisted", $"Publisher '{publisherName}' was added to the whitelist.");
            }
            else if (trustPublisher)
            {
                activityLogger.LogDebug($"[Warning] Attempted to trust publisher for '{pending.AppPath}', but no publisher information could be extracted.");
            }

            if (decision != "Ignore")
            {
                eventListenerService.ClearPendingNotification(pending);
            }
            switch (decision)
            {
                case "Allow":
                case "AllowLocalNetwork":
                case "Block":
                    eventListenerService.SnoozeNotificationsForApp(pending.AppPath, shortSnoozeDuration);
                    string action = (decision == "Block" ? "Block" : "Allow") + " (" + pending.Direction + ")";
                    // LocalSubnet is a Windows Firewall keyword for the addresses of the connected subnets.
                    string remoteAddresses = decision == "AllowLocalNetwork" ? "LocalSubnet" : "*";
                    if (!string.IsNullOrEmpty(pending.ServiceName))
                    {
                        var serviceNames = pending.ServiceName.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
                        foreach (var serviceName in serviceNames)
                        {
                            ApplyServiceRuleChange(serviceName, action, pending.AppPath, remoteAddresses);
                        }
                    }
                    else if (!string.IsNullOrEmpty(pending.AppPath))
                    {
                        ApplyApplicationRuleChange([pending.AppPath], action, remoteAddresses: remoteAddresses);
                    }
                    break;
                case "TemporaryAllow":
                    eventListenerService.SnoozeNotificationsForApp(pending.AppPath, shortSnoozeDuration);
                    CreateTemporaryAllowRule(pending.AppPath, pending.ServiceName, pending.Direction, duration);
                    break;

                case "Ignore":
                    var ignoreDuration = duration > TimeSpan.Zero ? duration : longSnoozeDuration;
                    // The service keeps one user's Ignore from hiding alerts in other sessions.
                    eventListenerService.IgnoreNotificationsForApp(pending.AppPath, ignoreDuration,
                        pending.ServiceEventId == Guid.Empty ? null : pending.SourceSessionId, pending.SourceUserSid);
                    eventListenerService.ClearPendingNotification(pending);
                    activityLogger.LogDebug($"Ignored Connection for {ignoreDuration}: {pending.Direction} for {pending.AppPath}");
                    break;
            }
        }

        public void ReenablefirewallRules()
        {
            FirewallRuntime.EnsurePolicyWriter();
            var allRules = FirewallRuleService.GetAllRules();
            try
            {
                foreach (var rule in allRules)
                {
                    try
                    {
                        // Safe COM property access
                        string grouping = rule.Grouping;
                        if (!string.IsNullOrEmpty(grouping) &&
                             (grouping.EndsWith(MFWConstants.firewallRulesuffix, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(grouping, "Minimal Firewall", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(grouping, "Minimal Firewall (Wildcard)", StringComparison.OrdinalIgnoreCase)))
                        {
                            if (!rule.Enabled)
                            {
                                rule.Enabled = true;
                            }
                        }
                    }
                    catch (COMException ex)
                    {
                        activityLogger.LogException($"Enable rule '{rule.Name}'", ex);
                    }
                }
            }
            finally
            {
                foreach (var rule in allRules)
                {
                    Marshal.ReleaseComObject(rule);
                }
            }
        }

        private void SetupRuleTimer(string ruleName, TimeSpan duration)
        {
            if (string.IsNullOrWhiteSpace(ruleName))
            {
                throw new ArgumentException(
                    "A temporary firewall rule name is required.",
                    nameof(ruleName));
            }

            if (duration < TimeSpan.Zero)
            {
                duration = TimeSpan.Zero;
            }

            System.Threading.Timer? newTimer = null;

            newTimer = new System.Threading.Timer(
                _ =>
                {
                    bool ruleRemoved = false;

                    try
                    {
                        FirewallRuleService.DeleteRulesByName([ruleName]);
                        ruleRemoved = true;

                        _temporaryRuleManager.Remove(ruleName);
                        _dataService.InvalidateRuleCache();

                        activityLogger.LogDebug(
                            $"Temporary rule {ruleName} expired and was removed.");
                    }
                    catch (Exception ex) when (
                        ex is COMException or
                        InvalidOperationException or
                        UnauthorizedAccessException)
                    {
                        // Keep the manager entry when firewall deletion fails to retry
                        activityLogger.LogException(
                            $"Deleting temporary rule {ruleName}",
                            ex);
                    }
                    finally
                    {
                        if (newTimer != null)
                        {
                            _temporaryRuleTimers.TryRemove(new KeyValuePair<string, System.Threading.Timer>(ruleName, newTimer));
                            newTimer.Dispose();
                        }

                        if (!ruleRemoved)
                        {
                            activityLogger.LogDebug(
                                $"Temporary rule '{ruleName}' remains tracked " +
                                "because its firewall deletion was not confirmed.");
                        }
                    }
                },
                null,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);

            try
            {
                _temporaryRuleTimers.AddOrUpdate(
                    ruleName,
                    newTimer,
                    (_, previousTimer) =>
                    {
                        previousTimer.Dispose();
                        return newTimer;
                    });
                if (!newTimer.Change(duration, Timeout.InfiniteTimeSpan))
                    throw new InvalidOperationException($"Could not start timer for temporary firewall rule '{ruleName}'.");
            }
            catch
            {
                _temporaryRuleTimers.TryRemove(new KeyValuePair<string, System.Threading.Timer>(ruleName, newTimer));
                newTimer.Dispose();
                throw;
            }
        }

        private void CreateTemporaryAllowRule(string appPath, string serviceName, string direction, TimeSpan duration)
        {
            if (!ParseActionString($"Allow ({direction})", out Actions parsedAction, out Directions parsedDirection))
            {
                return;
            }

            string baseName = !string.IsNullOrEmpty(serviceName) ? serviceName.Split(',')[0].Trim() : Path.GetFileNameWithoutExtension(appPath);
            string guid = Guid.NewGuid().ToString();
            string description = "Temporarily allowed by Minimal Firewall.";
            DateTime expiry = DateTime.UtcNow.Add(duration);

            if (!string.IsNullOrEmpty(serviceName))
            {
                ProcessTcpAndUdpRules(parsedDirection, (dir, proto, suffix) =>
                {
                    string dirStr = dir == Directions.Incoming ? "In" : "Out";
                    // Added "MFW - " prefix so the timer and rule manager track the exact firewall rule name
                    string ruleName = $"MFW - Temp Allow - {baseName} - {dirStr} - {guid}{suffix}";
                    CreateServiceRule(ruleName, serviceName, dir, parsedAction, proto, appPath);
                    _temporaryRuleManager.Add(ruleName, expiry);
                    SetupRuleTimer(ruleName, duration);
                });
                activityLogger.LogChange("Temporary Rule Created", $"Allowed {baseName} (service) for {duration.TotalMinutes} minutes.");
            }
            else
            {
                // Added "MFW - " prefix 
                string ruleName = $"MFW - Temp Allow - {baseName} - {direction} - {guid}";
                CreateApplicationRule(ruleName, appPath, parsedDirection, parsedAction, ProtocolTypes.Any.Value, description);

                _temporaryRuleManager.Add(ruleName, expiry);
                SetupRuleTimer(ruleName, duration);
                activityLogger.LogChange("Temporary Rule Created", $"Allowed {baseName} ({appPath}) for {duration.TotalMinutes} minutes.");
            }
        }

        private void ProcessForeignRule(
            FirewallRuleChange change,
            bool enable,
            string logAction)
                {
                    AdvancedRuleViewModel? rule = change?.Rule;

                    if (rule == null || string.IsNullOrWhiteSpace(rule.Name))
                    {
                        throw new InvalidOperationException(
                            "The foreign firewall rule definition was missing.");
                    }

                    bool changed = enable
                        ? firewallService.EnableRule(
                            rule,
                            out string errorMessage)
                        : firewallService.DisableRule(
                            rule,
                            out errorMessage);

                    if (!changed)
                    {
                        throw new InvalidOperationException(errorMessage);
                    }

                    activityLogger.LogChange(
                        $"Foreign Rule {logAction}",
                        rule.Name);

                    activityLogger.LogDebug(
                        $"Sentry: {logAction} foreign rule '{rule.Name}'");
                }

        public void AcceptForeignRule(FirewallRuleChange change) =>
            ProcessForeignRule(change, true, "Accepted");
        public void EnableForeignRule(FirewallRuleChange change) =>
            ProcessForeignRule(change, true, "Enabled");
        public void DisableForeignRule(FirewallRuleChange change) =>
            ProcessForeignRule(change, false, "Disabled");


        public void DeleteForeignRule(FirewallRuleChange change)
        {
            if (change.Rule is { Name: string ruleName })
            {
                activityLogger.LogDebug($"Sentry: Deleting foreign rule '{ruleName}'");
                DeleteAdvancedRules([ruleName]);
            }
        }

        public void SetGroupEnabledState(string groupName, bool isEnabled)
        {
            FirewallRuntime.EnsurePolicyWriter();
            INetFwRules? comRules = null;
            var rulesInGroup = new List<INetFwRule2>();
            INetFwPolicy2? firewallPolicy = null;
            try
            {
                if (FwPolicyType == null)
                {
                    return;
                }

                firewallPolicy = (INetFwPolicy2)Activator.CreateInstance(FwPolicyType)!;
                if (firewallPolicy == null)
                {
                    return;
                }

                comRules = firewallPolicy.Rules;
                foreach (INetFwRule2 r in comRules)
                {
                    if (r != null && string.Equals(r.Grouping, groupName, StringComparison.OrdinalIgnoreCase))
                    {
                        rulesInGroup.Add(r);
                    }
                    else
                    {
                        if (r != null)
                        {
                            Marshal.ReleaseComObject(r);
                        }
                    }
                }

                foreach (var rule in rulesInGroup)
                {
                    try
                    {
                        if (rule.Enabled != isEnabled)
                        {
                            rule.Enabled = isEnabled;
                        }
                    }
                    catch (COMException ex)
                    {
                        activityLogger.LogException($"SetGroupEnabledState for rule '{rule.Name}'", ex);
                    }
                }
                activityLogger.LogChange("Group State Changed", $"Group '{groupName}' {(isEnabled ? "Enabled" : "Disabled")}");
            }
            catch (COMException ex)
            {
                activityLogger.LogException($"SetGroupEnabledState for group '{groupName}'", ex);
            }
            finally
            {
                foreach (var rule in rulesInGroup)
                {
                    if (rule != null)
                    {
                        Marshal.ReleaseComObject(rule);
                    }
                }
                if (comRules != null)
                {
                    Marshal.ReleaseComObject(comRules);
                }

                if (firewallPolicy != null)
                {
                    Marshal.ReleaseComObject(firewallPolicy);
                }
            }
        }

        public void AcceptAllForeignRules(List<FirewallRuleChange> changes)
        {
            if (changes == null || changes.Count == 0)
            {
                return;
            }

            var ruleNames = changes.Select(c => c.Rule?.Name).Where(n => n != null).Select(n => n!).ToList();
            if (ruleNames.Count != 0)
            {
                activityLogger.LogChange("All Foreign Rules Accepted", $"{ruleNames.Count} rules accepted.");
                activityLogger.LogDebug($"Sentry: Accepted all {ruleNames.Count} foreign rules.");
            }
        }

        public void EditAdvancedRule(
            AdvancedRuleViewModel originalRule,
            AdvancedRuleViewModel updatedRule)
                {
                    ArgumentNullException.ThrowIfNull(originalRule);
                    ArgumentNullException.ThrowIfNull(updatedRule);

                    if (!FirewallRuleService.TryEditExactRule(
                            originalRule,
                            updatedRule,
                            out string errorMessage))
                    {
                        activityLogger.LogDebug(
                            "[EditAdvancedRule] Edit stopped for " +
                            $"'{originalRule.Name}': {errorMessage}");

                        throw new InvalidOperationException(errorMessage);
                    }

                    activityLogger.LogChange(
                        "Advanced Rule Edited",
                        string.Equals(
                            originalRule.Name,
                            updatedRule.Name,
                            StringComparison.OrdinalIgnoreCase)
                            ? updatedRule.Name
                            : $"{originalRule.Name} -> {updatedRule.Name}");
                }

        public void CreateAdvancedRule(AdvancedRuleViewModel vm, string interfaceTypes, string icmpTypesAndCodes)
        {
            if (vm == null)
            {
                return;
            }

            // MFW prefix to protect custom rules
            if (!string.IsNullOrWhiteSpace(vm.Name) && !vm.Name.StartsWith("MFW - ", StringComparison.OrdinalIgnoreCase))
            {
                vm.Name = $"MFW - {vm.Name}";
            }

            if (!string.IsNullOrWhiteSpace(vm.ApplicationName))
            {
                vm.ApplicationName = PathResolver.NormalizePath(vm.ApplicationName);
                if (!File.Exists(vm.ApplicationName) && !vm.ApplicationName.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) && !vm.ApplicationName.Contains("SystemApps", StringComparison.OrdinalIgnoreCase))
                {
                    activityLogger.LogDebug($"[Validation] Aborted creating advanced rule due to non-existent path: {vm.ApplicationName}");
                    return;
                }
            }

            if (vm.Status == "Allow" && !string.IsNullOrWhiteSpace(vm.ApplicationName))
            {
                FindAndQueueDeleteForGeneralBlockRule(vm.ApplicationName);
            }

            // API: rule must have exactly one direction, must create two rules if user selects "both" 
            var directionsToCreate = new List<Directions>();
            if (vm.Direction.HasFlag(Directions.Incoming))
            {
                directionsToCreate.Add(Directions.Incoming);
            }

            if (vm.Direction.HasFlag(Directions.Outgoing))
            {
                directionsToCreate.Add(Directions.Outgoing);
            }

            List<int> protocolsToCreate = [vm.Protocol];

            var errors = new List<string>();
            int successCount = 0;

            // Execute Batch
            foreach (var direction in directionsToCreate)
            {
                foreach (var protocol in protocolsToCreate)
                {
                    var ruleVm = new AdvancedRuleViewModel
                    {
                        Name = vm.Name,
                        Status = vm.Status,
                        IsEnabled = vm.IsEnabled,
                        Description = vm.Description,
                        Grouping = vm.Grouping,
                        ApplicationName = vm.ApplicationName,
                        ServiceName = vm.ServiceName,
                        LocalPorts = vm.LocalPorts,
                        RemotePorts = vm.RemotePorts,
                        LocalAddresses = vm.LocalAddresses,
                        RemoteAddresses = vm.RemoteAddresses,
                        Profiles = vm.Profiles,
                        Type = vm.Type,
                        Direction = direction,
                        Protocol = protocol,
                        InterfaceTypes = vm.InterfaceTypes,
                        IcmpTypesAndCodes = vm.IcmpTypesAndCodes
                    };

                    string nameSuffix = "";

                    if (directionsToCreate.Count > 1)
                    {
                        nameSuffix += $" - {direction}";
                    }

                    if (protocolsToCreate.Count > 1)
                    {
                        nameSuffix += (protocol == ProtocolTypes.TCP.Value) ? " - TCP" : " - UDP";
                    }

                    if (!ruleVm.Name.EndsWith(nameSuffix))
                    {
                        ruleVm.Name += nameSuffix;
                    }

                    try
                    {
                        CreateSingleAdvancedRule(ruleVm, interfaceTypes, icmpTypesAndCodes);
                        successCount++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"Rule '{ruleVm.Name}': {ex.Message}");
                    }
                }
            }

            if (errors.Count > 0)
            {
                string msg = $"Created {successCount} rules successfully.\n\nFailed to create {errors.Count} rules:\n" + string.Join("\n", errors.Take(5));
                if (errors.Count > 5)
                {
                    msg += $"\n...and {errors.Count - 5} more.";
                }

                SafeShowMessageBox(msg, "Batch Creation Errors", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void CreateSingleAdvancedRule(AdvancedRuleViewModel vm, string interfaceTypes, string icmpTypesAndCodes,
            bool requireExactRule = false)
        {
            requireExactRule |= vm.Type == RuleType.Wildcard;
            activityLogger.LogDebug($"[Rule Debug] Starting creation for rule: {vm.Name}");

            if (FwRuleType == null)
            {
                const string error = "Could not load HNetCfg.FWRule type. Firewall API unavailable.";
                if (requireExactRule)
                {
                    throw new InvalidOperationException(error);
                }

                activityLogger.LogDebug($"[FATAL] {error}");
                return;
            }

            var firewallRule = (INetFwRule2)Activator.CreateInstance(FwRuleType)!;
            bool ownershipTransferred = false;
            string stage = "setting rule properties";

            try
            {
                firewallRule.Name = vm.Name;
                firewallRule.Description = vm.Description;
                firewallRule.Enabled = vm.IsEnabled;
                firewallRule.Grouping = vm.Grouping;

                firewallRule.Protocol = vm.Protocol;

                var action = vm.Status == "Allow" ? NET_FW_ACTION_.NET_FW_ACTION_ALLOW : NET_FW_ACTION_.NET_FW_ACTION_BLOCK;
                firewallRule.Action = action;
                firewallRule.Direction = (NET_FW_RULE_DIRECTION_)vm.Direction;

                if (!string.IsNullOrWhiteSpace(vm.ServiceName))
                {
                    firewallRule.serviceName = vm.ServiceName;
                }

                if (!string.IsNullOrWhiteSpace(vm.ApplicationName))
                {
                    firewallRule.ApplicationName = vm.ApplicationName;
                }
                else
                {
                    firewallRule.ApplicationName = null;
                }

                // Setting ports on ANY other protocol causes Exception 0x80070057
                if (vm.Protocol == 6 || vm.Protocol == 17)
                {
                    firewallRule.LocalPorts = !string.IsNullOrEmpty(vm.LocalPorts) ? vm.LocalPorts : "*";
                    firewallRule.RemotePorts = !string.IsNullOrEmpty(vm.RemotePorts) ? vm.RemotePorts : "*";
                }

                firewallRule.LocalAddresses = !string.IsNullOrEmpty(vm.LocalAddresses) ? vm.LocalAddresses : "*";
                firewallRule.RemoteAddresses = !string.IsNullOrEmpty(vm.RemoteAddresses) ? vm.RemoteAddresses : "*";

                if (vm.Protocol == 1 || vm.Protocol == 58)
                {
                    firewallRule.IcmpTypesAndCodes = !string.IsNullOrWhiteSpace(icmpTypesAndCodes) ? icmpTypesAndCodes : "*";
                }

                NET_FW_PROFILE_TYPE2_ profiles = 0;
                if (vm.Profiles.Contains("Domain"))
                {
                    profiles |= NET_FW_PROFILE_TYPE2_.NET_FW_PROFILE2_DOMAIN;
                }

                if (vm.Profiles.Contains("Private"))
                {
                    profiles |= NET_FW_PROFILE_TYPE2_.NET_FW_PROFILE2_PRIVATE;
                }

                if (vm.Profiles.Contains("Public"))
                {
                    profiles |= NET_FW_PROFILE_TYPE2_.NET_FW_PROFILE2_PUBLIC;
                }

                if (profiles == 0 || vm.Profiles == "All")
                {
                    profiles = NET_FW_PROFILE_TYPE2_.NET_FW_PROFILE2_ALL;
                }

                firewallRule.Profiles = (int)profiles;

                string interfaces = string.IsNullOrWhiteSpace(interfaceTypes) ? "All" : interfaceTypes;
                try
                {
                    firewallRule.InterfaceTypes = interfaces;
                }
                catch (Exception ex)
                {
                    activityLogger.LogDebug($"[Warning] Failed to set InterfaceTypes to '{interfaces}'. Defaulting to All. Error: {ex.Message}");
                    firewallRule.InterfaceTypes = "All";
                }

                stage = "checking or adding the rule in Windows Firewall";
                // CreateRule releases the COM object even if it throws.
                ownershipTransferred = true;
                FirewallRuleService.CreateRule(firewallRule, requireExactRule);

                activityLogger.LogChange("Advanced Rule Created", vm.Name);
            }
            catch (Exception ex)
            {
                activityLogger.LogException($"[FATAL] CreateSingleAdvancedRule failed for '{vm.Name}' while {stage}", ex);
                throw;
            }
            finally
            {
                if (!ownershipTransferred && firewallRule != null)
                {
                    Marshal.ReleaseComObject(firewallRule);
                }
            }
        }

        public static bool ParseActionString(string action, out Actions parsedAction, out Directions parsedDirection)
        {
            parsedAction = Actions.Allow;
            parsedDirection = 0;
            if (string.IsNullOrEmpty(action))
            {
                return false;
            }

            parsedAction = action.StartsWith("Allow", StringComparison.OrdinalIgnoreCase) ? Actions.Allow : Actions.Block;
            if (action.Contains("(All)"))
            {
                parsedDirection = Directions.Incoming |
                Directions.Outgoing;
            }
            else
            {
                if (action.Contains("Inbound") || action.Contains("Incoming"))
                {
                    parsedDirection |= Directions.Incoming;
                }
                if (action.Contains("Outbound") || action.Contains("Outgoing"))
                {
                    parsedDirection |= Directions.Outgoing;
                }
            }

            if (parsedDirection == 0)
            {
                parsedDirection = Directions.Outgoing;
            }

            return true;
        }

        private static void ApplyRuleAction(string appName, string action, Action<string, Directions, Actions> createRule)
        {
            if (!ParseActionString(action, out Actions parsedAction, out Directions parsedDirection))
            {
                return;
            }

            bool bothDirs = parsedDirection.HasFlag(Directions.Incoming) && parsedDirection.HasFlag(Directions.Outgoing);

            if (parsedDirection.HasFlag(Directions.Incoming))
            {
                createRule(bothDirs ? $"{appName} - Inbound" : appName, Directions.Incoming, parsedAction);
            }
            if (parsedDirection.HasFlag(Directions.Outgoing))
            {
                createRule(bothDirs ? $"{appName} - Outbound" : appName, Directions.Outgoing, parsedAction);
            }
        }

        private void BuildAndCreateRule(string name, string description, string grouping, Directions direction, Actions action, int protocol, string appPath, string serviceName, RuleType ruleType, string remoteAddresses = "*")
        {
            // MFW prefix to protect against OS overwrites
            string safeName = (name ?? string.Empty).StartsWith("MFW - ", StringComparison.OrdinalIgnoreCase) ?
                (name ?? string.Empty) : $"MFW - {name}";

            var vm = new AdvancedRuleViewModel
            {
                Name = safeName,
                Description = description,
                IsEnabled = true,
                Grouping = grouping,
                Status = action == Actions.Allow ? "Allow" : "Block",
                Direction = direction,
                Protocol = protocol,
                ApplicationName = appPath ?? "",
                ServiceName = serviceName ?? "",
                LocalPorts = "*",
                RemotePorts = "*",
                LocalAddresses = "*",
                RemoteAddresses = remoteAddresses,
                Profiles = "All",
                Type = ruleType,
                InterfaceTypes = "All",
                IcmpTypesAndCodes = ""
            };

            CreateSingleAdvancedRule(vm, "All", "");
        }

        private void CreateApplicationRule(string name, string appPath, Directions direction, Actions action, int protocol, string description, string remoteAddresses = "*")
        {
            activityLogger.LogDebug($"Creating Application Rule: '{name}' for '{appPath}'");
            string grouping = (!string.IsNullOrEmpty(description) && description.StartsWith(MFWConstants.WildcardDescriptionPrefix, StringComparison.OrdinalIgnoreCase))
                ? MFWConstants.WildcardRuleGroup : MFWConstants.MainRuleGroup;
            BuildAndCreateRule(name, description, grouping, direction, action, protocol, appPath, "", RuleType.Program, remoteAddresses);
        }

        private void CreateServiceRule(string name, string serviceName, Directions direction, Actions action, int protocol, string? appPath = null, string remoteAddresses = "*")
        {
            activityLogger.LogDebug($"Creating Service Rule: '{name}' for service '{serviceName}' with AppPath: '{appPath ?? "null"}'");
            BuildAndCreateRule(name, "", MFWConstants.MainRuleGroup, direction, action, protocol, appPath!, serviceName, RuleType.Service, remoteAddresses);
        }

        private void CreateUwpRule(string name, string packageFamilyName, Directions direction, Actions action, int protocol)
        {
            activityLogger.LogDebug($"Creating UWP Rule: '{name}' for PFN '{packageFamilyName}'");
            BuildAndCreateRule(name, MFWConstants.UwpDescriptionPrefix + packageFamilyName, MFWConstants.MainRuleGroup, direction, action, protocol, "", "", RuleType.UWP);
        }

        public async Task DeleteGroupAsync(string groupName)
        {
            await Task.Run(() =>
            {
                try
                {
                    activityLogger.LogDebug($"Deleting all rules in group: {groupName}");
                    FirewallRuleService.DeleteRulesByGroup(groupName);
                }
                catch (COMException ex)
                {
                    activityLogger.LogException($"DeleteGroupAsync for {groupName}", ex);
                }
            });
        }

        public void DeleteallFirewallRules()
        {
            if (FirewallRuntime.UsesService)
            {
                FirewallRuntime.Client!.Execute(ServiceRequest.FromTask(new FirewallTask(FirewallTaskType.DeleteallFirewallRules, new object())));
                return;
            }
            FirewallRuntime.EnsurePolicyWriter();
            try
            {
                FirewallRuleService.DeleteallFirewallRules();
                _wildcardRuleService.ClearRules();
                activityLogger.LogChange("Bulk Delete", "All Minimal Firewall rules deleted by user.");
            }
            catch (COMException ex)
            {
                activityLogger.LogException("DeleteallFirewallRules", ex);
            }
        }

        public void UpdateWildcardRule(WildcardRule oldRule, WildcardRule newRule)
        {
            if (_wildcardRuleService.UpdateRule(oldRule, newRule))
            {
                DeleteRulesForWildcard(oldRule);
                activityLogger.LogChange("Wildcard Rule Updated", newRule.FolderPath);
            }
        }

        public void RemoveWildcardRule(WildcardRule rule)
        {
            _wildcardRuleService.RemoveRule(rule);
            DeleteRulesForWildcard(rule);
            activityLogger.LogChange("Wildcard Rule Removed", rule.FolderPath);
        }

        public void RemoveWildcardDefinitionOnly(WildcardRule rule)
        {
            _wildcardRuleService.RemoveRule(rule);
            activityLogger.LogChange("Wildcard Definition Removed", rule.FolderPath);
        }

        public void ApplyWildcardMatch(
            string appPath,
            string serviceName,
            WildcardRule rule)
        {
            FirewallRuntime.EnsurePolicyWriter();
            if (rule == null ||
                rule.IsIgnore ||
                string.IsNullOrWhiteSpace(appPath) ||
                !ParseActionString(
                    rule.Action,
                    out Actions action,
                    out Directions directions))
            {
                throw new ArgumentException("A wildcard definition, application path and action are required.");
            }

            if (!ValidationUtility.ValidatePortString(
                    rule.LocalPorts,
                    out string localPortError))
            {
                throw new ArgumentException($"Invalid wildcard local ports '{rule.LocalPorts}': {localPortError}");
            }

            if (!ValidationUtility.ValidatePortString(
                    rule.RemotePorts,
                    out string remotePortError))
            {
                throw new ArgumentException($"Invalid wildcard remote ports '{rule.RemotePorts}': {remotePortError}");
            }

            if (!ValidationUtility.ValidateAddressString(
                    rule.RemoteAddresses,
                    out string remoteAddressError))
            {
                throw new ArgumentException($"Invalid wildcard remote addresses '{rule.RemoteAddresses}': {remoteAddressError}");
            }

            appPath = PathResolver.NormalizePath(appPath);

            string[] services = serviceName.Split(
                [',', ' '],
                StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries);

            bool isServiceHost = Path.GetFileName(appPath).Equals(
                "svchost.exe",
                StringComparison.OrdinalIgnoreCase);

            IEnumerable<string?> targets = services.Length > 0
                ? services.Distinct(StringComparer.OrdinalIgnoreCase)
                : isServiceHost
                    ? ["*"]
                    : [null];

            foreach (string? targetService in targets)
            {
                string targetName =
                    string.IsNullOrEmpty(targetService) ||
                    targetService == "*"
                        ? Path.GetFileNameWithoutExtension(appPath)
                        : targetService;

                if (directions.HasFlag(Directions.Incoming))
                {
                    CreateWildcardRulesForDirection(
                        appPath,
                        targetService,
                        targetName,
                        Directions.Incoming,
                        action,
                        rule);
                }

                if (directions.HasFlag(Directions.Outgoing))
                {
                    CreateWildcardRulesForDirection(
                        appPath,
                        targetService,
                        targetName,
                        Directions.Outgoing,
                        action,
                        rule);
                }
            }

            activityLogger.LogChange(
                "Wildcard Rule Applied",
                $"{rule.Action} for {appPath}");
        }

        private void CreateWildcardRulesForDirection(
    string appPath,
    string? serviceName,
    string targetName,
    Directions direction,
    Actions action,
    WildcardRule wildcard)
        {
            string directionName =
                direction == Directions.Incoming ? "In" : "Out";

            bool unrestrictedPorts =
                IsAny(wildcard.LocalPorts) &&
                IsAny(wildcard.RemotePorts);

            int[] protocols = wildcard.Protocol switch
            {
                256 when unrestrictedPorts => [256],
                256 => [6, 17],
                _ => [wildcard.Protocol]
            };

            foreach (int protocol in protocols)
            {
                string protocolName = protocol switch
                {
                    6 => "TCP",
                    17 => "UDP",
                    _ => "Any"
                };

                string actionName =
                    action == Actions.Block ? "Block " : string.Empty;

                string ruleName =
                    $"MFW - {targetName} - {actionName}" +
                    $"{directionName} - {protocolName}";

                var vm = new AdvancedRuleViewModel
                {
                    Name = ruleName,
                    // Always keep the program: "*" maps to no service and would otherwise match every program.
                    ApplicationName = appPath,
                    ServiceName =
                        string.IsNullOrEmpty(serviceName) ||
                        serviceName == "*"
                            ? string.Empty
                            : serviceName,
                    Direction = direction,
                    Status = action == Actions.Allow ? "Allow" : "Block",
                    IsEnabled = true,
                    Grouping = MFWConstants.WildcardRuleGroup,
                    Description = GetWildcardDescription(wildcard),
                    Protocol = protocol,
                    LocalPorts = protocol is 6 or 17
                        ? NormalizeAny(wildcard.LocalPorts)
                        : "*",
                    RemotePorts = protocol is 6 or 17
                        ? NormalizeAny(wildcard.RemotePorts)
                        : "*",
                    LocalAddresses = "*",
                    RemoteAddresses =
                        NormalizeAny(wildcard.RemoteAddresses),
                    Profiles = "All",
                    Type = RuleType.Wildcard,
                    InterfaceTypes = "All",
                    IcmpTypesAndCodes = string.Empty
                };

                CreateSingleAdvancedRule(vm, "All", string.Empty);
            }
        }

        private static bool IsAny(string? value) =>
    string.IsNullOrWhiteSpace(value) || value.Trim() == "*";

        private static string NormalizeAny(string? value) =>
            IsAny(value) ? "*" : value!.Trim();

        private static string GetWildcardDescription(WildcardRule rule)
        {
            // Firewall descriptions cannot contain '|'. Keep the definition key case-insensitive.
            byte[] key = Encoding.UTF8.GetBytes(GetWildcardKey(rule).ToUpperInvariant());
            string hash = Convert.ToHexString(SHA256.HashData(key));
            return $"{MFWConstants.WildcardDescriptionPrefix}v2:{hash}]";
        }

        private static string GetWildcardKey(WildcardRule rule) =>
            string.Join(
                "|",
                PathResolver.NormalizePath(rule.FolderPath),
                string.IsNullOrWhiteSpace(rule.ExeName)
                    ? "*"
                    : rule.ExeName.Trim(),
                rule.Action.Trim(),
                rule.Protocol,
                NormalizeAny(rule.LocalPorts),
                NormalizeAny(rule.RemotePorts),
                NormalizeAny(rule.RemoteAddresses));

        internal static bool IsOrphanedApplication(string? appPath)
        {
            if (string.IsNullOrEmpty(appPath) || appPath == "*" || appPath.StartsWith('@') ||
                PathResolver.IsSystemApplication(appPath))
                return false;

            string expanded = Environment.ExpandEnvironmentVariables(appPath);
            return !File.Exists(expanded) &&
                !expanded.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) &&
                !expanded.Contains("SystemApps", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<List<string>> CleanUpOrphanedRulesAsync(CancellationToken token, IProgress<int>? progress = null)
        {
            var orphanedRuleNames = new List<string>();
            var firewallRulesData = new List<(string Name, string ApplicationName)>();
            var allRules = FirewallRuleService.GetAllRules();

            try
            {
                foreach (var rule in allRules)
                {
                    try
                    {
                        if (IsMfwRule(rule))
                        {
                            firewallRulesData.Add((rule.Name, rule.ApplicationName));
                        }
                    }
                    catch { /* Ignore localized COM property read failures */ }
                    finally
                    {
                        if (rule != null)
                        {
                            Marshal.ReleaseComObject(rule);
                        }
                    }
                }
            }
            finally
            {
                // allRules items were completely evaluated and released in the loop
            }

            int total = firewallRulesData.Count;
            if (total == 0)
            {
                progress?.Report(100);
                return orphanedRuleNames;
            }

            int processed = 0;

            // Execute safe, COM-free validation on the background thread
            await Task.Run(() =>
            {
                foreach (var (Name, ApplicationName) in firewallRulesData)
                {
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    if (IsOrphanedApplication(ApplicationName))
                    {
                        orphanedRuleNames.Add(Name);
                        activityLogger.LogDebug($"Found orphaned rule '{Name}' for path: {ApplicationName}");
                    }

                    processed++;
                    progress?.Report((processed * 100) / total);
                }
            }, token);

            if (token.IsCancellationRequested)
            {
                return [];
            }

            if (orphanedRuleNames.Count != 0)
            {
                activityLogger.LogDebug($"Deleting {orphanedRuleNames.Count} orphaned rules.");
                try
                {
                    FirewallRuleService.DeleteRulesByName(orphanedRuleNames);
                    activityLogger.LogChange("Orphaned Rules Cleaned", $"{orphanedRuleNames.Count} rules deleted.");
                }
                catch (COMException ex)
                {
                    activityLogger.LogException("CleanUpOrphanedRulesAsync (Deletion)", ex);
                }
            }

            return orphanedRuleNames;
        }

        public async Task<string> ExportallFirewallRulesAsync()
        {
            var advancedRules = await _dataService.GetAggregatedRulesAsync(CancellationToken.None);
            var portableAdvancedRules = advancedRules.SelectMany(ar => ar.UnderlyingRules ?? [])
                .Select(static r =>
                {
                    _ = (r?.ApplicationName = PathResolver.ConvertToEnvironmentPath(r.ApplicationName));
                    return r;
                }).Where(r => r != null && !IsBlockAllRuleName(r.Name) && !r.Name.StartsWith(TemporaryRulePrefix, StringComparison.OrdinalIgnoreCase)).ToList();
            var wildcardRules = _wildcardRuleService.GetRules()
                .Select(r =>
                {
                    r.FolderPath = PathResolver.ConvertToEnvironmentPath(r.FolderPath);
                    return r;
                }).ToList();
            var container = new ExportContainer
            {
                ExportDate = DateTime.UtcNow,
                AdvancedRules = portableAdvancedRules,
                WildcardRules = wildcardRules
            };
            return JsonSerializer.Serialize(container, ExportContainerJsonContext.Default.ExportContainer);
        }

        public async Task ImportRulesAsync(string jsonContent, bool replace, CancellationToken token = default)
        {
            if (FirewallRuntime.UsesService)
            {
                await FirewallRuntime.Client!.ExecuteAsync(ServiceRequest.FromTask(new FirewallTask(FirewallTaskType.ImportRules,
                    new ImportRulesPayload { JsonContent = jsonContent, Replace = replace })));
                return;
            }
            FirewallRuntime.EnsurePolicyWriter();
            var queue = BackgroundTaskService ?? throw new InvalidOperationException("The firewall task queue is unavailable.");

            try
            {
                var container = JsonSerializer.Deserialize(jsonContent, ExportContainerJsonContext.Default.ExportContainer);
                if (container == null)
                {
                    throw new InvalidDataException("The rule export is empty.");
                }

                if (replace)
                {
                    await queue.ExecuteTaskAsync(new FirewallTask(FirewallTaskType.DeleteallFirewallRules, new object()), token);
                }

                foreach (var ruleVm in container.AdvancedRules ?? [])
                {
                    if (ruleVm == null) continue;
                    ruleVm.ApplicationName = PathResolver.ConvertFromEnvironmentPath(ruleVm.ApplicationName);
                    var payload = new CreateAdvancedRulePayload { ViewModel = ruleVm, InterfaceTypes = ruleVm.InterfaceTypes, IcmpTypesAndCodes = ruleVm.IcmpTypesAndCodes };
                    await queue.ExecuteTaskAsync(new FirewallTask(FirewallTaskType.CreateAdvancedRule, payload), token);
                }

                foreach (var wildcardRule in container.WildcardRules ?? [])
                {
                    wildcardRule.FolderPath = PathResolver.ConvertFromEnvironmentPath(wildcardRule.FolderPath);
                    await queue.ExecuteTaskAsync(new FirewallTask(FirewallTaskType.AddWildcardRule, wildcardRule), token);
                }

                activityLogger.LogChange("Rules Imported", $"Imported {container.AdvancedRules?.Count ?? 0} advanced rules and {container.WildcardRules?.Count ?? 0} wildcard rules. Replace: {replace}");
            }
            catch (JsonException ex)
            {
                activityLogger.LogException("ImportRules", ex);
                throw;
            }
        }
    }
}
