using System.Text.Json;
using MinimalFirewall;

internal static class InstallationChecks
{
    internal static void Run()
    {
        string directory = Path.Combine(Path.GetTempPath(), "minimalfirewall-install-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string executable = Path.Combine(directory, "MinimalFirewall.exe");
            foreach (string file in new[] { "MinimalFirewall.exe", "MinimalFirewall.dll", "MinimalFirewall.runtimeconfig.json", "Declared.dll", "wintrust.dll" })
                File.WriteAllText(Path.Combine(directory, file), "synthetic asset");
            string manifestPath = Path.Combine(directory, "MinimalFirewall.deps.json");
            var target = new Dictionary<string, object>
            {
                ["Synthetic/1.0"] = new { runtime = new Dictionary<string, object> { ["Declared.dll"] = new { } } }
            };
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
            {
                runtimeTarget = new { name = ".NETCoreApp,Version=v10.0/win-x64" },
                targets = new Dictionary<string, object> { [".NETCoreApp,Version=v10.0/win-x64"] = target }
            }));
            var files = ServiceInstallation.SelectRuntimeFiles(executable, bundled: false);
            if (!files.Contains(Path.Combine(directory, "Declared.dll")) || files.Contains(Path.Combine(directory, "wintrust.dll")))
                throw new InvalidOperationException("Only declared runtime dependencies may be staged as SYSTEM code.");
            var bundle = ServiceInstallation.SelectRuntimeFiles(executable, bundled: true);
            if (!bundle.SequenceEqual(new[] { executable })) throw new InvalidOperationException("A single-file bundle must not promote loose DLLs.");
            string link = directory + "-latest";
            using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{directory}\"") { CreateNoWindow = true })!) mklink.WaitForExit();
            try
            {
                if (!Directory.Exists(link)) throw new InvalidOperationException("The junction fixture was not created.");
                if (!string.Equals(ServiceInstallation.ResolveDirectory(link), directory, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(ServiceInstallation.ResolveDirectory(directory), directory, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Installing through a junction must use the real directory.");
            }
            finally { if (Directory.Exists(link)) Directory.Delete(link); }
            string userDirectory = Path.Combine(directory, "user-preferences");
            Directory.CreateDirectory(userDirectory);
            File.WriteAllText(Path.Combine(directory, "settings.json"), "legacy settings");
            File.WriteAllText(Path.Combine(directory, "notifier_layout.json"), "legacy layout");
            File.WriteAllText(Path.Combine(userDirectory, "settings.json"), "retained settings");
            try
            {
                ConfigPathManager.CopyMissingUserPreferences(directory, userDirectory);
                ConfigPathManager.CopyMissingUserPreferences(directory, userDirectory);
                if (File.ReadAllText(Path.Combine(userDirectory, "settings.json")) != "retained settings" ||
                    File.ReadAllText(Path.Combine(userDirectory, "notifier_layout.json")) != "legacy layout")
                    throw new InvalidOperationException("Preference migration must preserve existing files and support retries.");
            }
            finally
            {
                foreach (string file in Directory.EnumerateFiles(userDirectory)) File.Delete(file);
                Directory.Delete(userDirectory);
            }
            File.Delete(manifestPath);
            try { ServiceInstallation.SelectRuntimeFiles(executable, bundled: false); }
            catch (FileNotFoundException) { return; }
            throw new InvalidOperationException("An unbundled install must require its dependency manifest.");
        }
        finally
        {
            // This directory is a fresh, fixed-prefix fixture beneath the system temp directory.
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }
}
