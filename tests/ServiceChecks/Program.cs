using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using MinimalFirewall;
using MinimalFirewall.TypedObjects;

internal static class Program
{
    private const string FirstSid = "S-1-5-21-111-222-333-1001";
    private const string SecondSid = "S-1-5-21-111-222-333-1002";

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--audit-probe")) { AuditChecks.Run(); return; }
        if (args.Contains("--portable-audit-probe")) { AuditChecks.Run(portable: true); return; }
        if (args.Contains("--service-ping"))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            ServiceClient.SendDirectAsync(new() { Operation = ServiceOperation.Ping }, timeout.Token).GetAwaiter().GetResult();
            Console.WriteLine("Installed service authenticated and answered Ping.");
            return;
        }
        if (args.Contains("--hold")) { Thread.Sleep(TimeSpan.FromSeconds(30)); return; }
        if (args.Contains("--live-wildcard-probe")) { LiveChecks.Run(); return; }
        CheckWriterGuards();
        CheckAuthorization();
        CheckSettings();
        CheckWireAsync().GetAwaiter().GetResult();
        CheckTasksAsync().GetAwaiter().GetResult();
        CheckPipeAsync().GetAwaiter().GetResult();
        CheckNotifications();
        InstallationChecks.Run();
        CheckHeadlessWildcards();
        CheckServiceRestart();
        CheckSessionMutex();
        UiChecks.Run();
        Console.WriteLine("Service checks passed: framing, identity, tasks, notifications, settings, and writer guards.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void CheckHeadlessWildcards()
    {
        var rule = new WildcardRule { FolderPath = @"C:\Synthetic", ExeName = "*.exe", Action = "Allow (Outgoing)" };
        var applied = new List<string>();
        var failures = new List<Exception>();
        using var monitor = new ServiceWildcardMonitor(_ => rule, (_, match) => applied.Add(match.Action), failures.Add);
        monitor.ApplyPath(@"C:\Synthetic\tool.exe");
        monitor.ApplyPath(@"c:\synthetic\TOOL.exe");
        Assert(applied.SequenceEqual(new[] { "Allow (Outgoing)", "Allow (Outgoing)" }),
            "Each process start must check native wildcard rules again after a native rule is removed.");
        rule.Action = "Block (Outgoing)";
        monitor.Refresh();
        monitor.ApplyPath(@"C:\Synthetic\tool.exe");
        Assert(applied.Last() == "Block (Outgoing)" && applied.Count == 3, "Changing a definition must apply Block without an open UI.");
        Assert(failures.Count == 0, "Synthetic wildcard application must succeed.");
        // Runs for every process start on the machine: a path buffer per call grew the idle service to 490 MiB.
        using var starts = new ServiceWildcardMonitor(_ => null, (_, _) => { }, failures.Add);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) starts.ApplyProcess(Environment.ProcessId);
        allocated = (GC.GetAllocatedBytesForCurrentThread() - allocated) / 100;
        Assert(allocated < 4096, $"A process start must not allocate a path buffer ({allocated} bytes).");
        Assert(FirewallEventListenerService.IsUnsafeSourceProfile(@"C:\Tools\app.exe", ""), "Unknown process identities must never be auto-authorized.");
        Assert(FirewallEventListenerService.IsUnsafeSourceProfile(@"C:\Tools\app.exe", FirstSid), "Unknown user profiles must fail closed.");
    }

    private static void CheckServiceRestart()
    {
        using var client = new ServiceClient();
        var previous = new ServiceState { InstanceId = Guid.NewGuid(), Revision = 100 };
        var restarted = new ServiceState { InstanceId = Guid.NewGuid(), Revision = 1 };
        var received = new List<ServiceState>();
        client.StateChanged += received.Add;
        client.NotifySubscriptionState(previous);
        client.NotifySubscriptionState(restarted);
        client.NotifyState(previous);
        Assert(received.SequenceEqual(new[] { previous, restarted }) && !client.IsCurrentInstance(previous),
            "Reconnect must accept the new service and discard stale command responses.");
    }

    private static void CheckSessionMutex()
    {
        var bootstrap = typeof(FirewallRuntime).Assembly.GetType("MinimalFirewall.Program")!;
        var create = bootstrap.GetMethod("CreateMutex", BindingFlags.Static | BindingFlags.NonPublic)!;
        string name = @"Local\MinimalFirewall.Check." + Guid.NewGuid().ToString("N");
        using var first = (Mutex)create.Invoke(null, new object[] { name, true })!;
        using var second = (Mutex)create.Invoke(null, new object[] { name, true })!;
        Assert(first.WaitOne(0), "The first session UI must acquire its mutex.");
        try
        {
            bool duplicateAcquired = Task.Run(() =>
            {
                bool acquired = second.WaitOne(0);
                if (acquired) second.ReleaseMutex();
                return acquired;
            }).GetAwaiter().GetResult();
            Assert(!duplicateAcquired, "A second UI must open the existing mutex without acquiring it.");
        }
        finally { first.ReleaseMutex(); }
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static byte[] Frame(int length, byte[]? payload = null)
    {
        byte[] frame = new byte[sizeof(int) + (payload?.Length ?? 0)];
        BinaryPrimitives.WriteInt32LittleEndian(frame, length);
        payload?.CopyTo(frame, sizeof(int));
        return frame;
    }

    private static void CheckAuthorization()
    {
        var standard = new PipePeer(101, 11, FirstSid, false, false);
        var administrator = standard with { IsAdministratorAccount = true };
        var elevated = administrator with { IsElevatedAdministrator = true };
        var reads = new HashSet<ServiceOperation>
        {
            ServiceOperation.Ping, ServiceOperation.Subscribe,
            ServiceOperation.GetState, ServiceOperation.GetForeignRules
        };
        foreach (var operation in Enum.GetValues<ServiceOperation>())
        {
            var request = new ServiceRequest { Operation = operation };
            request.ValidateFor(elevated);
            if (reads.Contains(operation))
            {
                request.ValidateFor(standard);
                request.ValidateFor(administrator);
            }
            else
            {
                Reject<UnauthorizedAccessException>(() => request.ValidateFor(standard));
                Reject<UnauthorizedAccessException>(() => request.ValidateFor(administrator));
            }
        }
        Reject<InvalidDataException>(() => new ServiceRequest { Version = 2, Operation = ServiceOperation.Task }.ValidateFor(standard));
        Reject<InvalidDataException>(() => new ServiceRequest { Operation = (ServiceOperation)999 }.ValidateFor(elevated));
    }

    private static async Task CheckWireAsync()
    {
        foreach (int length in new[] { 0, -1, ServiceWire.MaxMessageBytes + 1 })
            await RejectAsync<InvalidDataException>(() => ServiceWire.ReadAsync<JsonElement>(new MemoryStream(Frame(length)), CancellationToken.None));
        await RejectAsync<EndOfStreamException>(() => ServiceWire.ReadAsync<JsonElement>(new MemoryStream([1, 2]), CancellationToken.None));
        await RejectAsync<EndOfStreamException>(() => ServiceWire.ReadAsync<JsonElement>(new MemoryStream(Frame(3, [1, 2])), CancellationToken.None));
        await RejectAsync<InvalidDataException>(() => ServiceWire.ReadAsync<ServiceResponse>(
            new MemoryStream(Frame(4, Encoding.UTF8.GetBytes("null"))), CancellationToken.None));

        byte[] deep = Encoding.UTF8.GetBytes(new string('[', 40) + "0" + new string(']', 40));
        await RejectAsync<JsonException>(() => ServiceWire.ReadAsync<JsonElement>(new MemoryStream(Frame(deep.Length, deep)), CancellationToken.None));
        using (var stream = new MemoryStream())
        {
            await RejectAsync<InvalidDataException>(() => ServiceWire.WriteAsync(stream, new string('x', ServiceWire.MaxMessageBytes), CancellationToken.None));
            Assert(stream.Length == 0, "An oversized message must not write a partial frame.");
            using var document = JsonDocument.Parse(deep);
            await RejectAsync<JsonException>(() => ServiceWire.WriteAsync(stream, document.RootElement, CancellationToken.None));
            Assert(stream.Length == 0, "A depth failure must not write a partial frame.");
        }

        using var roundtrip = new MemoryStream();
        await ServiceWire.WriteAsync(roundtrip, new ServiceRequest { Operation = ServiceOperation.GetState }, CancellationToken.None);
        roundtrip.Position = 0;
        var request = await ServiceWire.ReadAsync<ServiceRequest>(roundtrip, CancellationToken.None);
        Assert(request.Operation == ServiceOperation.GetState && request.Version == 1, "A request without a payload must roundtrip.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await RejectAsync<OperationCanceledException>(() => ServiceWire.ReadAsync<ServiceRequest>(roundtrip, cancelled.Token));
    }

    private static async Task CheckTasksAsync()
    {
        var rule = new AdvancedRuleViewModel
        {
            Name = "Synthetic service check", ApplicationName = @"C:\Synthetic\app.exe",
            Status = "Block", IsEnabled = true, Direction = Directions.Outgoing,
            Protocol = 6, RemotePorts = "443", RemoteAddresses = "192.0.2.1", Profiles = "All"
        };
        var wildcard = new WildcardRule { FolderPath = @"C:\Synthetic", ExeName = "*.exe", Action = "Allow (Outgoing)", Protocol = 6 };
        var change = new FirewallRuleChange { Rule = rule, Type = ChangeType.Modified, Publisher = "Synthetic publisher" };
        var pending = Pending(11, FirstSid);
        var limited = new WildcardRule { FolderPath = wildcard.FolderPath, ExeName = "*.exe", Action = wildcard.Action, Protocol = 6, RemotePorts = "443", RemoteAddresses = "192.0.2.1" };
        var decision = JsonSerializer.SerializeToElement(new WildcardDecision(pending.ServiceEventId, limited)).Deserialize<WildcardDecision>()!.ToTask(pending);
        Assert(decision is { TaskType: FirewallTaskType.ApplyWildcardMatch, Payload: ApplyWildcardMatchPayload
            { Rule: { Protocol: 6, RemotePorts: "443", RemoteAddresses: "192.0.2.1" } } applied } && applied.AppPath == pending.AppPath,
            "A wildcard decision must keep its port and address limits.");
        var payloads = new Dictionary<FirewallTaskType, object>
        {
            [FirewallTaskType.ApplyApplicationRule] = new ApplyApplicationRulePayload { AppPaths = [rule.ApplicationName], Action = "Block (Outgoing)", AutoAllowedPublisher = "Synthetic publisher" },
            [FirewallTaskType.ReplaceApplicationRules] = new ReplaceApplicationRulesPayload { AppPath = rule.ApplicationName, Directions = Directions.Outgoing, Action = "Allow" },
            [FirewallTaskType.ApplyServiceRule] = new ApplyServiceRulePayload { ServiceName = "SyntheticService", Action = "Block (All)", AppPath = rule.ApplicationName },
            [FirewallTaskType.ApplyUwpRule] = new ApplyUwpRulePayload { UwpApps = [new UwpApp { Name = "Synthetic", PackageFamilyName = "Synthetic_family" }], Action = "Block (All)" },
            [FirewallTaskType.DeleteSelectedRule] = new DeleteSelectedRulePayload { Rule = rule },
            [FirewallTaskType.DeleteApplicationRules] = new DeleteApplicationRulesPayload { AppPaths = [rule.ApplicationName] },
            [FirewallTaskType.DeleteUwpRules] = new DeleteUwpRulesPayload { PackageFamilyNames = ["Synthetic_family"] },
            [FirewallTaskType.DeleteAdvancedRules] = new DeleteRuleNamesPayload { RuleNames = [rule.Name] },
            [FirewallTaskType.DeleteGroup] = "Synthetic group",
            [FirewallTaskType.DeleteWildcardRules] = new DeleteWildcardRulePayload { Wildcard = wildcard },
            [FirewallTaskType.ProcessPendingConnection] = new ProcessPendingConnectionPayload { PendingConnection = pending, Decision = "TemporaryAllow", Duration = TimeSpan.FromMinutes(5), TrustPublisher = true },
            [FirewallTaskType.AcceptForeignRule] = new ForeignRuleChangePayload { Change = change, Acknowledge = false },
            [FirewallTaskType.EnableForeignRule] = new ForeignRuleChangePayload { Change = change },
            [FirewallTaskType.DeleteForeignRule] = new ForeignRuleChangePayload { Change = change },
            [FirewallTaskType.DisableForeignRule] = new ForeignRuleChangePayload { Change = change },
            [FirewallTaskType.AcceptAllForeignRules] = new AllForeignRuleChangesPayload { Changes = [change] },
            [FirewallTaskType.CreateAdvancedRule] = new CreateAdvancedRulePayload { ViewModel = rule, InterfaceTypes = "All", IcmpTypesAndCodes = "*", ServiceEventId = pending.ServiceEventId },
            [FirewallTaskType.EditAdvancedRule] = new EditAdvancedRulePayload { OriginalRule = rule, UpdatedRule = rule },
            [FirewallTaskType.AddWildcardRule] = wildcard,
            [FirewallTaskType.SetGroupEnabledState] = new SetGroupEnabledStatePayload { GroupName = "Synthetic group", IsEnabled = true },
            [FirewallTaskType.UpdateWildcardRule] = new UpdateWildcardRulePayload { OldRule = wildcard, NewRule = wildcard },
            [FirewallTaskType.RemoveWildcardRule] = new DeleteWildcardRulePayload { Wildcard = wildcard },
            [FirewallTaskType.RemoveWildcardDefinitionOnly] = new DeleteWildcardRulePayload { Wildcard = wildcard },
            [FirewallTaskType.DeleteallFirewallRules] = new object(),
            [FirewallTaskType.ImportRules] = new ImportRulesPayload { JsonContent = "{\"AdvancedRules\":[]}", Replace = true }
        };
        // The service queues wildcard matches itself; clients must not be able to send them.
        Assert(payloads.Count == 25 && Enum.GetValues<FirewallTaskType>().Where(t => t != FirewallTaskType.ApplyWildcardMatch).All(payloads.ContainsKey), "Every whitelisted task must have a roundtrip check.");
        await RejectAsync<InvalidDataException>(() => Task.FromResult(ServiceRequest.FromTask(new FirewallTask(FirewallTaskType.ApplyWildcardMatch,
            new ApplyWildcardMatchPayload { AppPath = rule.ApplicationName, ServiceName = "", Rule = wildcard })).DecodeTask()));
        foreach (var (kind, payload) in payloads)
        {
            using var wire = new MemoryStream();
            await ServiceWire.WriteAsync(wire, ServiceRequest.FromTask(new FirewallTask(kind, payload)), CancellationToken.None);
            wire.Position = 0;
            var task = (await ServiceWire.ReadAsync<ServiceRequest>(wire, CancellationToken.None)).DecodeTask();
            Type expected = payload.GetType() == typeof(object) ? typeof(JsonElement) : payload.GetType();
            Assert(task.TaskType == kind && task.Payload.GetType() == expected, $"Wrong payload type for {kind}.");
            Assert(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(payload, payload.GetType()),
                JsonSerializer.SerializeToElement(task.Payload, task.Payload.GetType())), $"Payload values changed for {kind}.");
        }
        Reject<InvalidDataException>(() => new ServiceRequest { TaskType = (FirewallTaskType)999, Payload = JsonSerializer.SerializeToElement(new { }) }.DecodeTask());
        Reject<InvalidDataException>(() => new ServiceRequest { TaskType = FirewallTaskType.ApplyApplicationRule, Payload = JsonSerializer.SerializeToElement<object?>(null) }.DecodeTask());
    }

    private static async Task CheckPipeAsync()
    {
        string name = "MinimalFirewall-ServiceChecks-" + Guid.NewGuid().ToString("N");
        using var server = ServicePipeSecurity.CreateServer(name, firstInstance: true);
        using var client = ServicePipeSecurity.CreateClient(name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task accept = server.WaitForConnectionAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token);
        await accept;
        Task<string> read = ServiceWire.ReadAsync<string>(server, timeout.Token);
        await ServiceWire.WriteAsync(client, "identity handshake", timeout.Token);
        Assert(await read == "identity handshake", "Pipe framing failed.");
        using var current = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        if (current.SessionId == 0)
        {
            Reject<UnauthorizedAccessException>(() => ServicePipeSecurity.GetClient(server));
            Console.WriteLine("Session-zero host: verified rejection of noninteractive pipe clients.");
            return;
        }
        var peer = ServicePipeSecurity.GetClient(server);
        Assert(peer.ProcessId == Environment.ProcessId && peer.SessionId == current.SessionId && peer.UserSid == identity.User?.Value,
            "Pipe identity must come from the OS client token.");
        Assert(peer.IsElevatedAdministrator == FirewallRuntime.IsElevated, "Pipe elevation must match the client token.");
        ServicePipeSecurity.VerifyServer(client, Environment.ProcessId, requireSystem: false);
        Reject<UnauthorizedAccessException>(() => ServicePipeSecurity.VerifyServer(client, 0, requireSystem: false));
        Reject<UnauthorizedAccessException>(() => ServicePipeSecurity.VerifyServer(client, Environment.ProcessId + 1, requireSystem: false));
        Reject<UnauthorizedAccessException>(() => ServicePipeSecurity.VerifyServer(client, Environment.ProcessId, requireSystem: true));
        Reject<UnauthorizedAccessException>(() => ServicePipeSecurity.VerifyElevatedClient(server, Environment.ProcessId + 1));
        if (!FirewallRuntime.IsElevated)
            Reject<UnauthorizedAccessException>(() => ServicePipeSecurity.VerifyElevatedClient(server, Environment.ProcessId));
    }

    private static PendingConnectionViewModel Pending(int session, string sid, string app = @"C:\Synthetic\app.exe") => new()
    {
        ServiceEventId = Guid.NewGuid(), TargetSessionId = session, SourceSessionId = session,
        TargetUserSid = sid, AppPath = app, Direction = "Outgoing", Protocol = "6",
        RemoteAddress = "192.0.2.1", RemotePort = "443", ObservedAt = DateTime.UtcNow
    };

    private static void CheckNotifications()
    {
        var first = new PipePeer(101, 11, FirstSid, false, false);
        var second = new PipePeer(102, 12, SecondSid, false, false);
        var otherUser = new PipePeer(103, 11, SecondSid, false, false);
        var hub = new ServiceNotifications();
        var firstUpdates = hub.Subscribe(first);
        hub.Subscribe(second);
        Reject<InvalidOperationException>(() => hub.Subscribe(first));
        Assert(firstUpdates.TryRead(out _), "Subscription must start with a snapshot signal.");
        var one = Pending(first.SessionId, first.UserSid);
        var two = Pending(second.SessionId, second.UserSid);
        hub.Add(one);
        hub.Add(two);
        Assert(hub.Snapshot(first).Pending.Single().ServiceEventId == one.ServiceEventId, "First session received another session's event.");
        Assert(hub.Snapshot(second).Pending.Single().ServiceEventId == two.ServiceEventId, "Second session received another session's event.");
        Assert(hub.Snapshot(otherUser).Pending.Count == 0, "Session ID alone must not expose another user's event.");
        Reject<UnauthorizedAccessException>(() => hub.Get(two.ServiceEventId, first));
        Reject<UnauthorizedAccessException>(() => hub.Get(one.ServiceEventId, otherUser));
        long revision = hub.Snapshot(first).Revision;
        hub.Add(one);
        Assert(hub.Snapshot(first).Pending.Count == 1 && hub.Snapshot(first).Revision == revision, "Duplicate event IDs must be ignored.");
        hub.Publish();
        Assert(hub.Snapshot(first).Revision > revision, "Published state needs a new revision.");
        hub.Resolve(one, allMatching: false);
        Assert(hub.Snapshot(first).Pending.Count == 0 && hub.Snapshot(second).Pending.Count == 1, "An exact resolution must preserve other sessions.");
        hub.Add(one);
        hub.Resolve(one, allMatching: true);
        Assert(hub.Snapshot(first).Pending.Count == 0 && hub.Snapshot(second).Pending.Count == 0, "A global rule must resolve matching events across sessions.");
        hub.Unsubscribe(first);
        hub.Subscribe(first);

        var systemHub = new ServiceNotifications();
        var adminOne = first with { IsAdministratorAccount = true };
        var adminTwo = second with { IsAdministratorAccount = true };
        systemHub.Subscribe(adminOne);
        systemHub.Subscribe(adminTwo);
        var systemEvent = Pending(0, "");
        systemHub.Add(systemEvent);
        Assert(systemHub.Snapshot(adminOne).Pending.Count + systemHub.Snapshot(adminTwo).Pending.Count == 1,
            "A SYSTEM event must belong to exactly one administrator UI.");
        Assert(systemEvent.SourceSessionId == 0, "Routing must preserve the originating SYSTEM session.");

        var bounded = new ServiceNotifications();
        int evicted = 0;
        bounded.Evicted += _ => evicted++;
        for (int i = 0; i <= ServiceNotifications.Capacity; i++) bounded.Add(Pending(first.SessionId, first.UserSid, $@"C:\Synthetic\{i}.exe"));
        Assert(bounded.Snapshot(first).Pending.Count == ServiceNotifications.Capacity && evicted == 1, "Pending capacity must evict the oldest event.");
        Assert(bounded.Snapshot(first).Dropped == 1 && bounded.Snapshot(second).Dropped == 0, "Drop counters must not disclose other sessions' activity.");
        var byteBounded = new ServiceNotifications();
        for (int i = 0; i < 50; i++) byteBounded.Add(Pending(first.SessionId, first.UserSid, @"C:\Synthetic\" + new string('x', 16000) + i));
        var snapshot = byteBounded.Snapshot(first);
        Assert(snapshot.Pending.Count < 50 && snapshot.Dropped > 0, "The snapshot byte budget must evict oversized accumulated state.");
        Assert(JsonSerializer.SerializeToUtf8Bytes(snapshot.Pending).Length <= ServiceNotifications.PendingByteBudget,
            "A notification snapshot exceeded its byte budget.");
        Assert(byteBounded.Snapshot(second).Dropped == 0, "Byte-budget drops must stay scoped to the affected user.");
        hub.Clear();
        Assert(hub.Snapshot(first).Pending.Count == 0, "Clear must remove pending state.");
    }

    private static void CheckWriterGuards()
    {
        Assert(!FirewallRuntime.IsInitialized && !FirewallRuntime.IsPolicyOwner && !FirewallRuntime.UsesService, "Checks must start without an active runtime or service client.");
        Reject<UnauthorizedAccessException>(FirewallRuntime.EnsurePolicyWriter);
        using (var queue = new BackgroundFirewallTaskService(null!, new UserActivityLogger(), null!, null!))
        {
            var task = new FirewallTask(FirewallTaskType.ApplyApplicationRule, new ApplyApplicationRulePayload { AppPaths = [], Action = "" });
            Assert(!queue.EnqueueTask(task) && queue.TakeLastOperationFailure() is UnauthorizedAccessException, "A refused operation must be reported.");
            FirewallRuntime.UnlockRequested = () => true;
            Assert(!queue.EnqueueTask(task) && queue.TakeLastOperationFailure() == null, "Accepting Unlock must not end in an error.");
            FirewallRuntime.UnlockRequested = null;
        }
        Reject<UnauthorizedAccessException>(AdminTaskService.ResetFirewall);
        Reject<UnauthorizedAccessException>(() => AdminTaskService.SetAuditPolicy(true));
        Reject<UnauthorizedAccessException>(FirewallRuleService.DeleteallFirewallRules);
        // Reflection avoids a reference to the embedded firewall interop types.
        foreach (string method in new[] { nameof(FirewallRuleService.CreateRule), nameof(FirewallRuleService.ApplyFirewallProfiles), nameof(FirewallRuleService.AddRuleBatch) })
        {
            var target = typeof(FirewallRuleService).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Single(m => m.Name == method && m.GetParameters().Skip(1).All(p => p.HasDefaultValue));
            try { target.Invoke(null, [null, .. target.GetParameters().Skip(1).Select(p => p.DefaultValue)]); }
            catch (TargetInvocationException ex) when (ex.InnerException is UnauthorizedAccessException) { continue; }
            throw new InvalidOperationException($"{method} reached COM without a policy owner.");
        }
        Reject<UnauthorizedAccessException>(() => FirewallRuleService.DeleteTemporaryRules([], includeLegacy: true));

        // Simulate initialized read-only mode without querying SCM or connecting to a real service.
        typeof(FirewallRuntime).GetProperty(nameof(FirewallRuntime.IsInitialized), BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, true);
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "synthetic snapshot sentinel");
            var snapshot = new FirewallSnapshotService();
            // Direct the instance to a disposable file even if a guard regresses.
            typeof(FirewallSnapshotService).GetField("_snapshotPath", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(snapshot, path);
            snapshot.SaveSnapshot(["Synthetic rule"]);
            snapshot.DeleteSnapshot();
            Assert(File.ReadAllText(path) == "synthetic snapshot sentinel", "A read-only UI must not write or delete shared snapshots.");
        }
        finally { File.Delete(path); }
    }

    private static void CheckSettings()
    {
        var settings = new AppSettings { Theme = "Light", IsPopupsEnabled = false };
        int requested = 0;
        settings.PolicyChangeRequested = (_, _) => { requested++; return false; };
        settings.AutoAllowWhitelistedPublishers = true;
        settings.DnsRefreshIntervalMinutes = 9;
        Assert(!settings.AutoAllowWhitelistedPublishers && settings.DnsRefreshIntervalMinutes == 4 && requested == 2,
            "A refused policy change must leave fields unchanged, including DNS settings.");
        var changed = new HashSet<string>();
        settings.PropertyChanged += (_, args) => changed.Add(args.PropertyName!);
        var policy = new MachinePolicy
        {
            AutoAllowWhitelistedPublishers = true, AutoAllowSystemSignedApps = true,
            AlertOnForeignRules = false, IsLoggingEnabled = true,
            DnsRefreshIntervalMinutes = 9, AutoAllowExclusions = [@"C:\Synthetic\Excluded"]
        };
        settings.ApplyMachinePolicy(policy);
        Assert(requested == 2 && settings.AutoAllowWhitelistedPublishers && settings.AutoAllowSystemSignedApps && settings.DnsRefreshIntervalMinutes == 9,
            "Applying authoritative policy must bypass the outbound mutation hook.");
        Assert(settings.Theme == "Light" && !settings.IsPopupsEnabled, "Machine policy must preserve user preferences.");
        foreach (string name in new[] { nameof(AppSettings.AutoAllowWhitelistedPublishers), nameof(AppSettings.AutoAllowSystemSignedApps),
            nameof(AppSettings.AlertOnForeignRules), nameof(AppSettings.IsLoggingEnabled), nameof(AppSettings.DnsRefreshIntervalMinutes), nameof(AppSettings.AutoAllowExclusions) })
            Assert(changed.Contains(name) && MachinePolicy.Contains(name), $"Missing policy notification for {name}.");
        Assert(!MachinePolicy.Contains(nameof(AppSettings.Theme)), "A UI preference must not become machine policy.");
        policy.AutoAllowExclusions.Add(@"C:\Synthetic\External mutation");
        Assert(settings.AutoAllowExclusions.Count == 1, "Applied exclusions must be cloned.");
        MachinePolicy.Read(settings).AutoAllowExclusions.Clear();
        Assert(settings.AutoAllowExclusions.Count == 1, "Policy snapshots must not expose a mutable settings list.");
        Assert(!JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings).Contains(nameof(AppSettings.PolicyChangeRequested)),
            "The policy callback must not be serialized.");
    }
}
