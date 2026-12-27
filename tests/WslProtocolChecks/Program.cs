using System.Text;
using MinimalFirewall;

int failures = 0;
void Check(bool condition, string message)
{
    if (!condition) { failures++; Console.Error.WriteLine("FAIL " + message); }
}

// Protobuf helpers to build the messages opensnitchd sends.
static byte[] Varint(ulong value)
{
    var bytes = new List<byte>();
    while (value >= 0x80) { bytes.Add((byte)(value | 0x80)); value >>= 7; }
    bytes.Add((byte)value);
    return [.. bytes];
}
static byte[] Bytes(int field, byte[] value) => [.. Varint((ulong)(field << 3 | 2)), .. Varint((ulong)value.Length), .. value];
static byte[] Text(int field, string value) =>
    [.. Varint((ulong)(field << 3 | 2)), .. Varint((ulong)Encoding.UTF8.GetByteCount(value)), .. Encoding.UTF8.GetBytes(value)];
static byte[] Number(int field, ulong value) => [.. Varint((ulong)(field << 3)), .. Varint(value)];
static bool Contains(byte[] data, string text) =>
    Encoding.UTF8.GetString(data).Contains(text, StringComparison.Ordinal);

// ui.proto Connection: protocol=1, dst_ip=4, dst_port=6, user_id=7, process_id=8, process_path=9, process_args=11,
// plus fields the bridge ignores (src_ip=2, process_env map=12).
byte[] connection =
[
    .. Text(1, "tcp"), .. Text(2, "172.22.74.152"), .. Text(4, "93.184.215.14"), .. Number(6, 443),
    .. Number(7, 1000), .. Number(8, 300_000), .. Text(9, "/usr/bin/curl"),
    .. Text(11, "curl"), .. Text(11, "https://example.com"), .. Text(12, "\n\x04HOME\x12\x05/root"),
];
var parsed = OpenSnitchProtocol.ReadConnection(connection);
Check(parsed.Protocol == "tcp" && parsed.DstIp == "93.184.215.14" && parsed.DstPort == 443, "a connection's endpoint must be decoded");
Check(parsed.UserId == 1000 && parsed.ProcessId == 300_000 && parsed.ProcessPath == "/usr/bin/curl", "a connection's process must be decoded (multi-byte varints included)");
Check(parsed.ProcessArgs.SequenceEqual(["curl", "https://example.com"]), "repeated process arguments must be kept in order");

foreach (string code in new[] { "distro", "systemd", "packages", "queue", "service" })
    Check(WslSetupStep.For(code, "Debian").Commands is { Length: > 0 } commands && !commands.Contains('\n'), $"setup step {code} must offer a one-line command (sudo would read a second line as the password)");
Check(WslSetupStep.For("version", "Debian", "1.7.2").Problem.Contains("1.7.2"), "an unsupported OpenSnitch version must be named");
int queue = WslSetupStep.QueueNumber("Debian");
Check(WslSetupStep.For("queue", "Debian").Commands.Contains($"-queue-num {queue}\""), "the queue command must use the distro's queue");
Check(queue is >= 1000 and < 65535 && queue % 2 == 0, "a queue number must leave room for the second queue of OpenSnitch");
Check(queue != WslSetupStep.QueueNumber("Debian-copy"), "a copied distro must get another queue");

// Each bridge answers for its own distro only.
var debian = new WslOpenSnitchBridge(_ => { }, "Debian", false);
Check(debian.ToWindowsPath("/usr/bin/curl") == @"\\wsl.localhost\Debian\usr\bin\curl", "a Linux path must name its distro");
Check(debian.ToLinuxPath(@"\\wsl.localhost\Debian\usr\bin\curl") == "/usr/bin/curl", "a path must survive a round trip");
Check(debian.ToLinuxPath(@"\\wsl.localhost\Debian-copy\usr\bin\curl") == null, "a path of another distro must not match");

// Without an executable path opensnitchd sends the process name, which its rules also use.
string unknown = debian.ToWindowsPath("cups-browsed");
Check(unknown == @"\\wsl.localhost\Debian\(unknown path)\cups-browsed" && Path.GetFileName(unknown) == "cups-browsed", "a bare process name must not run into the distro name");
Check(debian.ToLinuxPath(unknown) == "cups-browsed", "a bare process name must survive a round trip");
Check(debian.ToLinuxPath(debian.ToWindowsPath("/init")) == "/init", "a program at the root must stay an absolute path");
Check(WildcardRuleService.SuggestFolder(unknown) == @"\\wsl.localhost\Debian", "a wildcard for a bare process name must cover its distro");
var origins = new[] { NotifierForm.GetOrigin(unknown, true), NotifierForm.GetOrigin(@"\\wsl.localhost\Ubuntu\usr\bin\curl", true),
    NotifierForm.GetOrigin(@"C:\Distros\Old\rootfs\usr\bin\curl", false), NotifierForm.GetOrigin(@"C:\app.exe", false) };
Check(origins.Select(o => o.Text).SequenceEqual(["WSL 2 - Debian", "WSL 2 - Ubuntu", "WSL 1", "Windows"]), "a popup must name where the program runs");
Check(origins.Select(o => o.Color).Distinct().Count() == 4, "Windows, WSL 1, Debian and Ubuntu must have different colors");
Check(NotifierForm.GetOrigin(@"\\wsl.localhost\Debian\home\me\app.exe", false).Text == "Windows", "a Windows program stored in a distro still runs in Windows");

