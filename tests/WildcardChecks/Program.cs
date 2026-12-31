using MinimalFirewall;
using System.Reflection;

int failures = 0;

void Check(string path, string folder, bool expected)
{
    bool actual = WildcardRuleService.IsInFolder(path, folder);
    if (actual != expected)
    {
        failures++;
        Console.Error.WriteLine($"FAIL IsInFolder(\"{path}\", \"{folder}\") = {actual}, expected {expected}");
    }
}

Check(@"C:\Tools\app.exe", @"C:\Tools", true);
Check(@"C:\Tools\app.exe", @"C:\Tools\", true);
Check(@"C:\Tools\sub\app.exe", @"C:\Tools", true);
Check(@"c:\tools\APP.exe", @"C:\Tools", true);
Check(@"C:\app.exe", @"C:\", true);
Check(@"C:\ToolsEvil\app.exe", @"C:\Tools", false);
Check(@"C:\Tools", @"C:\Tools", false);
Check(@"D:\Tools\app.exe", @"C:\Tools", false);
Check(@"C:\Tools\app.exe", "", false);

void Suggest(string exePath, string expected)
{
    string? actual = WildcardRuleService.SuggestFolder(exePath);
    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
    {
        failures++;
        Console.Error.WriteLine($"FAIL SuggestFolder(\"{exePath}\") = \"{actual}\", expected \"{expected}\"");
    }
}

Suggest(@"D:\Apps\Discord\app-1.0.9015\Discord.exe", @"D:\Apps\Discord");
Suggest(@"D:\Apps\Chrome\Application\120.0.6099.71\chrome.exe", @"D:\Apps\Chrome\Application");
Suggest(@"D:\Apps\Tool\2.1\bin\1.0\tool.exe", @"D:\Apps\Tool\2.1\bin");
Suggest(@"D:\Apps\Steam\steam.exe", @"D:\Apps\Steam");
// A digit alone is not a version: 7-Zip stays, and nothing climbs to a drive root.
Suggest(@"D:\7-Zip\7z.exe", @"D:\7-Zip");
Suggest(@"D:\1.0\app.exe", @"D:\1.0");
// Never suggest a shared system folder such as Program Files.
string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
Suggest(Path.Combine(programFiles, "1.2.3", "app.exe"), Path.Combine(programFiles, "1.2.3"));

void Expect(bool condition, string message)
{
    if (!condition)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {message}");
    }
}

var wildcard = new WildcardRule
{
    FolderPath = @"C:\Program Files\WindowsApps\Example.Runtime.*\dependencies\native\git\ucrt64\bin",
    ExeName = "git-remote-https.exe",
    Action = "Allow (Outbound)"
};

var getDescription = typeof(FirewallActionsService)
    .GetMethod("GetWildcardDescription", BindingFlags.NonPublic | BindingFlags.Static)!
    .CreateDelegate<Func<WildcardRule, string>>();
string description = getDescription(wildcard);
Expect(description.StartsWith(MFWConstants.WildcardDescriptionPrefix) && !description.Contains('|'),
    "A generated rule must keep its wildcard tag without using forbidden description characters.");
wildcard.FolderPath = wildcard.FolderPath.ToLowerInvariant();
Expect(getDescription(wildcard) == description, "Changing path casing must preserve the deletion tag.");
wildcard.RemotePorts = "443";
Expect(getDescription(wildcard) != description, "Different scopes in the same folder must have different deletion tags.");

// Invalid ports fail before any firewall write. The awaiting caller must see that failure.
wildcard.RemotePorts = "invalid";
var logger = new UserActivityLogger();
var data = new FirewallDataService(null!, null!, null!, null!);
using var actions = new FirewallActionsService(null!, logger, null!, null!, null!, null!, data);
using var worker = new BackgroundFirewallTaskService(actions, logger, null!, data);
var applyMatch = typeof(BackgroundFirewallTaskService)
    .GetMethod("ApplyWildcardMatchAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
    .CreateDelegate<Func<ApplyWildcardMatchPayload, Task<bool>>>(worker);
var payload = new ApplyWildcardMatchPayload { AppPath = @"C:\Fixture\git-remote-https.exe", Rule = wildcard };
Expect(!await applyMatch(payload).WaitAsync(TimeSpan.FromSeconds(5)),
    "A failed wildcard write must report failure to the caller.");
Expect(worker.TakeLastOperationFailure() is ArgumentException, "The queue must retain the operation error.");
worker.Dispose();
Expect(!await applyMatch(payload).WaitAsync(TimeSpan.FromSeconds(5)),
    "A wildcard rejected by the queue must report failure to the caller.");

// WSL connections are answered one by one, so a wildcard's limits must be checked against each connection.
PendingConnectionViewModel Connection(string port, string address = "203.0.113.7", string protocol = "6", string app = @"C:\Linux\bin\curl") =>
    new() { AppPath = app, Direction = "Outgoing", Protocol = protocol, RemotePort = port, RemoteAddress = address };
var outboundDirectory = Directory.CreateTempSubdirectory("mfw-wildcard-outbound-");
try
{
    var open = typeof(WildcardRuleService).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string)])!;
    using var rules = (WildcardRuleService)open.Invoke([Path.Combine(outboundDirectory.FullName, "wildcard_rules.json")]);
    WildcardRule Rule(string action, string ports = "*", string addresses = "*", int proto = 256, string exe = "curl", string localPorts = "*") =>
        new() { FolderPath = @"C:\Linux\b*", ExeName = exe, Action = action, RemotePorts = ports, RemoteAddresses = addresses, Protocol = proto, LocalPorts = localPorts };
    rules.AddRule(Rule("Block (Inbound)"));
    rules.AddRule(Rule("Allow (Outbound)", localPorts: "5000"));
    Expect(rules.MatchOutbound(Connection("443")) == null, "Inbound-only rules and limits that cannot be checked must not answer an outbound connection.");
    rules.AddRule(Rule("Allow (Outbound)", "443,8000-8100", "203.0.113.0/24", 6));
    Expect(rules.MatchOutbound(Connection("443"))?.Action == "Allow (Outbound)", "A covered connection must match.");
    Expect(rules.MatchOutbound(Connection("8050")) != null, "A port range must match.");
    Expect(rules.MatchOutbound(Connection("22")) == null, "Another port must not match.");
    Expect(rules.MatchOutbound(Connection("443", "198.51.100.1")) == null, "Another address must not match.");
    Expect(rules.MatchOutbound(Connection("443", protocol: "17")) == null, "Another protocol must not match.");
    Expect(rules.MatchOutbound(Connection("443", app: @"C:\Linux\bin\wget")) == null, "Another program must not match.");
    rules.AddRule(Rule("Block (All)"));
    Expect(rules.MatchOutbound(Connection("22"))?.Action == "Block (All)", "A later rule must apply when an earlier rule does not cover the connection.");
    Expect(rules.MatchOutbound(Connection("", "203.0.113.7", "icmp"))?.Action == "Block (All)", "A rule without limits must cover every protocol.");
}
finally
{
    outboundDirectory.Delete(recursive: true);
}

