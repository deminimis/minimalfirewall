using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MinimalFirewall
{
    public class PublisherWhitelistService
    {
        private readonly string _configPath;
        private HashSet<string> _trustedPublishers;
        private readonly object _lock = new object();

        public PublisherWhitelistService()
        {
            _configPath = ConfigPathManager.GetConfigPath("trusted_publishers.json");
            _trustedPublishers = Load();
        }

        private HashSet<string> Load()
        {
            lock (_lock)
            {
                try
                {
                    if (File.Exists(_configPath))
                    {
                        string json = File.ReadAllText(_configPath);
                        if (string.IsNullOrWhiteSpace(json))
                        {
                            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        }

                        var loaded = JsonSerializer.Deserialize(json, WhitelistJsonContext.Default.HashSetString);

                        if (loaded != null)
                        {
                            // Normalize: extract CN from full X.509 subjects for consistent matching
                            var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            bool changed = false;
                            foreach (var entry in loaded)
                            {
                                string norm = NormalizePublisherName(entry);
                                if (norm != entry)
                                {
                                    changed = true;
                                }

                                normalized.Add(norm);
                            }

                            var result = new HashSet<string>(normalized, StringComparer.OrdinalIgnoreCase);

                            // Save back if we normalized any entries
                            if (changed)
                            {
                                _trustedPublishers = result;
                                Save();
                            }

                            return result;
                        }

                        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ERROR] Failed to load publisher whitelist: {ex.Message}");
                }

                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static string NormalizePublisherName(string subject)
        {
            if (string.IsNullOrEmpty(subject))
            {
                return subject;
            }

            const string cnPrefix = "CN=";
            int cnStart = subject.IndexOf(cnPrefix, StringComparison.Ordinal);
            if (cnStart < 0)
            {
                return subject;
            }

            cnStart += cnPrefix.Length;
            int cnEnd = subject.IndexOf(',', cnStart);
            string cn = cnEnd < 0
                ? subject.Substring(cnStart).Trim()
                : subject.Substring(cnStart, cnEnd - cnStart).Trim();

            return string.IsNullOrEmpty(cn) ? subject : cn;
        }

        private void Save()
        {
            if (FirewallRuntime.IsInitialized && !FirewallRuntime.IsPolicyOwner) return;
            lock (_lock)
            {
                try
                {
                    string json = JsonSerializer.Serialize(_trustedPublishers, WhitelistJsonContext.Default.HashSetString);

                    FileUtility.WriteAllTextAtomic(_configPath, json);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ERROR] Failed to save publisher whitelist: {ex.Message}");
                }
            }
        }

        public List<string> GetTrustedPublishers()
        {
            if (FirewallRuntime.UsesService) _trustedPublishers = Load();
            lock (_lock)
            {
                return _trustedPublishers.OrderBy(p => p).ToList();
            }
        }

        public bool IsTrusted(string publisherName)
        {
            if (string.IsNullOrEmpty(publisherName))
            {
                return false;
            }

            lock (_lock)
            {
                return _trustedPublishers.Contains(publisherName);
            }
        }

        public void Add(string publisherName)
        {
            if (FirewallRuntime.UsesService)
            {
                FirewallRuntime.Client!.Execute(new() { Operation = ServiceOperation.AddPublisher, Text = publisherName });
                _trustedPublishers = Load();
                return;
            }
            if (FirewallRuntime.IsInitialized) FirewallRuntime.EnsurePolicyWriter();
            if (string.IsNullOrEmpty(publisherName))
            {
                return;
            }

            lock (_lock)
            {
                if (_trustedPublishers.Add(publisherName))
                {
                    Save();
                }
            }
        }

        public void Remove(string publisherName)
        {
            if (FirewallRuntime.UsesService)
            {
                FirewallRuntime.Client!.Execute(new() { Operation = ServiceOperation.RemovePublisher, Text = publisherName });
                _trustedPublishers = Load();
                return;
            }
            if (FirewallRuntime.IsInitialized) FirewallRuntime.EnsurePolicyWriter();
            lock (_lock)
            {
                if (_trustedPublishers.Remove(publisherName))
                {
                    Save();
                }
            }
        }
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(HashSet<string>))]
    internal partial class WhitelistJsonContext : JsonSerializerContext { }
}
