using System.Diagnostics;
using System.IO;

namespace MinimalFirewall
{
    internal static class ConfigPathManager
    {
        private static readonly string _exeDirectory = Path.GetDirectoryName(Environment.ProcessPath)!;

        private static readonly string _standardAppDataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MinimalFirewall");
        internal static readonly string ServiceDataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MinimalFirewall");
        private static bool HasServiceData => File.Exists(Path.Combine(ServiceDataDirectory, "settings.json"));
        private static readonly HashSet<string> _machineConfigFiles = new(StringComparer.OrdinalIgnoreCase)
        {
            "wildcard_rules.json", "known_state.json", "foreign_rules_baseline.json",
            "temporary_rules.json", "trusted_publishers.json", "rule_timestamps.json"
        };

        // read/write settings logic
        private static readonly string _activeRootDirectory = DetermineActivePath();

        private static string DetermineActivePath()
        {
            string exeSettings = Path.Combine(_exeDirectory, "settings.json");
            string appDataSettings = Path.Combine(_standardAppDataDirectory, "settings.json");

            // Portable Mode. If settings exist next to the EXE, always use that.
            if (File.Exists(exeSettings))
            {
                return _exeDirectory;
            }

            // Installed Mode. If settings exist in AppData, use that.
            if (File.Exists(appDataSettings))
            {
                return _standardAppDataDirectory;
            }

            // Default for new users.
            return _exeDirectory;
        }

        private static readonly List<string> _managedConfigFiles =
        [
            "wildcard_rules.json",
            "known_state.json",
            "foreign_rules_baseline.json",
            "temporary_rules.json",
            "debug_log.txt",
            "changelog.json",
            "uwp_apps.json",
            "trusted_publishers.json",
            "rule_timestamps.json"
        ];

        public static void EnsureStorageDirectoryExists()
        {
            if (FirewallRuntime.IsInitialized && !FirewallRuntime.IsPolicyOwner && !FirewallRuntime.UsesService)
            {
                Directory.CreateDirectory(_standardAppDataDirectory);
                return;
            }
            try
            {
                string directory = Path.GetDirectoryName(GetSettingsPath())!;
                if (!Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ERROR] Could not create storage directory: {ex.Message}");
            }
        }

        public static string GetConfigPath(string fileName)
        {
            string directory = FirewallRuntime.IsService ||
                ((FirewallRuntime.UsesService || HasServiceData) && _machineConfigFiles.Contains(fileName))
                ? ServiceDataDirectory
                : FirewallRuntime.UsesService || (FirewallRuntime.IsInitialized && !FirewallRuntime.IsPolicyOwner) ? _standardAppDataDirectory : _activeRootDirectory;
            return Path.Combine(directory, fileName);
        }

        public static string GetSettingsPath()
        {
            string directory = FirewallRuntime.IsService || (!FirewallRuntime.UsesService && HasServiceData) ? ServiceDataDirectory :
                FirewallRuntime.UsesService ? _standardAppDataDirectory : _activeRootDirectory;
            return Path.Combine(directory, "settings.json");
        }

        internal static string GetLegacyConfigDirectory() => _activeRootDirectory;

        internal static void MigrateUserPreferences(string legacyDirectory)
            => CopyMissingUserPreferences(legacyDirectory, _standardAppDataDirectory);

        internal static void CopyMissingUserPreferences(string legacyDirectory, string userDirectory)
        {
            Directory.CreateDirectory(userDirectory);
            foreach (string name in new[] { "settings.json", "dashboard_layout.json", "notifier_layout.json", "app_integrity.json", "uwp_apps.json" })
            {
                string source = Path.Combine(legacyDirectory, name);
                string destination = Path.Combine(userDirectory, name);
                if (File.Exists(source) && !File.Exists(destination)) File.Copy(source, destination);
            }
        }

        public static string GetExeDirectory() => _exeDirectory;
        public static string GetStandardAppDataDirectory() => _standardAppDataDirectory;

        public static bool IsPortableMode() => !FirewallRuntime.IsService && !FirewallRuntime.UsesService &&
            string.Equals(_activeRootDirectory, _exeDirectory, StringComparison.OrdinalIgnoreCase);

        public static List<string> GetManagedConfigFileNames() => _managedConfigFiles;
    }
}
