using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace MinimalFirewall
{
    public class WildcardRuleService : IDisposable
    {
        private readonly string _configPath;
        private List<WildcardRule> _rules = [];

        private readonly ReaderWriterLockSlim _lock = new ReaderWriterLockSlim();

        private Dictionary<WildcardRule, (Regex? FolderRegex, Regex? ExeRegex)> _regexCache = [];

        public WildcardRuleService()
            : this(ConfigPathManager.GetConfigPath("wildcard_rules.json"))
        {
        }

        internal WildcardRuleService(string configPath)
        {
            _configPath = configPath;
            LoadRules();
        }

        public List<WildcardRule> GetRules()
        {
            _lock.EnterReadLock();
            try
            {
                return new List<WildcardRule>(_rules);
            }
            finally
            {
                _lock.ExitReadLock();
            }
        }

        public void AddRule(WildcardRule rule)
        {
            ArgumentNullException.ThrowIfNull(rule);
            ImportRules([rule], replace: false);
        }

        internal void ImportRules(IReadOnlyList<WildcardRule> rules, bool replace)
        {
            _lock.EnterWriteLock();
            try
            {
                var updated = replace ? new List<WildcardRule>() : new List<WildcardRule>(_rules);
                foreach (var rule in rules)
                {
                    int index = updated.FindIndex(existing => RulesEqual(existing, rule));
                    if (index < 0)
                    {
                        updated.Add(rule);
                    }
                    else if (rule.IsIgnore && rule.IgnoreUntil is { } deadline &&
                        (updated[index].IgnoreUntil == null || deadline > updated[index].IgnoreUntil))
                    {
                        updated[index] = rule;
                    }
                }
                if (updated.SequenceEqual(_rules))
                {
                    return;
                }

                var cache = updated.ToDictionary(rule => rule, BuildCacheEntry);
                string json = JsonSerializer.Serialize(updated, WildcardRuleJsonContext.Default.ListWildcardRule);
                FileUtility.WriteAllTextAtomic(_configPath, json);
                _rules = updated;
                _regexCache = cache;
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        public bool UpdateRule(
            WildcardRule oldRule,
            WildcardRule newRule)
        {
            ArgumentNullException.ThrowIfNull(oldRule);
            ArgumentNullException.ThrowIfNull(newRule);

            _lock.EnterWriteLock();
            try
            {
                WildcardRule? storedRule =
                    _rules.FirstOrDefault(rule =>
                        RulesEqual(rule, oldRule));

                if (storedRule == null)
                {
                    return false;
                }

                if (_rules.Any(rule =>
                        !ReferenceEquals(rule, storedRule) &&
                        RulesEqual(rule, newRule)))
                {
                    return false;
                }

                int index = _rules.IndexOf(storedRule);

                _regexCache.Remove(storedRule);
                _rules[index] = newRule;
                UpdateCacheForRule(newRule);
                SaveRules();
                return true;
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        public void RemoveRule(WildcardRule rule)
        {
            ArgumentNullException.ThrowIfNull(rule);

            _lock.EnterWriteLock();
            try
            {
                WildcardRule? storedRule =
                    _rules.FirstOrDefault(existing =>
                        RulesEqual(existing, rule));

                if (storedRule == null)
                {
                    return;
                }

                _rules.Remove(storedRule);
                _regexCache.Remove(storedRule);
                SaveRules();
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        public void ClearRules()
        {
            _lock.EnterWriteLock();
            try
            {
                _rules.Clear();
                _regexCache.Clear();
                SaveRules();
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        private void LoadRules()
        {
            _lock.EnterWriteLock();
            try
            {
                if (File.Exists(_configPath))
                {
                    string json = File.ReadAllText(_configPath);
                    var loadedRules = JsonSerializer.Deserialize(json, WildcardRuleJsonContext.Default.ListWildcardRule);
                    _rules = loadedRules ?? [];
                }
                else
                {
                    _rules = [];
                }

                RebuildCache();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Debug.WriteLine("[ERROR] Failed to load wildcard rules: " + ex.Message);
                _rules = [];
                _regexCache.Clear();
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        private void SaveRules()
        {
            try
            {
                string json = JsonSerializer.Serialize(_rules, WildcardRuleJsonContext.Default.ListWildcardRule);
                FileUtility.WriteAllTextAtomic(_configPath, json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine("[ERROR] Failed to save wildcard rules: " + ex.Message);
            }
        }


        // Converts wildcard strings (e.g. "path\to\*" or "*.exe") into compiled Regex objects.
        private void RebuildCache()
        {
            _regexCache.Clear();
            foreach (var rule in _rules)
            {
                UpdateCacheForRule(rule);
            }
        }

        private void UpdateCacheForRule(WildcardRule rule) => _regexCache[rule] = BuildCacheEntry(rule);

        private static (Regex? FolderRegex, Regex? ExeRegex) BuildCacheEntry(WildcardRule rule)
        {
            Regex? folderRegex = null;
            Regex? exeRegex = null;

            // Compile Folder Regex if it contains wildcards
            string expandedFolderPath = PathResolver.NormalizePath(rule.FolderPath);
            if (expandedFolderPath.Contains('*') || expandedFolderPath.Contains('?'))
            {
                try
                {
                    string pattern = "^" + Regex.Escape(expandedFolderPath)
                                           .Replace("\\*", ".*")
                                           .Replace("\\?", ".") + "$";


                    folderRegex = new Regex(pattern, RegexOptions.IgnoreCase);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Wildcard Cache] Invalid folder regex for {rule.FolderPath}: {ex.Message}");
                }
            }

            try
            {
                string exePattern = string.IsNullOrWhiteSpace(rule.ExeName) ? "*" : rule.ExeName.Trim();
                string regexPattern = "^" + Regex.Escape(exePattern)
                                       .Replace("\\*", ".*")
                                       .Replace("\\?", ".") + "$";

                exeRegex = new Regex(regexPattern, RegexOptions.IgnoreCase);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Wildcard Cache] Invalid exe regex for {rule.ExeName}: {ex.Message}");
            }

            return (folderRegex, exeRegex);
        }

        // Version folders (app-1.0.9015, 120.0.6099.71) change on every update, so a wildcard on them stops
        // matching. Suggest the stable parent instead, but never a drive root or a shared system folder,
        // where a wildcard would cover unrelated programs.
        private static readonly Regex VersionFolder = new(
            @"^(?:.*[-_])?\d+(?:[._-]\d+)+$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly string[] BroadFolders =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        ];

        public static string? SuggestFolder(string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return null;
            }

            string? folder = Path.GetDirectoryName(exePath);
            // Not a real folder: the rule must cover the whole distro and match on the program name.
            if (Path.GetFileName(folder) == WslOpenSnitchBridge.UnknownFolder) folder = Path.GetDirectoryName(folder);

            for (int level = 0;
                 level < 3 && folder != null && VersionFolder.IsMatch(Path.GetFileName(folder));
                 level++)
            {
                string? parent = Path.GetDirectoryName(folder);
                if (parent == null
                    || string.Equals(Path.GetPathRoot(parent), parent, StringComparison.OrdinalIgnoreCase)
                    || BroadFolders.Any(broad =>
                        !string.IsNullOrEmpty(broad)
                        && string.Equals(
                            Path.TrimEndingDirectorySeparator(parent),
                            Path.TrimEndingDirectorySeparator(broad),
                            StringComparison.OrdinalIgnoreCase)))
                {
                    break;
                }

                folder = parent;
            }

            return folder;
        }

        private static bool RulesEqual(
            WildcardRule left,
            WildcardRule right)
        {
            static bool Equal(string? a, string? b) =>
                string.Equals(
                    a?.Trim(),
                    b?.Trim(),
                    StringComparison.OrdinalIgnoreCase);

            return
                Equal(
                    PathResolver.NormalizePath(left.FolderPath)
                        .TrimEnd('\\', '/'),
                    PathResolver.NormalizePath(right.FolderPath)
                        .TrimEnd('\\', '/')) &&
                Equal(
                    string.IsNullOrWhiteSpace(left.ExeName)
                        ? "*"
                        : left.ExeName,
                    string.IsNullOrWhiteSpace(right.ExeName)
                        ? "*"
                        : right.ExeName) &&
                Equal(left.Action, right.Action) &&
                left.Protocol == right.Protocol &&
                Equal(left.LocalPorts, right.LocalPorts) &&
                Equal(left.RemotePorts, right.RemotePorts) &&
                Equal(left.RemoteAddresses, right.RemoteAddresses);
        }

        // A folder prefix only matches on a separator boundary: "C:\Tools" must not match "C:\ToolsEvil\x.exe".
        public static bool IsInFolder(string? path, string? folder)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(folder))
            {
                return false;
            }

            string root = folder.TrimEnd('\\', '/');

            if (root.Length == 0 || path.Length <= root.Length)
            {
                return false;
            }

            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && (path[root.Length] == '\\' || path[root.Length] == '/');
        }

        public WildcardRule? Match(string path) => Match(path, ignoreOnly: false);

        internal bool ShouldIgnoreNotification(string path) => Match(path, ignoreOnly: true) != null;

        // For connections answered one by one (WSL): the rule must apply outbound and cover this exact connection,
        // because there is no Windows rule to enforce its protocol, port and address limits.
        public WildcardRule? MatchOutbound(PendingConnectionViewModel pending) =>
            Match(pending.AppPath, ignoreOnly: false, rule =>
                !rule.Action.Contains("Inbound", StringComparison.OrdinalIgnoreCase) &&
                FirewallDataService.WildcardCoversConnection(rule, pending));

        private WildcardRule? Match(string path, bool ignoreOnly, Func<WildcardRule, bool>? accepts = null)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            // Preserve the regular rule lookup's path resolution outside the lock. Notification
            // lookups can skip path resolution altogether when there are no active Ignore rules.
            string? normalizedPath = ignoreOnly ? null : PathResolver.NormalizePath(path);
            string? fileName = Path.GetFileName(normalizedPath);
            _lock.EnterReadLock();
            try
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                foreach (var rule in _rules)
                {
                    if (rule.IsIgnore != ignoreOnly ||
                        (ignoreOnly && (rule.IgnoreUntil == null || rule.IgnoreUntil <= now)))
                    {
                        continue;
                    }

                    if (accepts != null && !accepts(rule))
                    {
                        continue;
                    }

                    if (!_regexCache.TryGetValue(rule, out var regexes))
                    {
                        continue;
                    }

                    normalizedPath ??= PathResolver.NormalizePath(path);
                    fileName ??= Path.GetFileName(normalizedPath);
                    string expandedFolderPath = PathResolver.NormalizePath(rule.FolderPath);
                    bool isFolderMatch = false;

                    if (regexes.FolderRegex != null)
                    {
                        // Use the cached Regex for folder wildcards
                        string? directoryName = Path.GetDirectoryName(normalizedPath);
                        if (directoryName != null && regexes.FolderRegex.IsMatch(directoryName))
                        {
                            isFolderMatch = true;
                        }
                        // Fallback: Check if the regex was meant to match the full path prefix
                        else if (regexes.FolderRegex.IsMatch(normalizedPath))
                        {
                            isFolderMatch = true;
                        }
                    }
                    else
                    {
                        if (IsInFolder(normalizedPath, expandedFolderPath))
                        {
                            isFolderMatch = true;
                        }
                    }

                    if (isFolderMatch)
                    {
                        if (regexes.ExeRegex != null)
                        {
                            if (regexes.ExeRegex.IsMatch(fileName))
                            {
                                return rule;
                            }
                        }
                        else
                        {
                            if (rule.ExeName == "*" || rule.ExeName == "*.exe")
                            {
                                return rule;
                            }
                        }
                    }
                }
            }
            finally
            {
                _lock.ExitReadLock();
            }

            return null;
        }

        public void Dispose()
        {
            _lock?.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
