using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MinimalFirewall
{
    public class FirewallSnapshotService
    {
        private readonly string _snapshotPath;
        private readonly object _fileLock = new object();

        public FirewallSnapshotService()
        {
            _snapshotPath = ConfigPathManager.GetConfigPath("known_state.json");
        }

        internal (HashSet<string> Names, bool Exists, bool Read) LoadSnapshot()
        {
            lock (_fileLock)
            {
                try
                {
                    using var stream = new FileStream(_snapshotPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var names = JsonSerializer.Deserialize(stream, SnapshotContext.Default.HashSetString);
                    return (names ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase), true, names != null);
                }
                catch (FileNotFoundException)
                {
                    return (new HashSet<string>(StringComparer.OrdinalIgnoreCase), false, false);
                }
                catch (DirectoryNotFoundException)
                {
                    return (new HashSet<string>(StringComparer.OrdinalIgnoreCase), false, false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to load snapshot: {ex.Message}");
                    return (new HashSet<string>(StringComparer.OrdinalIgnoreCase), File.Exists(_snapshotPath), false);
                }
            }
        }

        public void SaveSnapshot(IEnumerable<string> ruleNames)
        {
            if (FirewallRuntime.IsInitialized && !FirewallRuntime.IsPolicyOwner) return;
            if (ruleNames == null)
            {
                return;
            }

            lock (_fileLock)
            {
                try
                {
                    var data = new HashSet<string>(ruleNames, StringComparer.OrdinalIgnoreCase);
                    string json = JsonSerializer.Serialize(data, SnapshotContext.Default.HashSetString);

                    FileUtility.WriteAllTextAtomic(_snapshotPath, json);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to save snapshot: {ex.Message}");
                }
            }
        }

        public void DeleteSnapshot()
        {
            if (FirewallRuntime.IsInitialized && !FirewallRuntime.IsPolicyOwner) return;
            lock (_fileLock)
            {
                try
                {
                    if (File.Exists(_snapshotPath))
                    {
                        File.Delete(_snapshotPath);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to delete snapshot: {ex.Message}");
                }
            }
        }

    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(HashSet<string>))]
    internal partial class SnapshotContext : JsonSerializerContext { }
}
