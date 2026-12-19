using MinimalFirewall;
using MinimalFirewall.TypedObjects;
using System.Reflection;

internal static class ConnectionEventChecks
{
    public static async Task RunAsync()
    {
        using var wildcardRules = new WildcardRuleService(
            Path.Combine(AppContext.BaseDirectory, "connection-event-fixture-wildcards.json"));
        var data = new FirewallDataService(null!, wildcardRules, null!, null!);
        var cache = (SlidingCache)typeof(FirewallDataService)
            .GetField("_localCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(data)!;

        var log = new List<string>();
        var notifications = new List<PendingConnectionViewModel>();
        var processEventMethod = typeof(FirewallEventListenerService)
            .GetMethod("ProcessFirewallBlockEventAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var settings = new AppSettings();

        await Check("Reported System event", shouldNotify: false, pid: "4");
        await Check("Scoped and expanded IPv6 addresses", shouldNotify: false,
            app: "SYSTEM", source: "fe80::1%12", destination: "FF02:0:0:0:0:0:0:1%12", pid: "0x00000004");
        await Check("Executable targeting the same group", shouldNotify: true, app: @"C:\Fixture\app.exe");
        await Check("System with an attributed service", shouldNotify: true, service: "ExampleService");
        await Check("Non-System PID", shouldNotify: true, pid: "0");
        await Check("System UDP to the same group", shouldNotify: true, protocol: "17");
        await Check("System ICMPv6 to a unicast address", shouldNotify: true, destination: "fe80::2");
        await Check("System ICMPv6 to another multicast group", shouldNotify: true, destination: "ff02::1:3");
        await Check("Non-link-local sender", shouldNotify: true, source: "2001:db8::1");
        await Check("Outbound event with the same local and remote addresses", shouldNotify: true,
            direction: "%%14593", source: "ff02::1", destination: "fe80::1");
        await Check("Existing outbound multicast suppression", shouldNotify: false, direction: "%%14593");
        await Check("Ordinary blocked outbound application", shouldNotify: true,
            app: @"C:\Fixture\app.exe", protocol: "6", direction: "%%14593", destination: "2001:db8::2", pid: "0");

        // A service host that could not be identified is reported as "Unknown Service", and a decision
        // on that popup creates one rule for each word. Issue #238: the Block rule must stop the popup.
        string serviceHost = Path.Combine(Environment.SystemDirectory, "svchost.exe");
        await Check("Unidentified service host", true, app: serviceHost, protocol: "6", direction: "%%14593", destination: "2001:db8::2", pid: "0");
        await Check("Unidentified service host after Block", false, app: serviceHost, protocol: "6", direction: "%%14593",
            destination: "2001:db8::2", pid: "0", rule: ServiceRule("Unknown", "Block"));
        // That Allow rule opens nothing in Windows, so the popup must stay.
        await Check("Unidentified service host after Allow", true, app: serviceHost, protocol: "6", direction: "%%14593",
            destination: "2001:db8::2", pid: "0", rule: ServiceRule("Unknown", "Allow"));
        await Check("Unidentified service host with a rule for another service", true, app: serviceHost, protocol: "6", direction: "%%14593",
            destination: "2001:db8::2", pid: "0", rule: ServiceRule("Dnscache", "Block"));

        AdvancedRuleViewModel ServiceRule(string service, string status) => new()
        {
            Name = "MFW - " + service, IsEnabled = true, Status = status, Direction = Directions.Outgoing, Protocol = 6,
            ApplicationName = PathResolver.NormalizePath(serviceHost), ServiceName = service, LocalPorts = "*", RemotePorts = "*",
            LocalAddresses = "*", RemoteAddresses = "*", Profiles = "All", InterfaceTypes = "All", IcmpTypesAndCodes = "",
            Grouping = MFWConstants.MainRuleGroup
        };

        const string peer = "2001:db8::1";
        const string local = "2001:db8::2";
        await Check("Incoming System ICMPv6", true, source: peer, destination: local, pid: "4", destPort: "128");
        var pending = notifications.Single();
        Assert(PathResolver.NormalizePath("SYSTEM") == "System" &&
            !PathResolver.IsSystemApplication(@"C:\Fixture\System"), "Only the literal System is special.");
        Assert(!FirewallActionsService.IsOrphanedApplication("System") &&
            FirewallActionsService.IsOrphanedApplication(Path.Combine(AppContext.BaseDirectory, "missing-fixture.exe")),
            "Cleanup must preserve System without exempting missing programs.");
        var details = NotifierForm.BuildConnectionDetails(pending);
        Assert(details.Contains(("Remote", peer)) && details.Contains(("Local", local)),
            "System alerts must show both endpoints without a fictitious port.");

        string expiryPath = Path.Combine(AppContext.BaseDirectory, $"connection-event-expiry-{Guid.NewGuid():N}.json");
        try
        {
            await CheckScopedDecisions(new TemporaryRuleManager(expiryPath));
            CheckTemporaryFailures(pending, expiryPath);
        }
        finally
        {
            File.Delete(expiryPath);
        }

        pending.ProcessId = "0x00000004";
        Assert(SystemIcmpv6Rule.Create(pending, "Allow").ApplicationName == "System", "Hex PID 4");
        foreach (var invalid in new[] { "", "*", "::", "ff02::1", "fe80::1%12", "192.0.2.1", "2001:db8::/32" })
        {
            pending.RemoteAddress = invalid;
            MustReject(pending);
            pending.RemoteAddress = peer;
            pending.LocalAddress = invalid;
            MustReject(pending);
            pending.LocalAddress = local;
        }
        pending.ProcessId = "40";
        MustReject(pending);
        pending.ProcessId = "4";
        pending.ServiceName = "ExampleService";
        Assert(!SystemIcmpv6Rule.AppliesTo(pending), "Service decisions must stay service-specific.");
        pending.ServiceName = "";
        pending.AppPath = @"C:\Fixture\System";
        Assert(!SystemIcmpv6Rule.AppliesTo(pending), "A file named System is an ordinary application.");
        pending.AppPath = "System";
        pending.Protocol = "6";
        Assert(!SystemIcmpv6Rule.AppliesTo(pending), "TCP must not use the ICMPv6 decision path.");
        pending.Protocol = "58";
        pending.Direction = "Outgoing";
        Assert(!SystemIcmpv6Rule.AppliesTo(pending), "Outgoing decisions must stay on their existing path.");
        Console.WriteLine("Blocked-connection notification and System ICMPv6 decision checks passed.");

        static void MustReject(PendingConnectionViewModel invalid)
        {
            try { SystemIcmpv6Rule.Create(invalid, "Allow"); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("An unsafe System rule was accepted.");
        }

        async Task CheckScopedDecisions(TemporaryRuleManager temporaryRules)
        {
            foreach (string decision in new[] { "Allow", "Block", "TemporaryAllow" })
            {
                bool temporary = decision == "TemporaryAllow";
                var duration = TimeSpan.FromMinutes(2);
                var writtenRules = new List<AdvancedRuleViewModel>();
                string? timerName = null;
                SystemIcmpv6Rule.Apply(pending, decision, duration, writtenRules.Add, temporaryRules,
                    (name, remaining) =>
                    {
                        timerName = name;
                        Assert(remaining > TimeSpan.Zero && remaining <= duration &&
                            new TemporaryRuleManager(expiryPath).GetActiveRules().ContainsKey(name),
                            "Temporary Allow must persist its expiry and start the timer for the remaining duration.");
                    },
                    _ => throw new InvalidOperationException("A successful decision must leave the new rule in place."));

                var rule = writtenRules.Single();
                Assert(timerName == (temporary ? rule.Name : null), "Only Temporary Allow should start a timer.");
                Assert(rule.ApplicationName == "System" && rule.IsEnabled &&
                    rule.Direction == Directions.Incoming && rule.Protocol == 58 &&
                    rule.RemoteAddresses == peer && rule.LocalAddresses == local &&
                    rule.IcmpTypesAndCodes == "*" && rule.LocalPorts == "" && rule.RemotePorts == "" &&
                    rule.Status == (decision == "Block" ? "Block" : "Allow"),
                    $"{decision} must cover just the incoming ICMPv6 address pair.");
                var repeat = SystemIcmpv6Rule.Create(pending, decision);
                Assert((repeat.Name != rule.Name) == temporary, "Only temporary decisions should have unique timer keys.");

                // Windows can return an individual IPv6 address as a single-address range.
                rule.RemoteAddresses = $"{peer}-{peer}";
                rule.LocalAddresses = $"{local}-{local}";
                cache.Set("EventMatchRulesList", new List<AdvancedRuleViewModel> { rule }, TimeSpan.FromMinutes(1));
                Assert(await data.CheckfirewallRulestatusAsync(pending) ==
                    (decision == "Block" ? firewallRulestatus.MfwBlock : firewallRulestatus.MfwAllow),
                    $"The matching rule must retain the {decision} decision.");
                await Check("Same pair after " + decision, false, source: peer, destination: local, rule: rule, destPort: "128");
                await Check("Different peer", true, source: "2001:db8::3", destination: local, rule: rule);
                await Check("Different local address", true, source: peer, destination: "2001:db8::4", rule: rule);
                await Check("Other protocol", true, source: peer, destination: local, protocol: "17", rule: rule);
                await Check("Reverse direction", true, direction: "%%14593", source: local, destination: peer, rule: rule);
                if (temporary)
                {
                    temporaryRules.Remove(rule.Name);
                    await Check("Same pair after Temporary Allow expires", true, source: peer, destination: local);
                }
            }
        }

        async Task Check(string name, bool shouldNotify, string app = "System", string pid = "0x4",
            string source = "fe80::1", string destination = "ff02::1", string protocol = "58",
            string direction = "%%14592", string service = "", AdvancedRuleViewModel? rule = null, string destPort = "0")
        {
            // Keep the rule lookup in memory so these checks never depend on host firewall rules.
            var rules = new List<AdvancedRuleViewModel>();
            if (rule != null) rules.Add(rule);
            cache.Set("EventMatchRulesList", rules, TimeSpan.FromMinutes(1));
            log.Clear();
            notifications.Clear();
            // Replay with fresh pending and snooze state, without starting the Security watcher.
            using var listener = new FirewallEventListenerService(data, wildcardRules, () => true, log.Add, settings, null!);
            listener.PendingConnectionDetected += notifications.Add;
            var processEvent = processEventMethod.CreateDelegate<Func<string, int?, Task>>(listener);
            await processEvent($"""
                <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
                  <System><EventID>5157</EventID></System>
                  <EventData>
                    <Data Name="ProcessID">{pid}</Data>
                    <Data Name="Application">{app}</Data>
                    <Data Name="Direction">{direction}</Data>
                    <Data Name="SourceAddress">{source}</Data>
                    <Data Name="SourcePort">0</Data>
                    <Data Name="DestAddress">{destination}</Data>
                    <Data Name="DestPort">{destPort}</Data>
                    <Data Name="Protocol">{protocol}</Data>
                    <Data Name="ServiceName">{service}</Data>
                  </EventData>
                </Event>
                """, null);

            if (notifications.Count != (shouldNotify ? 1 : 0) ||
                log.Any(message => message.StartsWith("[FATAL ERROR", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"{name}: expected {(shouldNotify ? "one notification" : "no notification")}. " +
                    string.Join(Environment.NewLine, log));
            }
        }
    }

    private static void CheckTemporaryFailures(PendingConnectionViewModel pending, string expiryPath)
    {
        var duration = TimeSpan.FromMinutes(2);
        var unwritableStore = new TemporaryRuleManager(Path.Combine(expiryPath, "expiry.json"));
        ExpectFailure<IOException>(() => SystemIcmpv6Rule.Apply(pending, "TemporaryAllow", duration,
            _ => throw new InvalidOperationException("A failed expiry write must prevent firewall rule creation."),
            unwritableStore,
            (_, _) => throw new InvalidOperationException("A failed expiry write must prevent timer setup."),
            _ => throw new InvalidOperationException("No firewall rule was written.")));
        Assert(unwritableStore.GetActiveRules().Count == 0, "A failed expiry write must leave no in-memory registration.");

        var temporaryRules = new TemporaryRuleManager(expiryPath);
        var firewallRules = new HashSet<string> { "Existing System rule" };
        var timerFailure = new IOException("Injected timer failure.");
        var error = ExpectFailure<IOException>(() => SystemIcmpv6Rule.Apply(pending, "TemporaryAllow", duration,
            rule => firewallRules.Add(rule.Name), temporaryRules, (_, _) => throw timerFailure,
            name => Assert(firewallRules.Remove(name), "Rollback must delete the temporary rule it just wrote.")));
        Assert(ReferenceEquals(error, timerFailure) && firewallRules.SetEquals(["Existing System rule"]) &&
            temporaryRules.GetActiveRules().Count == 0 && new TemporaryRuleManager(expiryPath).GetActiveRules().Count == 0,
            "Timer failure must report the original error and remove the new rule and saved expiry.");

        string? remainingRule = null;
        var rollbackFailure = new UnauthorizedAccessException("Injected rollback failure.");
        var combined = ExpectFailure<AggregateException>(() => SystemIcmpv6Rule.Apply(pending, "TemporaryAllow", duration,
            rule => remainingRule = rule.Name, temporaryRules, (_, _) => throw timerFailure, _ => throw rollbackFailure));
        Assert(combined.InnerExceptions.SequenceEqual([timerFailure, rollbackFailure]) && remainingRule != null &&
            new TemporaryRuleManager(expiryPath).GetActiveRules().ContainsKey(remainingRule),
            "When rollback fails, report both errors and keep the saved expiry for startup cleanup.");
    }

    private static T ExpectFailure<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
