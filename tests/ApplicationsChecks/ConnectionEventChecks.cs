using MinimalFirewall;
using MinimalFirewall.TypedObjects;
using NetFwTypeLib;
using ProtocolTypes = MinimalFirewall.ProtocolTypes;

internal static class ConnectionEventChecks
{
    public static async Task RunAsync()
    {
        CheckTemporaryRuleOwnership();
        using var wildcardRules = new WildcardRuleService(
            Path.Combine(AppContext.BaseDirectory, "connection-event-fixture-wildcards.json"));
        List<AdvancedRuleViewModel> fixtureRules = [];
        var data = new FirewallDataService(wildcardRules, () => Task.FromResult(fixtureRules));

        var log = new List<string>();
        var notifications = new List<PendingConnectionViewModel>();
        var reports = new List<PendingConnectionViewModel>();
        var settings = new AppSettings();

        await CheckRuleIndexAsync(wildcardRules);
        await CheckBoundedPipelineAsync();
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
        string systemServiceHost = Path.Combine(Environment.SystemDirectory, "svchost.exe");
        await Check("Unidentified service host", true, app: systemServiceHost, protocol: "6", direction: "%%14593", destination: "2001:db8::2", pid: "0");
        await Check("Unidentified service host after Block", false, app: systemServiceHost, protocol: "6", direction: "%%14593",
            destination: "2001:db8::2", pid: "0", rule: ServiceRule("Unknown", "Block"));
        // That Allow rule opens nothing in Windows, so the popup must stay.
        await Check("Unidentified service host after Allow", true, app: systemServiceHost, protocol: "6", direction: "%%14593",
            destination: "2001:db8::2", pid: "0", rule: ServiceRule("Unknown", "Allow"));
        await Check("Unidentified service host with a rule for another service", true, app: systemServiceHost, protocol: "6", direction: "%%14593",
            destination: "2001:db8::2", pid: "0", rule: ServiceRule("Dnscache", "Block"));

        AdvancedRuleViewModel ServiceRule(string service, string status) => new()
        {
            Name = "MFW - " + service, IsEnabled = true, Status = status, Direction = Directions.Outgoing, Protocol = 6,
            ApplicationName = PathResolver.NormalizePath(systemServiceHost), ServiceName = service, LocalPorts = "*", RemotePorts = "*",
            LocalAddresses = "*", RemoteAddresses = "*", Profiles = "All", InterfaceTypes = "All", IcmpTypesAndCodes = "",
            Grouping = MFWConstants.MainRuleGroup
        };

        const string serviceHost = @"C:\Fixture\svchost.exe";
        const string filterOrigin = "{A549B7CF-0542-4B67-93F9-EEBCDD584377}";
        var bitsRule = new AdvancedRuleViewModel
        {
            ApplicationName = serviceHost,
            ServiceName = "BITS",
            IsEnabled = true,
            Direction = Directions.Outgoing,
            Protocol = 6,
            RemotePorts = "80,443",
            Profiles = "All",
            Status = "Allow"
        };
        await Check("BITS blocked despite an allow", shouldNotify: false, app: serviceHost, pid: "0",
            direction: "%%14593", service: "BITS", protocol: "6", destination: "192.0.2.1", destPort: "443",
            rule: bitsRule, filterOrigin: filterOrigin, interfaceIndex: "12", filterId: "234", shouldReport: true);
        Assert(!reports.Single().CanCreateServiceHostDestinationRule, "Don't offer an exception for an identified blocking rule.");
        await Check("Older BITS block audit without filter origin", shouldNotify: false, app: serviceHost, pid: "0",
            direction: "%%14593", service: "BITS", protocol: "6", destination: "192.0.2.1", destPort: "80",
            rule: bitsRule, filterId: "235", shouldReport: true);
        Assert(reports.Single().CanCreateServiceHostDestinationRule, "Older 5157 events should still offer the scoped editor.");
        await Check("BITS default outbound block stays actionable without a second Allow popup", shouldNotify: false,
            app: serviceHost, pid: "0", direction: "%%14593", service: "BITS", protocol: "6",
            destination: "192.0.2.1", destPort: "443", rule: bitsRule, filterOrigin: "Default Outbound", shouldReport: true);
        Assert(reports.Single().CanCreateServiceHostDestinationRule, "Default outbound blocks should offer the scoped editor.");
        await Check("BITS allow does not cover another service", shouldNotify: true, app: serviceHost, pid: "0",
            direction: "%%14593", service: "wuauserv", protocol: "6", destination: "192.0.2.1", destPort: "443",
            rule: bitsRule, filterOrigin: "Default Outbound");
        await Check("DoSvc block remains visible while another Service Host popup is pending", shouldNotify: true,
            app: serviceHost, pid: "0", direction: "%%14593", service: "wuauserv", protocol: "6",
            destination: "192.0.2.1", destPort: "443", filterOrigin: "Default Outbound", nextService: "DoSvc");
        Assert(reports.All(attempt => attempt.ServiceName == "DoSvc" && attempt.CanCreateServiceHostDestinationRule),
            "Don't drop or open more popups for a distinct service while the first popup is pending.");
        Assert(SystemDiscoveryService.ParseProcessId("0x000000ff") == 255, "Accept hexadecimal audit PIDs for service lookup.");
        bitsRule.LocalPorts = "RPC-EPMap";
        await Check("Port keyword cannot prove a match for port zero", shouldNotify: true, app: serviceHost, pid: "0",
            direction: "%%14593", service: "BITS", protocol: "6", destination: "192.0.2.1", destPort: "443", rule: bitsRule);
        bitsRule.LocalPorts = "*";
        bitsRule.Status = "Block";
        await Check("Intentional BITS block stays quiet", shouldNotify: false, app: serviceHost, pid: "0",
            direction: "%%14593", service: "BITS", protocol: "6", destination: "192.0.2.1", destPort: "443",
            rule: bitsRule, filterOrigin: filterOrigin);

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

        async Task CheckBoundedPipelineAsync()
        {
            const int eventCount = 1024;
            SetRules([]);
            using var listener = new FirewallEventListenerService(data, wildcardRules, () => true, _ => { }, settings, null!);
            var observed = new System.Collections.Concurrent.ConcurrentBag<PendingConnectionViewModel>();
            listener.PendingConnectionDetected += observed.Add;

            var session = new FirewallEventListenerService.ProcessingSession();
            int queued = 0;
            while (queued < eventCount && session.Events.Writer.TryWrite(MakeEvent(queued)))
            {
                queued++;
            }
            Assert(queued is > 0 and < eventCount, "A full blocked-event queue must apply backpressure.");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Task waitingForSpace = session.Events.Writer.WriteAsync(MakeEvent(queued), timeout.Token).AsTask();
            Assert(!waitingForSpace.IsCompleted, "A full queue must wait instead of dropping an event.");
            var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => listener.ProcessEventsAsync(session))).ToArray();
            await waitingForSpace;
            for (int i = queued + 1; i < eventCount; i++)
            {
                await session.Events.Writer.WriteAsync(MakeEvent(i), timeout.Token);
            }
            await session.Events.Writer.WriteAsync(MakeEvent(queued), timeout.Token); // Existing app and direction.
            session.Events.Writer.TryComplete();
            await Task.WhenAll(workers).WaitAsync(timeout.Token);

