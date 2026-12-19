using MinimalFirewall;

internal static class RuleWatcherChecks
{
    internal static void Run()
    {
        const string text = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|App=C:\\Synthetic\\a.exe|Name=Synthetic rule|Desc=Name=other|";
        var rule = FirewallSentryService.ParseRule(text);
        Check(rule.Name == "Synthetic rule" && rule.Group == "", "The display name must come from the Name field.");
        Check(FirewallSentryService.ParseRule(text + "EmbedCtxt=Vendor|").Group == "Vendor", "The group must come from the EmbedCtxt field.");

        var own = FirewallSentryService.ParseRule($"v2.33|Name=Own|EmbedCtxt={MFWConstants.MainRuleGroup}|");
        var edited = FirewallSentryService.ParseRule(text.Replace("Active=TRUE", "Active=FALSE"));
        var renamed = FirewallSentryService.ParseRule(text.Replace("Synthetic rule", "Renamed"));

        Expect([], [("{1}", rule)], [("{1}", rule)]);
        Expect([("Synthetic rule", ChangeType.New)], [], [("{1}", rule), ("{2}", own)]);
        Expect([("Synthetic rule", ChangeType.Modified)], [("{1}", rule)], [("{1}", edited)]);
        Expect([("Synthetic rule", ChangeType.Deleted)], [("{1}", rule), ("{2}", own)], []);
        Expect([("Synthetic rule", ChangeType.Deleted), ("Renamed", ChangeType.New)], [("{1}", rule)], [("{1}", renamed)]);
        // Another rule still has the same name, so its audit entry must stay.
        Expect([], [("{1}", rule), ("{2}", rule)], [("{2}", rule)]);
        Console.WriteLine("Firewall rule watcher checks passed.");
    }

    private static void Expect((string, ChangeType)[] expected, (string, FirewallSentryService.KnownRule)[] before,
        (string, FirewallSentryService.KnownRule)[] after)
    {
        var actual = FirewallSentryService.FindChanges(before.ToDictionary(r => r.Item1, r => r.Item2), after.ToDictionary(r => r.Item1, r => r.Item2));
        Check(actual.SequenceEqual(expected), $"Expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
