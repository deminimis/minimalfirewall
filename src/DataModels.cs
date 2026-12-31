using System.IO;
using System.ComponentModel;
using NetFwTypeLib;
using System.Text.Json.Serialization;
using MinimalFirewall.TypedObjects;

namespace MinimalFirewall;

public class ExportContainer
{
    public DateTime ExportDate { get; set; }
    public List<AdvancedRuleViewModel> AdvancedRules { get; set; } = [];
    public List<WildcardRule> WildcardRules { get; set; } = [];
}

public enum SearchMode { Name, Path }
public enum RuleType { Program, Service, UWP, Wildcard, Advanced }
public enum ChangeType { New, Modified, Deleted }

public class FirewallRuleChange
{
    public ChangeType Type { get; set; }

    // Ensure Rule is never null to prevent crashes in computed properties below
    private AdvancedRuleViewModel _rule = new();
    public AdvancedRuleViewModel Rule
    {
        get => _rule;
        set => _rule = value ?? new();
    }

    public AdvancedRuleViewModel? OldRule { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.Now;

    // Computed properties for easy UI binding or logging
    public string Name => Rule.Name;
    public string Status => Rule.Status;
    public string ProtocolName => Rule.ProtocolName;
    public string LocalPorts => Rule.LocalPorts;
    public string RemotePorts => Rule.RemotePorts;
    public string LocalAddresses => Rule.LocalAddresses;
    public string RemoteAddresses => Rule.RemoteAddresses;
    public string ApplicationName => Rule.ApplicationName;
    public string ServiceName => Rule.ServiceName;
    public string Profiles => Rule.Profiles;
    public string Grouping => Rule.Grouping;
    public string Description => Rule.Description;
    public string Publisher { get; set; } = string.Empty;
    public string Intervention { get; set; } = string.Empty;
}

public class UnifiedRuleViewModel
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public RuleType Type { get; set; }

    [JsonIgnore]
    public string RuleTarget => Type switch
    {
        RuleType.Program => Path,
        RuleType.Service => Name,
        RuleType.UWP => UwpPackageFamilyName ?? string.Empty,
        _ => string.Empty
    };

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UwpPackageFamilyName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WildcardRule? WildcardDefinition { get; set; }
}

public class AggregatedRuleViewModel : AdvancedRuleViewModel
{
    public string InboundStatus { get; set; } = string.Empty;
    public string OutboundStatus { get; set; } = string.Empty;
    public List<AdvancedRuleViewModel> UnderlyingRules { get; set; } = [];
}

