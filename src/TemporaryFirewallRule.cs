using NetFwTypeLib;

namespace MinimalFirewall;

internal static class TemporaryFirewallRule
{
    internal const string Prefix = "MFW - Temp Allow - ";
    internal const string AllowAllPrefix = Prefix + "All Outbound - ";
    internal const string SystemIcmpv6Prefix = Prefix + "System - In - ICMPv6 - ";
    internal const string ApplicationDescription = "Temporarily allowed by Minimal Firewall.";
    internal const string AllowAllDescription = "Temporarily allows all outbound traffic.";
    private const string ExpiryMarkerPrefix = "Minimal Firewall temporary allowance: ";

    internal static string GetExpiryMarker(Guid grantId) => $"{ExpiryMarkerPrefix}{grantId:N}";

    internal static bool HasExpiryMarker(string? description) =>
        description != null && HasGeneratedName(description, ExpiryMarkerPrefix, "N");

    internal static bool IsAllowAllName(string name) => HasGeneratedName(name, AllowAllPrefix, "N");

    internal static bool IsOwned(FirewallRuleService.FirewallRuleSnapshot rule)
    {
        if (!string.Equals(rule.Grouping, MFWConstants.MainRuleGroup, StringComparison.OrdinalIgnoreCase) ||
            rule.Action != NET_FW_ACTION_.NET_FW_ACTION_ALLOW ||
            !rule.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ||
            rule.LocalAppPackageId.Length != 0)
        {
            return false;
        }

        bool scheduled = HasExpiryMarker(rule.Description);
        bool inbound = rule.Direction == NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_IN;
        if (IsAllowAllName(rule.Name))
        {
            return rule.Direction == NET_FW_RULE_DIRECTION_.NET_FW_RULE_DIR_OUT &&
                rule.Protocol == ProtocolTypes.Any.Value && rule.ServiceName.Length == 0 &&
                rule.ApplicationName.Length == 0 && (scheduled || rule.Description == AllowAllDescription);
        }

        if (rule.ServiceName.Length != 0)
        {
            string suffix = rule.Protocol == 6 ? " - TCP" : " - UDP";
            if (rule.Protocol is not (6 or 17) || (!scheduled && rule.Description.Length != 0) ||
                !rule.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Existing service rules have no description; verify their generated
            // name against the service, direction and protocol in Windows Firewall.
            string service = rule.ServiceName.Split(',')[0].Trim();
            string stem = $"{Prefix}{service} - {(inbound ? "In" : "Out")} - ";
            return HasGeneratedName(rule.Name[..^suffix.Length], stem, "D");
        }

        if (rule.Protocol == ProtocolTypes.ICMPv6.Value)
        {
            return inbound && (scheduled || rule.Description.Length == 0) &&
                string.Equals(rule.ApplicationName, "System", StringComparison.OrdinalIgnoreCase) &&
                HasGeneratedName(rule.Name, SystemIcmpv6Prefix, "D");
        }

        // Application rules already carry a marker in the firewall policy.
        int separator = rule.Name.LastIndexOf(" - ", StringComparison.Ordinal);
        return rule.Protocol == ProtocolTypes.Any.Value && (scheduled || rule.Description == ApplicationDescription) &&
            separator >= Prefix.Length &&
            Guid.TryParseExact(rule.Name.AsSpan(separator + 3), "D", out _);
    }

    private static bool HasGeneratedName(string name, string stem, string format) =>
        name.StartsWith(stem, StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(name.AsSpan(stem.Length), format, out _);
}
