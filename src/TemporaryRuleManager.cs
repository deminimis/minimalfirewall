using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MinimalFirewall
{
    public class TemporaryRuleManager
    {
        private readonly string _storagePath;
        private readonly ConcurrentDictionary<string, DateTime> _temporaryRules;
        private readonly object _fileLock = new object();

        public TemporaryRuleManager() : this(ConfigPathManager.GetConfigPath("temporary_rules.json"))
        {
        }

        internal TemporaryRuleManager(string storagePath)
        {
            _storagePath = storagePath;
            _temporaryRules = Load();
        }

        private ConcurrentDictionary<string, DateTime> Load()
        {
            try
            {
                lock (_fileLock)
                {
                    if (File.Exists(_storagePath))
                    {
                        string json = File.ReadAllText(_storagePath);
                        var rules = JsonSerializer.Deserialize(json, TempRuleJsonContext.Default.DictionaryStringDateTime);
                        return new ConcurrentDictionary<string, DateTime>(rules ?? [], StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ERROR] Failed to load temporary rules: {ex.Message}");
            }
            return new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        }

        private void Save(bool requirePersistence = false)
        {
            lock (_fileLock)
            {
                try
                {
                    // Ensure the directory exists before writing
                    string? dir = Path.GetDirectoryName(_storagePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    var rulesToSave = new Dictionary<string, DateTime>(_temporaryRules, StringComparer.OrdinalIgnoreCase);
                    string json = JsonSerializer.Serialize(rulesToSave, TempRuleJsonContext.Default.DictionaryStringDateTime);
                    FileUtility.WriteAllTextAtomic(_storagePath, json);
                }
                catch (Exception ex) when (!requirePersistence)
                {
                    Debug.WriteLine($"[ERROR] Failed to save temporary rules: {ex.Message}");
                }
            }
        }

        public void Add(string ruleName, DateTime expiryTimeUtc)
        {
            _temporaryRules[ruleName] = expiryTimeUtc;
            Save();
        }

        internal void AddPersisted(string ruleName, DateTime expiryTimeUtc)
        {
            lock (_fileLock)
            {
                if (!_temporaryRules.TryAdd(ruleName, expiryTimeUtc))
                    throw new InvalidOperationException($"Temporary rule '{ruleName}' is already tracked.");

                try
                {
                    Save(requirePersistence: true);
                }
                catch
                {
                    _temporaryRules.TryRemove(ruleName, out _);
                    throw;
                }
            }
        }

        public void Remove(string ruleName)
        {
            if (_temporaryRules.TryRemove(ruleName, out _))
            {
                Save();
            }
        }

        public Dictionary<string, DateTime> GetExpiredRules()
        {
            var now = DateTime.UtcNow;
            return _temporaryRules
                .Where(kvp => kvp.Value <= now)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        }

        public Dictionary<string, DateTime> GetRulesByPrefix(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return new Dictionary<string, DateTime>(
                    StringComparer.OrdinalIgnoreCase);
            }

            return _temporaryRules
                .Where(kvp =>
                    kvp.Key.StartsWith(
                        prefix,
                        StringComparison.OrdinalIgnoreCase))
                .ToDictionary(
                    kvp => kvp.Key,
                    kvp => kvp.Value,
                    StringComparer.OrdinalIgnoreCase);
        }

        public Dictionary<string, DateTime> GetActiveRules()
        {
            var now = DateTime.UtcNow;
            return _temporaryRules
                .Where(kvp => kvp.Value > now)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        }
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(Dictionary<string, DateTime>))]
    internal partial class TempRuleJsonContext : JsonSerializerContext { }
}