public class AdvancedRuleViewModel
{
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public Directions Direction { get; set; }
    public string LocalPorts { get; set; } = string.Empty;
    public string RemotePorts { get; set; } = string.Empty;
    public int Protocol { get; set; }
    public string ProtocolName { get; set; } = string.Empty;
    public string ApplicationName { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string LocalAppPackageId { get; set; } = string.Empty;
    public string LocalAddresses { get; set; } = string.Empty;
    public string RemoteAddresses { get; set; } = string.Empty;
    public string Profiles { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Grouping { get; set; } = string.Empty;
    public RuleType Type { get; set; }
    public WildcardRule? WildcardDefinition { get; set; }
    public string InterfaceTypes { get; set; } = string.Empty;
    public string IcmpTypesAndCodes { get; set; } = string.Empty;
    public DateTime? DateAdded { get; set; }
    public string AutoAllowedPublisher { get; set; } = string.Empty;

    // Where the rule is enforced; empty for Windows Firewall rules, "WSL (<distro>)" for OpenSnitch rules.
    public string Attributes { get; set; } = string.Empty;
    // OpenSnitch rule name; set only for WSL rules.
    public string WslRuleName { get; set; } = string.Empty;
    // Distro that holds the OpenSnitch rule; the same rule name can exist in several distros.
    public string WslDistro { get; set; } = string.Empty;
    public bool IsWsl => WslRuleName.Length > 0;

    internal bool HasDomainTag => Description?.Contains("[MFW-Domain:", StringComparison.Ordinal) == true;

    // Checks if all firewall-relevant properties match (Case-Insensitive for strings)
    public bool HasSameSettings(AdvancedRuleViewModel? other)
    {
        if (other is null)
        {
            return false;
        }

        static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        return Eq(Name, other.Name) &&
               Eq(Description, other.Description) &&
               IsEnabled == other.IsEnabled &&
               Eq(Status, other.Status) &&
               Direction == other.Direction &&
               Protocol == other.Protocol &&
               Eq(ApplicationName, other.ApplicationName) &&
               Eq(ServiceName, other.ServiceName) &&
               Eq(LocalAppPackageId, other.LocalAppPackageId) &&
               Eq(LocalPorts, other.LocalPorts) &&
               Eq(RemotePorts, other.RemotePorts) &&
               Eq(LocalAddresses, other.LocalAddresses) &&
               Eq(RemoteAddresses, other.RemoteAddresses) &&
               Eq(Profiles, other.Profiles) &&
               Eq(Grouping, other.Grouping) &&
               Eq(InterfaceTypes, other.InterfaceTypes) &&
               Eq(IcmpTypesAndCodes, other.IcmpTypesAndCodes);
    }
}

public class FirewallRuleHashModel
{
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? ApplicationName { get; set; }
    public string? ServiceName { get; set; }
    public int Protocol { get; set; }
    public string? LocalPorts { get; set; }
    public string? RemotePorts { get; set; }
    public string? LocalAddresses { get; set; }
    public string? RemoteAddresses { get; set; }
    public NET_FW_RULE_DIRECTION_ Direction { get; set; }
    public NET_FW_ACTION_ Action { get; set; }
    public bool Enabled { get; set; }
}

public class ProgramViewModel
{
    public string Name { get; set; } = string.Empty;
    public string ExePath { get; set; } = string.Empty;
}

public class RuleFilterViewModel : INotifyPropertyChanged
{
    private bool _isEnabled = true;
    public string Name { get; set; } = string.Empty;
    public RuleType Type { get; set; }
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            _isEnabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public class PendingConnectionViewModel
{
    public DateTime ObservedAt { get; set; } = DateTime.Now;
    public string ProcessId { get; set; } = string.Empty;
    public string CommandLine { get; set; } = string.Empty;
    public string ParentProcessId { get; set; } = string.Empty;
    public string ParentProcessName { get; set; } = string.Empty;
    public string ProcessOwner { get; set; } = string.Empty;
    public string AppPath { get; set; } = string.Empty;
    public string FileName => Path.GetFileName(AppPath);
    internal bool IsServiceHost => FileName.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase);
    public string Direction { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string Protocol { get; set; } = string.Empty;

    // Friendly name for the IANA protocol number reported by Event 5157.
    // Falls back to the raw value if unrecognized.
    public string ProtocolDisplay => Protocol switch
    {
        "1" => "ICMPv4",
        "2" => "IGMP",
        "6" => "TCP",
        "17" => "UDP",
        "58" => "ICMPv6",
        _ => Protocol
    };

    public string RemotePort { get; set; } = string.Empty;
    public string RemoteAddress { get; set; } = string.Empty;
    public string LocalPort { get; set; } = string.Empty;
    public string LocalAddress { get; set; } = string.Empty;
    public string FilterId { get; set; } = string.Empty;
    public string LayerId { get; set; } = string.Empty;

    // Set for connections asked by opensnitchd in WSL: the decision goes back to the daemon
    // instead of creating a Windows Firewall rule.
    public Action<string, TimeSpan>? WslReply { get; set; }
    public bool IsWsl => WslReply != null;

    public string FilterOrigin { get; set; } = string.Empty;
    public string InterfaceIndex { get; set; } = string.Empty;

    internal bool CanCreateServiceHostDestinationRule =>
        IsServiceHost && Path.IsPathFullyQualified(AppPath) &&
        Direction == "Outgoing" && Protocol is "6" or "17" &&
        IsDefaultOutboundBlock &&
        ushort.TryParse(RemotePort, out ushort port) && port > 0 &&
        IsConcreteDestinationAddress(RemoteAddress);

    // Older 5157 records do not have a filter origin. The user must still review
    // the scope; a rule cannot override an explicit firewall block.
    private bool IsDefaultOutboundBlock =>
        string.IsNullOrEmpty(FilterOrigin) ||
        FilterOrigin.Equals("Default Outbound", StringComparison.OrdinalIgnoreCase);

    internal static bool IsConcreteDestinationAddress(string value) =>
        System.Net.IPAddress.TryParse(value, out var address) &&
        !address.Equals(System.Net.IPAddress.Any) &&
        !address.Equals(System.Net.IPAddress.IPv6Any) &&
        !address.Equals(System.Net.IPAddress.Broadcast) &&
        !address.IsIPv6Multicast &&
        (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ||
            address.GetAddressBytes()[0] is not (>= 224 and <= 239));
}

public class WildcardRule
{
    internal const string IgnoreAction = "Ignore";

    public string FolderPath { get; set; } = string.Empty;
    public string ExeName { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public int Protocol { get; set; } = 256; // 256 is the magic number for "Any" protocol
    public string LocalPorts { get; set; } = "*";
    public string RemotePorts { get; set; } = "*";
    public string RemoteAddresses { get; set; } = "*";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? IgnoreUntil { get; set; }

    [JsonIgnore]
    internal bool IsIgnore => string.Equals(Action?.Trim(), IgnoreAction, StringComparison.OrdinalIgnoreCase);
}

[JsonSerializable(typeof(List<WildcardRule>))]
internal partial class WildcardRuleJsonContext : JsonSerializerContext { }

[JsonSerializable(typeof(ExportContainer))]
internal partial class ExportContainerJsonContext : JsonSerializerContext { }

public class UwpApp
{
    public string Name { get; set; } = string.Empty;
    public string PackageFamilyName { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public string Status { get; set; } = "Undefined";
}

[JsonSerializable(typeof(List<UwpApp>))]
internal partial class UwpAppJsonContext : JsonSerializerContext { }

public class ServiceViewModel
{
    public string ServiceName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ExePath { get; set; } = string.Empty;
}

public class RuleCacheModel
{
    public string? ProgramRules { get; set; }
    public string? AdvancedRules { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<UnifiedRuleViewModel>))]
[JsonSerializable(typeof(List<AdvancedRuleViewModel>))]
[JsonSerializable(typeof(RuleCacheModel))]
internal partial class CacheJsonContext : JsonSerializerContext { }

public enum FirewallTaskType
{
    ApplyApplicationRule,
    ReplaceApplicationRules,
    ApplyServiceRule,
    ApplyUwpRule,
    DeleteSelectedRule,
    DeleteApplicationRules,
    DeleteUwpRules,
    DeleteAdvancedRules,
    DeleteGroup,
    DeleteWildcardRules,
    ProcessPendingConnection,
    AcceptForeignRule,
    EnableForeignRule,
    DeleteForeignRule,
    DisableForeignRule,
    AcceptAllForeignRules,
    CreateAdvancedRule,
    EditAdvancedRule,
    AddWildcardRule,
    ApplyWildcardMatch,
    SetGroupEnabledState,
    UpdateWildcardRule,
    RemoveWildcardRule,
    RemoveWildcardDefinitionOnly,
    DeleteallFirewallRules,
    ImportRules
}

public class FirewallTask
{
    public FirewallTaskType TaskType { get; set; }
    public object Payload { get; set; }
    public string Description { get; set; }
    internal TaskCompletionSource<bool>? Completion { get; init; }

    public FirewallTask(FirewallTaskType taskType, object payload, string description = "Processing...")
    {
        TaskType = taskType;
        Payload = payload;
        Description = description;
    }

    // Generic helper to avoid manual casting in Logic/UI layers
    public T? GetPayload<T>() where T : class
    {
        return Payload as T;
    }
}

// Payload DTOs converted to records for Immutability and built-in ToString() logging
public record ApplyApplicationRulePayload
{
    public List<string> AppPaths { get; init; } = [];
    public string Action { get; init; } = "";
    public string? WildcardSourcePath { get; init; }
    public string? AutoAllowedPublisher { get; init; }
}

public record ReplaceApplicationRulesPayload
{
    public string AppPath { get; init; } = string.Empty;
    public Directions Directions { get; init; }
    public string Action { get; init; } = string.Empty;
}
public sealed record ApplicationRuleReplacementPreview
{
    public string AppPath { get; init; } = string.Empty;
    public Directions Directions { get; init; }
    public string Action { get; init; } = string.Empty;
    public int MatchingRuleCount { get; init; }
    public int InboundRuleCount { get; init; }
    public int OutboundRuleCount { get; init; }
    public bool IncludesThirdPartyRules { get; init; }
    public IReadOnlyList<string> Profiles { get; init; } = [];
    public IReadOnlyList<string> Protocols { get; init; } = [];
    public IReadOnlyList<string> LocalPorts { get; init; } = [];
    public IReadOnlyList<string> RemotePorts { get; init; } = [];
    public IReadOnlyList<string> LocalAddresses { get; init; } = [];
    public IReadOnlyList<string> RemoteAddresses { get; init; } = [];
    public IReadOnlyList<string> Services { get; init; } = [];
}
public record ApplyServiceRulePayload { public string ServiceName { get; init; } = ""; public string Action { get; init; } = ""; public string? AppPath { get; init; } }
public record ApplyUwpRulePayload { public List<UwpApp> UwpApps { get; init; } = []; public string Action { get; init; } = ""; }
public sealed record DeleteSelectedRulePayload
{
    public AdvancedRuleViewModel Rule { get; init; } = new();
}

public sealed record DeleteApplicationRulesPayload
{
    public List<string> AppPaths { get; init; } = [];
}

public sealed record DeleteRuleNamesPayload
{
    public List<string> RuleNames { get; init; } = [];
}

public sealed record DeleteUwpRulesPayload
{
    public List<string> PackageFamilyNames { get; init; } = [];
}

public sealed record ApplicationRuleDeletionPreview
{
    public string AppPath { get; init; } = string.Empty;
    public int MatchingRuleCount { get; init; }
    public int InboundRuleCount { get; init; }
    public int OutboundRuleCount { get; init; }
    public int AllowRuleCount { get; init; }
    public int BlockRuleCount { get; init; }
    public int MinimalFirewallRuleCount { get; init; }
    public int OtherRuleCount { get; init; }
    public IReadOnlyList<string> RuleNames { get; init; } = [];
    public IReadOnlyList<string> RuleTypes { get; init; } = [];
}
public record DeleteWildcardRulePayload { public WildcardRule Wildcard { get; init; } = new(); }
    public sealed record ApplyWildcardMatchPayload
{
    public string AppPath { get; init; } = string.Empty;
    public string ServiceName { get; init; } = string.Empty;
    public WildcardRule Rule { get; init; } = new();
}
public record ProcessPendingConnectionPayload { public PendingConnectionViewModel PendingConnection { get; init; } = new(); public string Decision { get; init; } = ""; public TimeSpan Duration { get; init; } = default; public bool TrustPublisher { get; init; } = false; }
public record ForeignRuleChangePayload { public FirewallRuleChange Change { get; init; } = new(); public bool Acknowledge { get; init; } = true; }
public record AllForeignRuleChangesPayload { public List<FirewallRuleChange> Changes { get; init; } = []; }
public record CreateAdvancedRulePayload
{
    public AdvancedRuleViewModel ViewModel { get; init; } = new();
    public string InterfaceTypes { get; init; } = "";
    public string IcmpTypesAndCodes { get; init; } = "";
    public bool RequireExactRule { get; init; }
}

public record EditAdvancedRulePayload
{
    public AdvancedRuleViewModel OriginalRule { get; init; } = new();
    public AdvancedRuleViewModel UpdatedRule { get; init; } = new();
}
public record SetGroupEnabledStatePayload { public string GroupName { get; init; } = string.Empty; public bool IsEnabled { get; init; } }
public record UpdateWildcardRulePayload { public WildcardRule OldRule { get; init; } = new(); public WildcardRule NewRule { get; init; } = new(); }
public record ImportRulesPayload { public string JsonContent { get; init; } = string.Empty; public bool Replace { get; init; } }