Check(OpenSnitchProtocol.MapDecision("Allow", default) == ("allow", "always"), "Allow must save a permanent allow rule");
Check(OpenSnitchProtocol.MapDecision("Block", default) == ("deny", "always"), "Block must save a permanent deny rule");
Check(OpenSnitchProtocol.MapDecision("TemporaryAllow", TimeSpan.FromMinutes(5)) == ("allow", "300s"), "a temporary allow must use an opensnitch duration");
Check(OpenSnitchProtocol.MapDecision("Ignore", default) == ("deny", "once"), "Ignore must deny this connection only");
Check(OpenSnitchProtocol.MapDecision("AllowOnce", default) == ("allow", "once"), "AllowOnce must not save a rule");

// Two distros list the same sockets; only the owner names the process.
static WslConnection Socket(int port, string path) => new("tcp", System.Net.IPAddress.Loopback, port, System.Net.IPAddress.Loopback, 443, 1, 0, 0, path, true);
var merged = WslOpenSnitchBridge.MergeConnections([("Ubuntu", [Socket(1, "/usr/bin/curl"), Socket(2, ""), Socket(3, "")]), ("Debian", [Socket(1, ""), Socket(2, "/usr/bin/wget"), Socket(3, "")])]);
Check(merged.Select(m => (m.Distro, m.Connection.LocalPort)).SequenceEqual([("Ubuntu", 1), ("Debian", 2), ("Ubuntu", 3)]), "a socket seen by several distros must be listed once, for its owner");

string? answer = null;
var question = new PendingConnectionViewModel { AppPath = @"\\wsl.localhost\Ubuntu\usr\bin\curl", Direction = "Outgoing", WslReply = (decision, _) => answer = decision };
Check(!MainViewModel.AnswerWslWithoutLockdown(question, lockedDown: true) && answer == null, "Lockdown must leave the WSL question to the user");
Check(MainViewModel.AnswerWslWithoutLockdown(question, lockedDown: false) && answer == "AllowOnce", "without Lockdown a WSL connection must be allowed without a prompt");
Check(!MainViewModel.AnswerWslWithoutLockdown(new PendingConnectionViewModel { AppPath = @"C:\app.exe", Direction = "Outgoing" }, lockedDown: false), "Windows connections must not be answered as WSL questions");

string curl = OpenSnitchProtocol.RuleName("/usr/bin/curl");
Check(curl.StartsWith("mfw-usr-bin-curl-", StringComparison.Ordinal), "a rule name must stay readable");
Check(curl == OpenSnitchProtocol.RuleName("/usr/bin/curl"), "a rule name must be stable for the same program");
Check(OpenSnitchProtocol.RuleName("/opt/App/run") != OpenSnitchProtocol.RuleName("/opt/app/run"), "programs differing by case must get different rules");
Check(OpenSnitchProtocol.RuleName("/opt/" + new string('a', 400)).Length <= 250, "a rule name must fit in a file name");
Check(OpenSnitchProtocol.RuleName("/usr/bin/foo_bar") != OpenSnitchProtocol.RuleName("/usr/bin/foo-bar"), "programs differing by punctuation must get different rules");

foreach (var (version, nameTag, changeRule) in new[] { ("1.5.8", (byte)0x0A, (byte)7), ("1.6.9", (byte)0x12, (byte)10) })
{
    var protocol = OpenSnitchProtocol.ForVersion(version);
    var written = new WslRule(curl, true, "deny", "always", "simple", "process.path", "/usr/bin/curl");
    byte[] rule = protocol.WriteRule(written);
    Check(rule[0] == nameTag, "the rule name must use the field number of its version");
    Check(protocol.ReadRule(rule) == written, "a rule must survive a write and read round trip");
    Check(protocol.ReadRule(protocol.WriteRule(written with { Enabled = false })).Enabled == false, "a disabled rule must stay disabled");

    Check(protocol.ReadRule(protocol.WriteRule(OpenSnitchProtocol.ProgramRule("/usr/bin/curl", "allow", "always"))).Sensitive, "a program rule must match the exact case of its path");
    Check(!protocol.ReadRule([.. rule, .. Number(version == "1.5.8" ? 3 : 5, 1)]).Editable, "a rule with precedence must not be rewritten without it");
    Check(!protocol.ReadRule(protocol.WriteRule(written with { OperatorType = "list" })).Editable, "a rule with several conditions must not be rewritten");
    if (version != "1.5.8") Check(protocol.ReadRule([.. Number(1, 1_700_000_000), .. rule]).Editable, "a creation date must not prevent a change");

    // ui.proto ClientConfig sent on Subscribe: rules are repeated field 7, next to fields the bridge ignores.
    var other = written with { Name = "user-rule", Action = "allow", Duration = "until restart" };
    byte[] config = [.. Number(1, 42), .. Text(2, "node"), .. Bytes(7, rule), .. Bytes(7, protocol.WriteRule(other))];
    Check(protocol.ReadClientConfigRules(config).SequenceEqual([written, other]), "every rule of a Subscribe message must be read");

    // ui.proto Notification: id=1, type=4 (CHANGE_RULE is 7 in OpenSnitch 1.5 and 10 in 1.6, DELETE_RULE 6 and 9), rules=6.
    byte[] notification = protocol.WriteNotification(300, delete: false, written);
    Check(notification.AsSpan(0, 5).SequenceEqual(new byte[] { 0x08, 0xAC, 0x02, 0x20, changeRule }), "a notification must start with its id and the CHANGE_RULE type");
    Check(protocol.WriteNotification(300, delete: true, written)[4] == changeRule - 1, "a delete must use the DELETE_RULE type");
    Check(Contains(notification, curl), "a notification must carry its rule");
}

Console.WriteLine(failures == 0 ? "WSL protocol checks passed." : $"{failures} WSL protocol check(s) failed.");
return failures == 0 ? 0 : 1;
