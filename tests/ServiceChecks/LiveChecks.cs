using System.Diagnostics;
using MinimalFirewall;

internal static class LiveChecks
{
    // Opt-in deployment check. Unlike the default checks, this temporarily adds a rule for a disposable executable.
    internal static void Run()
    {
        if (!FirewallRuntime.IsElevated) throw new UnauthorizedAccessException("Run the live probe as an elevated administrator.");
        FirewallRuntime.Initialize(service: false);
        int serviceId = ServiceInstallation.GetServiceProcessId();
        if (serviceId <= 0) throw new InvalidOperationException("The installed service must be running.");
        if (Process.GetProcessesByName("MinimalFirewall").Any(p => p.Id != serviceId))
            throw new InvalidOperationException("Close every Minimal Firewall UI before proving headless wildcard application.");

        string directory = Path.Combine(Path.GetTempPath(), "MinimalFirewall-WildcardProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sourceDirectory = AppContext.BaseDirectory;
        string[] sourceFiles = ServiceInstallation.SelectRuntimeFiles(Environment.ProcessPath!, bundled: false);
        var copied = new List<string>();
        using var client = new ServiceClient();
        var rule = new WildcardRule { FolderPath = directory, ExeName = "*.exe", Action = "Block (Outgoing)" };
        Process? child = null;
        bool definitionAdded = false;
        var firewall = new FirewallRuleService();
        using var wildcards = new WildcardRuleService();
        var data = new FirewallDataService(firewall, wildcards, new UwpService(firewall), new RuleTimestampService());
        try
        {
            foreach (string source in sourceFiles)
            {
                string target = Path.Combine(directory, Path.GetRelativePath(sourceDirectory, source));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target);
                copied.Add(target);
            }
            client.Execute(ServiceRequest.FromTask(new FirewallTask(FirewallTaskType.AddWildcardRule, rule)));
            definitionAdded = true;
            string probe = Path.Combine(directory, "ServiceChecks.exe");
            child = Process.Start(new ProcessStartInfo(probe, "--hold") { UseShellExecute = false, CreateNoWindow = true })
                ?? throw new InvalidOperationException("Could not start the disposable probe.");
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(20))
            {
                data.InvalidateRuleCache();
                var rules = data.GetAllFirewallRulesAsync(CancellationToken.None).GetAwaiter().GetResult();
                if (rules.Any(r => string.Equals(r.ApplicationName, probe, StringComparison.OrdinalIgnoreCase)
                    && r.Grouping == MFWConstants.WildcardRuleGroup && r.Status == "Block"))
                {
                    Console.WriteLine("Live wildcard probe passed: service created the scoped Block rule with no UI process running.");
                    return;
                }
                Thread.Sleep(250);
            }
            throw new InvalidOperationException("The service did not apply the wildcard rule while no UI was running.");
        }
        finally
        {
            if (child != null)
            {
                if (!child.HasExited) { child.Kill(); child.WaitForExit(); }
                child.Dispose();
            }
            if (definitionAdded)
                client.Execute(ServiceRequest.FromTask(new FirewallTask(FirewallTaskType.RemoveWildcardRule,
                    new DeleteWildcardRulePayload { Wildcard = rule })));
            foreach (string file in copied) File.Delete(file);
            foreach (string subdirectory in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories).OrderByDescending(p => p.Length))
                Directory.Delete(subdirectory);
            Directory.Delete(directory);
        }
    }
}
