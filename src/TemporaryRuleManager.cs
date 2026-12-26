using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MinimalFirewall
{
    public class TemporaryRuleManager
    {
        private readonly string _storagePath;
        private Dictionary<string, DateTime> _temporaryRules;
        private readonly object _fileLock = new object();

        public TemporaryRuleManager() : this(ConfigPathManager.GetConfigPath("temporary_rules.json"))
        {
        }

        internal TemporaryRuleManager(string storagePath)
        {
            _storagePath = storagePath;
            _temporaryRules = Load();
        }

        private Dictionary<string, DateTime> Load()
        {
            try
            {
                lock (_fileLock)
                {
                    if (File.Exists(_storagePath))
                    {
                        string json = File.ReadAllText(_storagePath);
                        var rules = JsonSerializer.Deserialize(json, TempRuleJsonContext.Default.DictionaryStringDateTime);
                        return new Dictionary<string, DateTime>(rules ?? [], StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ERROR] Failed to load temporary rules: {ex.Message}");
            }
            return new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        }

        private void Save(Dictionary<string, DateTime> rules)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_storagePath))!);
            string json = JsonSerializer.Serialize(rules, TempRuleJsonContext.Default.DictionaryStringDateTime);
            FileUtility.WriteAllTextAtomic(_storagePath, json);
            _temporaryRules = rules;
        }

        internal void Grant(IReadOnlyList<AdvancedRuleViewModel> rules, TimeSpan duration,
            Action<Guid, DateTime, Action> armExpiry, Action<AdvancedRuleViewModel> writeRule,
            Action<IEnumerable<string>> deleteRules)
        {
            if (duration <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(duration));

            Guid grantId = Guid.NewGuid();
            string[] names = rules.Select(rule => rule.Name).ToArray();
            lock (_fileLock)
            {
                DateTime expiryUtc = DateTime.UtcNow.Add(duration);
                var pending = new Dictionary<string, DateTime>(_temporaryRules, StringComparer.OrdinalIgnoreCase);
                foreach (string name in names)
                    pending.Add(name, expiryUtc);
                Save(pending);

                bool writeStarted = false;
                try
                {
                    armExpiry(grantId, expiryUtc, () =>
                    {
                        foreach (var rule in rules)
                        {
                            if (DateTime.UtcNow >= expiryUtc)
                                throw new InvalidOperationException("The temporary allowance expired during setup.");

                            rule.Description = TemporaryFirewallRule.GetExpiryMarker(grantId);
                            writeStarted = true;
                            writeRule(rule);
                        }

                        if (DateTime.UtcNow >= expiryUtc)
                            throw new InvalidOperationException("The temporary allowance expired during setup.");
                    });
                }
                catch (Exception setupError)
                {
                    try
                    {
                        if (writeStarted)
                            deleteRules(names);
                        Remove(names);
                    }
                    catch (Exception cleanupError)
                    {
                        throw new AggregateException("Could not roll back the temporary allowance.", setupError, cleanupError);
                    }
                    throw;
                }
            }
        }

        public void Remove(string ruleName) => Remove([ruleName]);

        internal void Remove(IEnumerable<string> ruleNames)
        {
            lock (_fileLock)
            {
                var remaining = new Dictionary<string, DateTime>(_temporaryRules, StringComparer.OrdinalIgnoreCase);
                foreach (string name in ruleNames)
                    remaining.Remove(name);
                if (remaining.Count != _temporaryRules.Count)
                    Save(remaining);
            }
        }

        internal void CleanupExpired(Action<string> deleteRule, Action<string, Exception> onFailure)
        {
            lock (_fileLock)
            {
                var now = DateTime.UtcNow;
                var removed = new List<string>();
                foreach (var (name, expiry) in _temporaryRules)
                {
                    if (expiry > now)
                        continue;

                    try
                    {
                        deleteRule(name);
                        removed.Add(name);
                    }
                    catch (Exception ex)
                    {
                        onFailure(name, ex);
                    }
                }
                Remove(removed);
            }
        }

        public Dictionary<string, DateTime> GetRulesByPrefix(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return new Dictionary<string, DateTime>(
                    StringComparer.OrdinalIgnoreCase);
            }

            lock (_fileLock)
            {
                return _temporaryRules
                    .Where(kvp => kvp.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
            }
        }

        public Dictionary<string, DateTime> GetActiveRules()
        {
            lock (_fileLock)
            {
                var now = DateTime.UtcNow;
                return _temporaryRules
                    .Where(kvp => kvp.Value > now)
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(Dictionary<string, DateTime>))]
    internal partial class TempRuleJsonContext : JsonSerializerContext { }
}
