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
        // Feed XML directly without starting the Security watcher or changing audit policy.
        var listener = new FirewallEventListenerService(data, wildcardRules, () => true, log.Add, new AppSettings(), null!);
        listener.PendingConnectionDetected += notifications.Add;
        var processEvent = typeof(FirewallEventListenerService)
            .GetMethod("ProcessFirewallBlockEventAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, int?, Task>>(listener);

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

        foreach (string decision in new[] { "Allow", "Block", "TemporaryAllow" })
        {
            var rule = SystemIcmpv6Rule.Create(pending, decision);
            Assert(rule.ApplicationName == "System" && rule.IsEnabled &&
                rule.Direction == Directions.Incoming && rule.Protocol == 58 &&
                rule.RemoteAddresses == peer && rule.LocalAddresses == local &&
                rule.IcmpTypesAndCodes == "*" && rule.LocalPorts == "" && rule.RemotePorts == "" &&
                rule.Status == (decision == "Block" ? "Block" : "Allow"),
                $"{decision} must cover just the incoming ICMPv6 address pair.");
            var repeat = SystemIcmpv6Rule.Create(pending, decision);
            Assert((repeat.Name != rule.Name) == (decision == "TemporaryAllow"),
                "Only temporary decisions should have unique timer keys.");

            // Windows can return an individual IPv6 address as a single-address range.
            rule.RemoteAddresses = $"{peer}-{peer}";
            rule.LocalAddresses = $"{local}-{local}";
            cache.Set("EventMatchRulesList", new List<AdvancedRuleViewModel> { rule }, TimeSpan.FromMinutes(1));
            Assert(await data.CheckfirewallRulestatusAsync(pending) ==
                (decision == "Block" ? firewallRulestatus.MfwBlock : firewallRulestatus.MfwAllow),
                $"The matching rule must retain the {decision} decision.");
            await Check("Same pair after " + decision, false, source: peer, destination: local, rule: rule);
            await Check("Different peer", true, source: "2001:db8::3", destination: local, rule: rule);
            await Check("Different local address", true, source: peer, destination: "2001:db8::4", rule: rule);
            await Check("Other protocol", true, source: peer, destination: local, protocol: "17", rule: rule);
            await Check("Reverse direction", true, direction: "%%14593", source: local, destination: peer, rule: rule);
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

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        static void MustReject(PendingConnectionViewModel invalid)
        {
            try { SystemIcmpv6Rule.Create(invalid, "Allow"); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("An unsafe System rule was accepted.");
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

            foreach (var pending in notifications)
            {
                listener.ClearPendingNotification(pending.AppPath, pending.Direction);
            }
        }
    }
}