// Use an isolated config to check compatibility and expiry without touching the active firewall.
var testDirectory = Directory.CreateTempSubdirectory("mfw-wildcard-checks-");
try
{
    string configPath = Path.Combine(testDirectory.FullName, "wildcard_rules.json");
    File.WriteAllText(configPath, """
        [{"FolderPath":"C:\\Fixture","ExeName":"tool*.exe","Action":"Allow (Outbound)"}]
        """);
    var constructor = typeof(WildcardRuleService).GetConstructor(
        BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string)])!;
    WildcardRuleService OpenRules() => (WildcardRuleService)constructor.Invoke([configPath]);
    var shouldIgnore = typeof(WildcardRuleService)
        .GetMethod("ShouldIgnoreNotification", BindingFlags.Instance | BindingFlags.NonPublic)!
        .CreateDelegate<Func<WildcardRuleService, string, bool>>();
    var ignoreRule = new WildcardRule
    {
        FolderPath = @"C:\Fixture",
        ExeName = "tool*.exe",
        Action = "Ignore",
        IgnoreUntil = DateTimeOffset.UtcNow.AddMinutes(10)
    };
    const string matchingApp = @"C:\Fixture\bin\Tool-new.exe";

    using (var rules = OpenRules())
    {
        Expect(rules.Match(matchingApp)?.Action == "Allow (Outbound)", "A legacy wildcard must still match.");
        Expect(!shouldIgnore(rules, matchingApp), "A legacy wildcard must never mute notifications.");
        rules.AddRule(ignoreRule);
    }

    using (var rules = OpenRules())
    {
        Expect(shouldIgnore(rules, matchingApp), "An active wildcard Ignore must survive a reload.");
        Expect(!shouldIgnore(rules, @"C:\Fixture\other.exe"), "Ignore must respect the executable pattern.");
        Expect(!shouldIgnore(rules, @"C:\FixtureOther\tool.exe"), "Ignore must respect folder boundaries.");
        Expect(rules.Match(matchingApp)?.Action == "Allow (Outbound)", "Ignore must not replace an Allow or Block match.");

        var stored = rules.GetRules().Single(rule => rule.Action == "Ignore");
        var expiredRule = new WildcardRule
        {
            FolderPath = stored.FolderPath,
            ExeName = stored.ExeName,
            Action = stored.Action,
            IgnoreUntil = DateTimeOffset.UtcNow.AddSeconds(-1)
        };
        Expect(rules.UpdateRule(stored, expiredRule), "Editing an Ignore must update its expiry.");
        Expect(!shouldIgnore(rules, matchingApp), "An expired wildcard Ignore must stop muting notifications.");
        rules.AddRule(ignoreRule);
        Expect(shouldIgnore(rules, matchingApp) && rules.GetRules().Count == 2,
            "Adding the same Ignore again must renew it without duplicating the definition.");
    }

    using var ignoreOnly = OpenRules();
    ignoreOnly.RemoveRule(ignoreOnly.GetRules().Single(rule => rule.Action == "Allow (Outbound)"));
    Expect(ignoreOnly.Match(matchingApp) == null && shouldIgnore(ignoreOnly, matchingApp),
        "An Ignore-only match must never be returned for Windows Firewall rule creation.");

    using var importActions = new FirewallActionsService(null!, logger, null!, null!, null!, ignoreOnly, data);
    using var importWorker = new BackgroundFirewallTaskService(importActions, logger, ignoreOnly, data);
    importActions.BackgroundTaskService = importWorker;

    const string import = """
        {"WildcardRules":[{"FolderPath":"C:\\Import","Action":"Block (Outbound)"}]}
        """;
    await importActions.ImportRulesAsync(import, replace: false).WaitAsync(TimeSpan.FromSeconds(5));
    using (var reloaded = OpenRules())
    {
        Expect(reloaded.Match(@"C:\Import\tool.exe")?.Action == "Block (Outbound)",
            "A queued wildcard-only import must finish and persist its definitions.");
    }

    try
    {
        await importActions.ImportRulesAsync("""
            {"AdvancedRules":[],"WildcardRules":[{"FolderPath":"C:\\Import","Action":"Invalid"}]}
            """, replace: true).WaitAsync(TimeSpan.FromSeconds(5));
        Expect(false, "Replace must surface invalid definitions to the caller.");
    }
    catch (ArgumentException)
    {
        Expect(ignoreOnly.GetRules().Count == 2, "Invalid Replace must preserve the existing definitions.");
        using var reloaded = OpenRules();
        Expect(reloaded.GetRules().Count == 2, "Invalid Replace must preserve the rules file.");
    }

    // Force the atomic file move to fail without touching the app's real configuration.
    File.Move(configPath, configPath + ".original");
    Directory.CreateDirectory(configPath);
    try
    {
        await importActions.ImportRulesAsync("""
            {"WildcardRules":[{"FolderPath":"C:\\WriteFailure","Action":"Allow (Outbound)"}]}
            """, replace: false).WaitAsync(TimeSpan.FromSeconds(5));
        Expect(false, "Import must surface an error if wildcard definitions could not be written.");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Expect(ignoreOnly.GetRules().Count == 2, "Failed persistence must preserve the cached definitions.");
    }
}
finally
{
    testDirectory.Delete(recursive: true);
}

Console.WriteLine(failures == 0 ? "Wildcard checks passed." : $"{failures} wildcard check(s) failed.");
return failures == 0 ? 0 : 1;
