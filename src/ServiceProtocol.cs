using System.Text.Json;
using System.Text.Json.Serialization;

namespace MinimalFirewall;

internal enum ServiceOperation
{
    Ping, Subscribe, GetState, Task, ToggleLockdown, TemporaryAllowAll, CleanupRules,
    SetPolicy, AddPublisher, RemovePublisher, RebuildBaseline, SetStartup,
    Install, Uninstall, GetForeignRules, ResetFirewall, CreateWildcardAndResolve, SetBlockAllTraffic
}

internal sealed record ServiceRequest
{
    public int Version { get; init; } = 1;
    public ServiceOperation Operation { get; init; }
    public FirewallTaskType TaskType { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Payload { get; init; }
    public string Text { get; init; } = "";
    public bool Flag { get; init; }
    public int Number { get; init; }

    internal void ValidateFor(PipePeer peer)
    {
        if (Version != 1) throw new InvalidDataException("Unsupported service protocol version.");
        if (!Enum.IsDefined(Operation)) throw new InvalidDataException("Unknown service operation.");
        if (ServiceClient.IsMutation(Operation) && !peer.IsElevatedAdministrator)
            throw new UnauthorizedAccessException("An elevated administrator token is required for every mutation.");
    }

    internal static ServiceRequest FromTask(FirewallTask task) => new()
    {
        Operation = ServiceOperation.Task,
        TaskType = task.TaskType,
        Payload = JsonSerializer.SerializeToElement(task.Payload, task.Payload.GetType())
    };

    internal FirewallTask DecodeTask()
    {
        Type type = TaskType switch
        {
            FirewallTaskType.ApplyApplicationRule => typeof(ApplyApplicationRulePayload),
            FirewallTaskType.ReplaceApplicationRules => typeof(ReplaceApplicationRulesPayload),
            FirewallTaskType.ApplyServiceRule => typeof(ApplyServiceRulePayload),
            FirewallTaskType.ApplyUwpRule => typeof(ApplyUwpRulePayload),
            FirewallTaskType.DeleteSelectedRule => typeof(DeleteSelectedRulePayload),
            FirewallTaskType.DeleteApplicationRules => typeof(DeleteApplicationRulesPayload),
            FirewallTaskType.DeleteUwpRules => typeof(DeleteUwpRulesPayload),
            FirewallTaskType.DeleteAdvancedRules => typeof(DeleteRuleNamesPayload),
            FirewallTaskType.DeleteGroup => typeof(string),
            FirewallTaskType.DeleteWildcardRules or FirewallTaskType.RemoveWildcardRule or
                FirewallTaskType.RemoveWildcardDefinitionOnly => typeof(DeleteWildcardRulePayload),
            FirewallTaskType.ProcessPendingConnection => typeof(ProcessPendingConnectionPayload),
            FirewallTaskType.AcceptForeignRule or FirewallTaskType.EnableForeignRule or
                FirewallTaskType.DisableForeignRule or FirewallTaskType.DeleteForeignRule => typeof(ForeignRuleChangePayload),
            FirewallTaskType.AcceptAllForeignRules => typeof(AllForeignRuleChangesPayload),
            FirewallTaskType.CreateAdvancedRule => typeof(CreateAdvancedRulePayload),
            FirewallTaskType.EditAdvancedRule => typeof(EditAdvancedRulePayload),
            FirewallTaskType.AddWildcardRule => typeof(WildcardRule),
            FirewallTaskType.SetGroupEnabledState => typeof(SetGroupEnabledStatePayload),
            FirewallTaskType.UpdateWildcardRule => typeof(UpdateWildcardRulePayload),
            FirewallTaskType.DeleteallFirewallRules => typeof(object),
            FirewallTaskType.ImportRules => typeof(ImportRulesPayload),
            _ => throw new InvalidDataException("Unknown firewall task.")
        };
        return new FirewallTask(TaskType, Payload.Deserialize(type)
            ?? throw new InvalidDataException("Missing firewall task payload."));
    }
}

internal sealed record MachinePolicy
{
    public bool AutoAllowWhitelistedPublishers { get; init; }
    public bool AutoAllowSystemSignedApps { get; init; }
    public bool AlertOnForeignRules { get; init; } = true;
    public bool IsLoggingEnabled { get; init; }
    public int DnsRefreshIntervalMinutes { get; init; } = 4;
    public List<string> AutoAllowExclusions { get; init; } = [];

    internal static bool Contains(string name) => name is nameof(AutoAllowWhitelistedPublishers)
        or nameof(AutoAllowSystemSignedApps) or nameof(AlertOnForeignRules) or nameof(IsLoggingEnabled)
        or nameof(DnsRefreshIntervalMinutes) or nameof(AutoAllowExclusions);

    internal static MachinePolicy Read(AppSettings settings) => new()
    {
        AutoAllowWhitelistedPublishers = settings.AutoAllowWhitelistedPublishers,
        AutoAllowSystemSignedApps = settings.AutoAllowSystemSignedApps,
        AlertOnForeignRules = settings.AlertOnForeignRules,
        IsLoggingEnabled = settings.IsLoggingEnabled,
        DnsRefreshIntervalMinutes = settings.DnsRefreshIntervalMinutes,
        AutoAllowExclusions = [.. settings.AutoAllowExclusions]
    };

    internal void Apply(AppSettings settings)
    {
        settings.ApplyMachinePolicy(this);
    }
}

internal sealed record WildcardDecision(Guid ServiceEventId, WildcardRule Rule)
{
    // Keeps the wildcard's protocol, port and address limits; a plain Allow decision would open the whole application.
    internal FirewallTask ToTask(PendingConnectionViewModel pending) => new(FirewallTaskType.ApplyWildcardMatch,
        new ApplyWildcardMatchPayload { AppPath = pending.AppPath, ServiceName = pending.ServiceName, Rule = Rule });
}

internal sealed record ServiceState
{
    public Guid InstanceId { get; init; }
    public long Revision { get; init; }
    public long RulesRevision { get; init; }
    public bool LockedDown { get; init; }
    public MachinePolicy Policy { get; init; } = new();
    public List<PendingConnectionViewModel> Pending { get; init; } = [];
    public List<FirewallRuleChange> ForeignRules { get; init; } = [];
    public int DroppedNotifications { get; init; }
}

internal sealed record ServiceResponse
{
    public bool Success { get; init; } = true;
    public string Error { get; init; } = "";
    public ServiceState? State { get; init; }
    public List<string> Names { get; init; } = [];
    public int Count { get; init; }
    public List<FirewallRuleChange> Changes { get; init; } = [];
}