            Assert(observed.Count == eventCount && observed.Select(attempt => attempt.AppPath).Distinct().Count() == eventCount,
                "Every distinct app must alert once, including events waiting for space.");
            Assert(observed.All(attempt => attempt.Direction == "Outgoing" && attempt.RemoteAddress == "192.0.2.1" &&
                attempt.RemotePort == "443" && attempt.FilterId == "42"),
                "Preserve raw direction and legacy field fallbacks through the queue.");

            var stopping = new FirewallEventListenerService.ProcessingSession();
            var blockedEvent = MakeEvent(0);
            while (stopping.Events.Writer.TryWrite(blockedEvent)) { }
            Task blockedWriter = stopping.Events.Writer.WriteAsync(blockedEvent).AsTask();
            stopping.Stop();
            try
            {
                await blockedWriter.WaitAsync(TimeSpan.FromSeconds(10));
                throw new InvalidOperationException("Stopping the watcher must release a writer waiting for space.");
            }
            catch (System.Threading.Channels.ChannelClosedException) { }

            static FirewallEventListenerService.BlockedEvent MakeEvent(int index) =>
                FirewallEventListenerService.ParseBlockedEvent($"""
                    <Event><EventData>
                      <Data Name="Application">C:\Fixture\pipeline-{index}.exe</Data>
                      <Data Name="Direction" />
                      <Data Name="Protocol">6</Data>
                      <Data Name="RemoteAddress">192.0.2.1</Data>
                      <Data Name="RemotePort">443</Data>
                      <Data Name="FilterId">42</Data>
                    </EventData></Event>
                    """, rawDirectionCode: 0);
        }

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
                var rule = SystemIcmpv6Rule.Create(pending, decision);
                if (temporary)
                {
                    bool armed = false;
                    temporaryRules.Grant([rule], duration, (id, expiry, write) =>
                        {
                            Assert(new TemporaryRuleManager(expiryPath).GetActiveRules().TryGetValue(rule.Name, out var saved) &&
                                saved == expiry && expiry > DateTime.UtcNow,
                                "Temporary Allow must persist its expiry before arming the independent cleanup.");
                            armed = true;
                            write();
                            Assert(rule.Description == TemporaryFirewallRule.GetExpiryMarker(id),
                                "The task and the native rule must share the same cleanup marker.");
                        },
                        _ => Assert(armed, "The native allowance must be written only after cleanup is armed."),
                        _ => throw new InvalidOperationException("A successful decision must leave the new rule in place."));
                }
                Assert(rule.ApplicationName == "System" && rule.IsEnabled &&
                    rule.Direction == Directions.Incoming && rule.Protocol == 58 &&
                    rule.RemoteAddresses == peer && rule.LocalAddresses == local &&
                    rule.IcmpTypesAndCodes == "*" && rule.LocalPorts == "" && rule.RemotePorts == "" &&
                    rule.Status == (decision == "Block" ? "Block" : "Allow"),
                    $"{decision} must cover just the incoming ICMPv6 address pair.");
                var repeat = SystemIcmpv6Rule.Create(pending, decision);
                Assert((repeat.Name != rule.Name) == temporary, "Only temporary decisions should have unique rule names.");

                // Windows can return an individual IPv6 address as a single-address range.
                rule.RemoteAddresses = $"{peer}-{peer}";
                rule.LocalAddresses = $"{local}-{local}";
                SetRules([rule]);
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
            string direction = "%%14592", string service = "", AdvancedRuleViewModel? rule = null, string destPort = "0",
            string filterOrigin = "", string interfaceIndex = "", string filterId = "", bool shouldReport = false,
            string? nextService = null)
        {
            // Keep the rule lookup in memory so these checks never depend on host firewall rules.
            SetRules(rule == null ? [] : [rule]);
            log.Clear();
            notifications.Clear();
            // Replay with fresh pending and snooze state, without starting the Security watcher.
            using var listener = new FirewallEventListenerService(data, wildcardRules, () => true, log.Add, settings, null!);
            reports.Clear();
            listener.PendingConnectionDetected += notifications.Add;
            listener.BlockedConnectionReported += reports.Add;
            var session = new FirewallEventListenerService.ProcessingSession();
            await ReplayAsync(service, destination);
            if (nextService != null)
            {
                await ReplayAsync(nextService, "192.0.2.2");
                await ReplayAsync(nextService, "192.0.2.3");
            }

            if (notifications.Count != (shouldNotify ? 1 : 0) ||
                log.Any(message => message.StartsWith("[FATAL ERROR", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"{name}: expected {(shouldNotify ? "one notification" : "no notification")}. " +
                    string.Join(Environment.NewLine, log));
            }

            int expectedReports = nextService != null ? 2 : shouldReport ? 1 : 0;
            Assert(reports.Count == expectedReports, $"{name}: unexpected number of history-only reports.");
            foreach (var observation in reports.Concat(notifications))
            {
                Assert(observation.FilterOrigin == filterOrigin && observation.InterfaceIndex == interfaceIndex &&
                    observation.FilterId == filterId, $"{name}: keep the native WFP audit fields.");
            }

            Task ReplayAsync(string serviceName, string remote) => listener.ProcessFirewallBlockEventAsync(
                FirewallEventListenerService.ParseBlockedEvent($"""
                <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
                  <System><EventID>5157</EventID></System>
                  <EventData>
                    <Data Name="ProcessID">{pid}</Data>
                    <Data Name="Application">{app}</Data>
                    <Data Name="Direction">{direction}</Data>
                    <Data Name="SourceAddress">{source}</Data>
                    <Data Name="SourcePort">0</Data>
                    <Data Name="DestAddress">{remote}</Data>
                    <Data Name="DestPort">{destPort}</Data>
                    <Data Name="Protocol">{protocol}</Data>
                    <Data Name="ServiceName">{serviceName}</Data>
                    <Data Name="FilterRTID">{filterId}</Data>
                    <Data Name="FilterOrigin">{filterOrigin}</Data>
                    <Data Name="InterfaceIndex">{interfaceIndex}</Data>
                  </EventData>
                </Event>
                """), session);
        }

        void SetRules(List<AdvancedRuleViewModel> rules)
        {
            fixtureRules = rules;
            data.InvalidateRuleCache();
        }
    }

    private static async Task CheckRuleIndexAsync(WildcardRuleService wildcardRules)
    {
        const string executable = @"C:\Fixture\svchost.exe";
        List<AdvancedRuleViewModel> currentRules =
        [
            Rule(executable, "*", "Allow"),
            Rule("*", "BITS", "Block"),
            Rule(executable, "DoSvc", "Block"),
            Rule("*", "*", "Block")
        ];

        foreach (bool staleReadFails in new[] { false, true })
        {
            var staleRead = new TaskCompletionSource<List<AdvancedRuleViewModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var currentRead = new TaskCompletionSource<List<AdvancedRuleViewModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            var data = new FirewallDataService(wildcardRules, () => Interlocked.Increment(ref reads) switch
            {
                1 => staleRead.Task,
                2 => currentRead.Task,
                _ => throw new InvalidOperationException("Unexpected extra rule scan.")
            });

            var burst = Enumerable.Range(0, 16).Select(_ => Match(executable, "Other, bits")).ToArray();
            Assert(reads == 1 && burst.All(task => !task.IsCompleted), "A burst must wait on one rule scan.");
            data.InvalidateRuleCache();
            var afterInvalidation = Match(executable, "BITS");
            Assert(reads == 1 && !afterInvalidation.IsCompleted, "An invalidated scan must finish before its replacement starts.");

            currentRead.SetResult(currentRules);
            if (staleReadFails)
            {
                staleRead.SetException(new InvalidOperationException("Invalidated fixture read failed."));
            }
            else
            {
                staleRead.SetResult([Rule(executable, "*", "Allow")]);
            }
            var results = await Task.WhenAll(burst.Append(afterInvalidation)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert(reads == 2 && results.All(result => result == firewallRulestatus.MfwBlock),
                "All waiting connections must use the replacement snapshot, with a service-only block overriding an executable allow.");
            Assert(await Match("", "BITS") == firewallRulestatus.MfwBlock, "Service-only rules match without an executable.");
            Assert(await Match(executable.ToUpperInvariant(), "dOsVc") == firewallRulestatus.MfwBlock,
                "Combined targets match case-insensitively when both targets are present.");
            Assert(await Match(@"C:\Fixture\other.exe", "DoSvc") == firewallRulestatus.None,
                "Combined targets must not suppress alerts from a different executable; untargeted rules must not match.");
            Assert(await Match(executable, "Unknown Service") == firewallRulestatus.MfwAllow,
                "Unattributed events must still match executable-only rules.");
            Assert(reads == 2, "Indexed cache hits must not scan firewall rules again.");

            Task<firewallRulestatus> Match(string app, string service) => data.CheckfirewallRulestatusAsync(new()
            {
                AppPath = app,
                ServiceName = service,
                Direction = "Outgoing",
                Protocol = "6"
            });
        }

        static AdvancedRuleViewModel Rule(string app, string service, string status) => new()
        {
            ApplicationName = app,
            ServiceName = service,
            IsEnabled = true,
            Direction = Directions.Outgoing,
            Protocol = 6,
            Profiles = "All",
            Status = status
        };
    }

    private static void CheckTemporaryRuleOwnership()
    {
        var id = Guid.NewGuid();
        var app = new FirewallRuleService.FirewallRuleSnapshot
        {
            Name = $"{TemporaryFirewallRule.Prefix}All Outbound - Outgoing - {id}",
            ApplicationName = @"C:\Fixture\All Outbound.exe",
            Description = TemporaryFirewallRule.ApplicationDescription,
            Grouping = MFWConstants.MainRuleGroup,
            Action = NET_FW_ACTION_.NET_FW_ACTION_ALLOW,
            Direction = NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_OUT,
            Protocol = ProtocolTypes.Any.Value
        };
        var service = app with
        {
            Name = $"{TemporaryFirewallRule.Prefix}ExampleService - Out - {id} - TCP",
            Description = "",
            ServiceName = "ExampleService",
            Protocol = ProtocolTypes.TCP.Value
        };
        var icmp = app with
        {
            Name = $"{TemporaryFirewallRule.SystemIcmpv6Prefix}{id}",
            ApplicationName = "System",
            Description = "",
            Direction = NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_IN,
            Protocol = ProtocolTypes.ICMPv6.Value
        };
        var allowAll = app with
        {
            Name = $"{TemporaryFirewallRule.AllowAllPrefix}{id:N}",
            ApplicationName = "",
            Description = TemporaryFirewallRule.AllowAllDescription
        };
        Assert(new[] { app, service, icmp, allowAll }.All(TemporaryFirewallRule.IsOwned),
            "All previously generated temporary rule types must remain eligible for cleanup.");
        Assert(TemporaryFirewallRule.IsAllowAllName(allowAll.Name) && !TemporaryFirewallRule.IsAllowAllName(app.Name),
            "An application named All Outbound must keep its normal expiry.");
        Assert(!TemporaryFirewallRule.IsOwned(app with { Grouping = "Other application" }) &&
            !TemporaryFirewallRule.IsOwned(app with { Action = NET_FW_ACTION_.NET_FW_ACTION_BLOCK }) &&
            !TemporaryFirewallRule.IsOwned(app with { Description = "" }) &&
            !TemporaryFirewallRule.IsOwned(app with { Name = "Permanent rule" }) &&
            !TemporaryFirewallRule.IsOwned(service with { ServiceName = "OtherService" }) &&
            !TemporaryFirewallRule.IsOwned(service with { Protocol = ProtocolTypes.UDP.Value }) &&
            !TemporaryFirewallRule.IsOwned(icmp with { ApplicationName = @"C:\Fixture\System.exe" }) &&
            !TemporaryFirewallRule.IsOwned(allowAll with { ApplicationName = app.ApplicationName }),
            "The display name alone must never authorize deletion of an unrelated rule.");
        string marker = TemporaryFirewallRule.GetExpiryMarker(Guid.NewGuid());
        Assert(new[] { app, service, icmp, allowAll }.All(rule =>
                TemporaryFirewallRule.IsOwned(rule with { Description = marker })),
            "Every scheduled grant must remain eligible for in-app rollback and expiry.");
    }

    private static void CheckTemporaryFailures(PendingConnectionViewModel pending, string expiryPath)
    {
        var duration = TimeSpan.FromMinutes(2);
        var unwritableStore = new TemporaryRuleManager(Path.Combine(expiryPath, "expiry.json"));
        var rule = SystemIcmpv6Rule.Create(pending, "TemporaryAllow");
        ExpectFailure<IOException>(() => unwritableStore.Grant([rule], duration,
            (_, _, _) => throw new InvalidOperationException("A failed expiry write must prevent task registration."),
            _ => throw new InvalidOperationException("A failed expiry write must prevent firewall rule creation."),
            _ => throw new InvalidOperationException("No firewall rule was written.")));
        Assert(unwritableStore.GetActiveRules().Count == 0, "A failed expiry write must leave no in-memory registration.");

        var temporaryRules = new TemporaryRuleManager(expiryPath);
        var schedulerFailure = new IOException("Injected scheduler failure.");
        var error = ExpectFailure<IOException>(() => temporaryRules.Grant([rule], duration,
            (_, _, _) => throw schedulerFailure,
            _ => throw new InvalidOperationException("A failed task registration must prevent a native grant."),
            _ => throw new InvalidOperationException("No firewall rule was written.")));
        Assert(ReferenceEquals(error, schedulerFailure) &&
            temporaryRules.GetActiveRules().Count == 0 && new TemporaryRuleManager(expiryPath).GetActiveRules().Count == 0,
            "Task registration failure must report the original error and remove the unused expiry.");

        var anotherRule = SystemIcmpv6Rule.Create(pending, "TemporaryAllow");
        var firewallRules = new HashSet<string> { "Existing System rule" };
        var writeFailure = new IOException("Injected partial native write.");
        error = ExpectFailure<IOException>(() => temporaryRules.Grant([rule, anotherRule], duration,
            (_, _, write) =>
            {
                Assert(new TemporaryRuleManager(expiryPath).GetActiveRules().Count == 2,
                    "The whole batch must be persisted before the first write.");
                write();
            },
            item =>
            {
                firewallRules.Add(item.Name);
                if (item == anotherRule)
                    throw writeFailure;
            },
            names => firewallRules.ExceptWith(names)));
        Assert(ReferenceEquals(error, writeFailure) && firewallRules.SetEquals(["Existing System rule"]) &&
            new TemporaryRuleManager(expiryPath).GetActiveRules().Count == 0,
            "A partial write must roll back the whole batch, including the rule whose write reported failure.");

        var rollbackFailure = new UnauthorizedAccessException("Injected rollback failure.");
        var combined = ExpectFailure<AggregateException>(() => temporaryRules.Grant([rule], duration,
            (_, _, write) => write(), _ => throw writeFailure, _ => throw rollbackFailure));
        Assert(combined.InnerExceptions.SequenceEqual([writeFailure, rollbackFailure]) &&
            new TemporaryRuleManager(expiryPath).GetActiveRules().ContainsKey(rule.Name),
            "When rollback fails, report both errors and keep the saved expiry.");

        File.WriteAllText(expiryPath, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, DateTime>
        {
            [rule.Name] = DateTime.UtcNow.AddMinutes(-1),
            [anotherRule.Name] = DateTime.UtcNow.AddMinutes(-1)
        }));
        temporaryRules = new TemporaryRuleManager(expiryPath);
        var failed = new List<string>();
        var removed = new List<string>();
        temporaryRules.CleanupExpired(name =>
        {
            if (name == rule.Name)
                throw rollbackFailure;
            removed.Add(name);
        }, (name, _) => failed.Add(name));
        new TemporaryRuleManager(expiryPath).CleanupExpired(removed.Add, (_, ex) => throw ex);
        Assert(failed.SequenceEqual([rule.Name]) && removed.SequenceEqual([anotherRule.Name, rule.Name]),
            "A failed expiry must survive a restart for retry without blocking other grants.");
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
