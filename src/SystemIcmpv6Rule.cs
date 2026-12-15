using MinimalFirewall.TypedObjects;
using System.Net;
using System.Net.Sockets;

namespace MinimalFirewall;

internal static class SystemIcmpv6Rule
{
    // Keep service decisions and executable rules on their existing paths.
    internal static bool AppliesTo(PendingConnectionViewModel pending) =>
        PathResolver.IsSystemApplication(pending.AppPath) &&
        string.IsNullOrEmpty(pending.ServiceName) &&
        pending.Direction == "Incoming" && pending.Protocol == "58";

    internal static void Apply(PendingConnectionViewModel pending, string decision, TimeSpan duration,
        Action<AdvancedRuleViewModel> writeRule, TemporaryRuleManager temporaryRules,
        Action<string, TimeSpan> startTimer, Action<string> deleteRule)
    {
        var rule = Create(pending, decision);
        if (decision != "TemporaryAllow")
        {
            writeRule(rule);
            return;
        }

        if (duration.TotalMilliseconds < 1 || duration.TotalMilliseconds > uint.MaxValue - 1)
            throw new InvalidOperationException("Invalid temporary rule duration.");

        // Persist the expiry first so startup can recover if the process stops during creation.
        var expiryUtc = DateTime.UtcNow.Add(duration);
        temporaryRules.AddPersisted(rule.Name, expiryUtc);
        try
        {
            writeRule(rule);
            startTimer(rule.Name, expiryUtc - DateTime.UtcNow);
        }
        catch (Exception setupError)
        {
            try
            {
                deleteRule(rule.Name);
            }
            catch (Exception rollbackError)
            {
                // Keep the saved expiry so startup can retry cleanup.
                throw new AggregateException($"Could not remove temporary firewall rule '{rule.Name}' after setup failed.",
                    setupError, rollbackError);
            }

            temporaryRules.Remove(rule.Name);
            throw;
        }
    }

    internal static AdvancedRuleViewModel Create(PendingConnectionViewModel pending, string decision)
    {
        if (!AppliesTo(pending) || !FirewallEventListenerService.IsSystemProcessId(pending.ProcessId))
            throw new InvalidOperationException("The event could not be attributed to System (PID 4).");

        // Never substitute '*' for a missing endpoint or discard an interface zone.
        string remote = GetAddress(pending.RemoteAddress);
        string local = GetAddress(pending.LocalAddress);
        string action = decision switch
        {
            "Allow" or "TemporaryAllow" => "Allow",
            "Block" => "Block",
            _ => throw new InvalidOperationException("Unsupported System ICMPv6 decision.")
        };

        return new AdvancedRuleViewModel
        {
            Name = decision == "TemporaryAllow"
                ? $"MFW - Temp Allow - System - In - ICMPv6 - {Guid.NewGuid()}"
                : $"MFW - System - In - ICMPv6 - {action} - {remote} to {local}",
            Grouping = MFWConstants.MainRuleGroup,
            ApplicationName = "System",
            Type = RuleType.Advanced,
            Status = action,
            IsEnabled = true,
            Direction = Directions.Incoming,
            Protocol = ProtocolTypes.ICMPv6.Value,
            // Event 5157 does not establish an ICMP type or code from its port fields.
            IcmpTypesAndCodes = "*",
            RemoteAddresses = remote,
            LocalAddresses = local,
            Profiles = "All",
            InterfaceTypes = "All"
        };
    }

    private static string GetAddress(string value)
    {
        if (!IPAddress.TryParse(value, out var address) ||
            address.AddressFamily != AddressFamily.InterNetworkV6 ||
            address.IsIPv4MappedToIPv6 || address.Equals(IPAddress.IPv6Any) ||
            address.IsIPv6Multicast || address.IsIPv6LinkLocal || value.Contains('%'))
            throw new InvalidOperationException("This decision requires two unicast IPv6 addresses. Link-local and scoped addresses are unsupported.");

        return address.ToString();
    }
}
