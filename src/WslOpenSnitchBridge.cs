using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace MinimalFirewall
{
    // Acts as the OpenSnitch UI for the opensnitchd daemon running inside one WSL distro.
    // opensnitchd dials a gRPC server on unix:///tmp/osui.sock. A small Python
    // script (needs python3-grpcio) serves that socket inside WSL and relays the raw protobuf
    // bytes over wsl.exe stdio, so nothing listens on a Windows port.
    public sealed class WslOpenSnitchBridge : IDisposable
    {
        private const string BridgeScript = """
import base64, json, os, queue, socket, sys, threading
# ERROR codes are explained to the user by WslSetupStep, in the order they have to be fixed.
if not os.path.isdir('/run/systemd/system'):
    print('ERROR systemd', flush=True)
    sys.exit(1)
try:
    import grpc
    from concurrent import futures
except ImportError:
    print('ERROR packages', flush=True)
    sys.exit(1)
if not os.path.exists('/usr/bin/opensnitchd'):
    print('ERROR packages', flush=True)
    sys.exit(1)
# OpenSnitchProtocol knows the ui.proto messages of these versions only.
version = os.popen('opensnitchd -version 2>&1').read().strip()
if not version.startswith(('1.5.', '1.6.')):
    print('ERROR version %s' % version, flush=True)
    sys.exit(1)
# The default distro may keep the stock 1.5 service on queue 0, but not the queue of another distro.
# Other distros need their own queue, and the eBPF monitor of 1.6 reports process ids of the whole virtual
# machine, which name other programs in the distro.
queue_number, is_default = sys.argv[1:3]
start = os.popen('systemctl show -p ExecStart opensnitch').read().split()
if is_default != '1' or not version.startswith('1.5.') or '-queue-num' in start:
    if not os.path.exists('/usr/sbin/iptables'):
        print('ERROR packages', flush=True)
        sys.exit(1)
    if '-queue-num' not in start or start[start.index('-queue-num') + 1] != queue_number:
        print('ERROR queue', flush=True)
        sys.exit(1)
    # With nftables or eBPF the daemon also asks about programs of other distros, under this distro's name.
    with open('/etc/opensnitchd/default-config.json') as f:
        config = json.load(f)
    if config.get('Firewall') == 'nftables' or config.get('ProcMonitorMethod') == 'ebpf':
        print('ERROR queue', flush=True)
        sys.exit(1)
if os.system('systemctl is-active --quiet opensnitch') != 0:
    print('ERROR service', flush=True)
    sys.exit(1)
SOCK = '/tmp/osui.sock'
lock = threading.RLock()
waiting = {}
seq = [0]

def out(line):
    with lock:
        sys.stdout.write(line + '\n')
        sys.stdout.flush()

def ping(req, ctx):
    # PingReply only carries the request id (field 1), which leads PingRequest.
    if req[:1] != b'\x08':
        return b''
    i = 1
    while req[i] & 0x80:
        i += 1
    return req[:i + 1]

def ask(req, ctx):
    ev = threading.Event()
    with lock:
        seq[0] += 1
        rid = seq[0]
        waiting[rid] = [ev, None]
    out('ASK %d %s' % (rid, base64.b64encode(req).decode()))
    ev.wait(110)
    with lock:
        rule = waiting.pop(rid)[1]
    if rule is None:
        ctx.abort(grpc.StatusCode.DEADLINE_EXCEEDED, 'no decision')
    return rule

def subscribe(req, ctx):
    # The daemon's ClientConfig lists every rule it holds.
    out('RULES ' + base64.b64encode(req).decode())
    return req

streams = []

def notifications(requests, ctx):
    # Rule changes from Minimal Firewall are pushed to the daemon on this stream.
    q = queue.Queue()
    def track(change):
        with lock:
            change(q)
            # Without a stream a rule change cannot reach the daemon.
            out('STREAMS %d' % len(streams))
    track(streams.append)
    def drain():
        # Iterating raises when the daemon disconnects abruptly; the handler must still end.
        try:
            for _ in requests:
                pass
        except Exception:
            pass
        finally:
            q.put(None)
    threading.Thread(target=drain, daemon=True).start()
    try:
        while True:
            item = q.get()
            if item is None:
                return
            yield item
    finally:
        track(streams.remove)

def addr(text):
    # /proc/net addresses are hex, little-endian per 32-bit word.
    host, port = text.split(':')
    raw = bytes.fromhex(host)
    raw = b''.join(raw[i:i + 4][::-1] for i in range(0, len(raw), 4))
    return socket.inet_ntop(socket.AF_INET if len(raw) == 4 else socket.AF_INET6, raw), int(port, 16)

def connections():
    # Runs as root, so every process's sockets are visible; TIME_WAIT sockets have no owner.
    owners = {}
    for pid in os.listdir('/proc'):
        if not pid.isdigit():
            continue
        try:
            exe = os.readlink('/proc/%s/exe' % pid)
            fds = os.listdir('/proc/%s/fd' % pid)
        except OSError:
            continue
        for fd in fds:
            try:
                link = os.readlink('/proc/%s/fd/%s' % (pid, fd))
            except OSError:
                continue
            if link.startswith('socket:['):
                owners[link[8:-1]] = (int(pid), exe)
    rows = []
    for proto in ('tcp', 'tcp6', 'udp', 'udp6'):
        try:
            with open('/proc/net/' + proto) as f:
                lines = f.read().splitlines()[1:]
        except OSError:
            continue
        for line in lines:
            c = line.split()
            local_ip, local_port = addr(c[1])
            remote_ip, remote_port = addr(c[2])
            pid, exe = owners.get(c[9], (0, ''))
            rows.append([proto, local_ip, local_port, remote_ip, remote_port, int(c[3], 16), pid, int(c[7]), exe, c[9] != "0"])
    return rows

def reader():
    for line in sys.stdin:
        parts = line.split()
        if len(parts) == 3 and parts[0] == 'REPLY':
            with lock:
                entry = waiting.get(int(parts[1]))
                if entry:
                    entry[1] = base64.b64decode(parts[2])
                    entry[0].set()
        elif len(parts) == 2 and parts[0] == 'CONNS':
            out('CONNS %s %s' % (parts[1], base64.b64encode(json.dumps(connections()).encode()).decode()))
        elif len(parts) == 2 and parts[0] == 'NOTIFY':
            with lock:
                for q in streams:
                    q.put(base64.b64decode(parts[1]))
    os._exit(0)

handlers = grpc.method_handlers_generic_handler('protocol.UI', {
    'Ping': grpc.unary_unary_rpc_method_handler(ping),
    'AskRule': grpc.unary_unary_rpc_method_handler(ask),
    'Subscribe': grpc.unary_unary_rpc_method_handler(subscribe),
    'Notifications': grpc.stream_stream_rpc_method_handler(notifications),
})
server = grpc.server(futures.ThreadPoolExecutor(max_workers=16), handlers=(handlers,))
if os.path.exists(SOCK):
    os.unlink(SOCK)
server.add_insecure_port('unix://' + SOCK)
out('HELLO ' + version)
server.start()
reader()
""";

        // The daemon gives up on a question after 120 s; older entries are stale.
        private static readonly TimeSpan AskLifetime = TimeSpan.FromSeconds(115);
        // The script stops waiting for a decision after this (ev.wait(110)); a later answer reaches nobody.
        private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(110);

        private readonly Action<string> _log;
        private readonly Lock _lock = new();
        private readonly Dictionary<string, (List<long> Ids, DateTime Created)> _waiting = [];
        private Process? _process;
        private readonly string _distro;
        private readonly bool _isDefault;
        private OpenSnitchProtocol _protocol = OpenSnitchProtocol.V15;

        // Persistent daemon rules by name, shown in the Rules tab.
        private Dictionary<string, WslRule> _rules = [];
        private ulong _notificationId;
        private volatile bool _daemonListening;

        public event Action<PendingConnectionViewModel>? ConnectionAsked;

        // Raised (on any thread) when the persistent rule list changed.
        public event Action? RulesChanged;

        public string Distro => _distro;

        public string ToWindowsPath(string linuxPath) => ToWindowsPath(_distro, linuxPath);

        // opensnitchd sends the bare process name when it cannot read the executable path. This folder keeps such a
        // name apart from a program at the root of the distro, so that ToLinuxPath can restore it.
        public const string UnknownFolder = "(unknown path)";

        public static string ToWindowsPath(string distro, string linuxPath) =>
            $@"\\wsl.localhost\{distro}{(linuxPath.StartsWith('/') ? "" : $@"\{UnknownFolder}\")}{linuxPath.Replace('/', '\\')}";

        // The distro of a \\wsl.localhost\<distro>\... path; null for other paths.
        public static string? DistroOf(string windowsPath) =>
            windowsPath.StartsWith(@"\\wsl.localhost\", StringComparison.OrdinalIgnoreCase) ? windowsPath.Split('\\')[3] : null;

        public List<WslRule> GetRules()
        {
            lock (_lock) return [.. _rules.Values];
        }

        private readonly Dictionary<long, TaskCompletionSource<List<WslConnection>>> _connectionRequests = [];
        private long _connectionRequestId;

        // Sockets inside the distro (read from /proc/net), or an empty list if the bridge does not answer.
        public async Task<List<WslConnection>> GetConnectionsAsync(CancellationToken token)
        {
            if (_process == null) return [];

            long id = Interlocked.Increment(ref _connectionRequestId);
            var request = new TaskCompletionSource<List<WslConnection>>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock) _connectionRequests[id] = request;
            try
            {
                if (!Send($"CONNS {id}")) return [];
                return await request.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            }
            catch (TimeoutException)
            {
                return [];
            }
            finally
            {
                lock (_lock) _connectionRequests.Remove(id);
            }
        }

        // The distros share one network, so each lists every socket but names only its own processes. A socket is
        // kept once, from the distro that owns it, or from the first one when no distro does.
        public static List<(string Distro, WslConnection Connection)> MergeConnections(IEnumerable<(string Distro, List<WslConnection> Connections)> distros)
        {
            static (string, IPAddress, int, IPAddress, int) Key(WslConnection c) => (c.Protocol, c.LocalAddress, c.LocalPort, c.RemoteAddress, c.RemotePort);
            var all = distros.SelectMany(d => d.Connections.Select(c => (d.Distro, Connection: c))).ToList();
            var owned = all.Where(x => x.Connection.ProcessPath.Length > 0).ToList();
            var ownedKeys = owned.Select(x => Key(x.Connection)).ToHashSet();
            return [.. owned, .. all.Where(x => !ownedKeys.Contains(Key(x.Connection))).DistinctBy(x => Key(x.Connection))];
        }

        // Linux TCP states (include/net/tcp_states.h) to the MIB_TCP_STATE values the Live Connections tab shows.
        public static uint ToWindowsTcpState(int linuxState) => linuxState switch
        {
            1 => 5, 2 => 3, 3 => 4, 4 => 6, 5 => 7, 6 => 11, 7 => 1, 8 => 8, 9 => 10, 10 => 2, 11 => 9, _ => 0,
        };

        private static List<WslConnection> ParseConnections(byte[] json)
        {
            using var document = JsonDocument.Parse(json);
            return [.. document.RootElement.EnumerateArray().Select(row => new WslConnection(
                row[0].GetString() ?? "",
                IPAddress.Parse(row[1].GetString() ?? "0.0.0.0"), row[2].GetInt32(),
                IPAddress.Parse(row[3].GetString() ?? "0.0.0.0"), row[4].GetInt32(),
                row[5].GetInt32(), row[6].GetUInt32(), row[7].GetUInt32(), row[8].GetString() ?? "", row[9].GetBoolean()))];
        }

        // Rule changes are applied to the list only once they reached the bridge, so the views never show
        // a change that opensnitchd did not receive. False when opensnitchd is not connected or the rule has
        // settings that would be lost.
        public bool SetAction(string ruleName, bool allow)
        {
            WslRule? rule;
            lock (_lock)
            {
                if (!_rules.TryGetValue(ruleName, out rule) || !rule.Editable) return false;
            }
            return Save(rule with { Action = allow ? "allow" : "deny" });
        }

        // Converts \\wsl.localhost\<distro>\usr\bin\curl back to /usr/bin/curl; null for other paths.
        public string? ToLinuxPath(string windowsPath)
        {
            string prefix = $@"\\wsl.localhost\{_distro}\";
            if (!windowsPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            string path = windowsPath[prefix.Length..].Replace('\\', '/');
            return path.StartsWith(UnknownFolder + "/", StringComparison.Ordinal) ? path[(UnknownFolder.Length + 1)..] : "/" + path;
        }

        // Allows or blocks a program, reusing its existing process.path rule if there is one.
        // False when the change did not reach the bridge.
        public bool SetProgramAction(string linuxPath, bool allow)
        {
            WslRule rule;
            lock (_lock)
            {
                var existing = _rules.Values.FirstOrDefault(r => r.Editable && r.OperatorType == "simple" && r.Operand == "process.path" && r.Data == linuxPath);
                rule = (existing ?? OpenSnitchProtocol.ProgramRule(linuxPath, "", "always"))
                    with { Action = allow ? "allow" : "deny", Enabled = true, Sensitive = true };
            }
            return Save(rule);
        }

        public bool Delete(string ruleName)
        {
            WslRule? rule;
            lock (_lock)
            {
                if (!_rules.TryGetValue(ruleName, out rule)) return false;
            }
            if (!Notify(rule, delete: true)) return false;
            lock (_lock) _rules.Remove(ruleName);
            RulesChanged?.Invoke();
            return true;
        }

        // Adds or replaces a persistent rule in opensnitchd and in the list.
        private bool Save(WslRule rule)
        {
            if (!Notify(rule, delete: false)) return false;
            lock (_lock) _rules[rule.Name] = rule;
            RulesChanged?.Invoke();
            return true;
        }

        private bool Notify(WslRule rule, bool delete)
        {
            if (!_daemonListening) return false;
            _log($"[WSL] {(delete ? "delete" : "change")} rule {rule.Name}");
            byte[] message = _protocol.WriteNotification(Interlocked.Increment(ref _notificationId), delete, rule);
            return Send($"NOTIFY {Convert.ToBase64String(message)}");
        }

        private bool Send(params string[] lines)
        {
            try
            {
                var input = _process?.StandardInput;
                if (input == null) return false;
                lock (_lock)
                {
                    foreach (string line in lines) input.WriteLine(line);
                    input.Flush();
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                _log($"[WSL] Could not send to the bridge: {ex.Message}");
                return false;
            }
        }

        // Raised with the next thing to do when a prerequisite is missing.
        public event Action<WslSetupStep>? Failed;

        // Raised when the bridge passed every prerequisite check.
        public event Action? Connected;

        public WslOpenSnitchBridge(Action<string> log, string distro, bool isDefault)
        {
            _log = message => log(message.Replace("[WSL]", $"[WSL {distro}]"));
            _distro = distro;
            _isDefault = isDefault;
        }

        public bool IsRunning => _process != null;

        public void Start()
        {
            if (_process != null) return;

            string code = Convert.ToBase64String(Encoding.UTF8.GetBytes(BridgeScript));
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // Root so /proc/<pid>/fd of every user's process can be read for Live Connections.
            // Minimal Firewall runs as administrator, which can already run wsl.exe -u root without a password.
            foreach (var arg in new[] { "-d", _distro, "-u", "root", "-e", "python3", "-u", "-c", $"import base64;exec(base64.b64decode('{code}'))",
                WslSetupStep.QueueNumber(_distro).ToString(), _isDefault ? "1" : "0" })
            {
                psi.ArgumentList.Add(arg);
            }

            try
            {
                _process = Process.Start(psi);
            }
            catch (Exception ex)
            {
                _log($"[WSL] Could not start wsl.exe: {ex.Message}");
                Failed?.Invoke(WslSetupStep.For("wsl.exe", _distro, ex.Message));
                return;
            }
            if (_process == null) return;

            var process = _process;
            process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) _log($"[WSL] {e.Data}"); };
            process.BeginErrorReadLine();
            Task.Run(() => ReadLoop(process));
        }

        public void Stop()
        {
            // Stop can run from the UI thread and from the reader when the bridge dies.
            var process = Interlocked.Exchange(ref _process, null);
            if (process == null) return;

            try
            {
                // Closing stdin makes the script exit; the daemon then applies its DefaultAction.
                process.StandardInput.Close();
                if (!process.WaitForExit(2000)) process.Kill(true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            process.Dispose();
            _daemonListening = false;
            lock (_lock)
            {
                _waiting.Clear();
                _rules = [];
            }
            RulesChanged?.Invoke();
        }

        public void Dispose() => Stop();

        private void ReadLoop(Process process)
        {
            bool started = false;
            WslSetupStep? problem = null;
            try
            {
                string? line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    // One bad line must not stop the loop: stdout would no longer be drained and every question would time out.
                    try
                    {
                        HandleLine(line, ref started, ref problem);
                    }
                    catch (Exception ex)
                    {
                        _log($"[WSL] Ignored bridge message: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                _log($"[WSL] Bridge stopped: {ex.Message}");
            }

            // The bridge ended without Stop() (wsl --shutdown, distro restart, python crash): release it so the
            // setting can start it again, and tell the user.
            if (ReferenceEquals(_process, process))
            {
                Stop();
                // Without python3 the script cannot even report an error.
                Failed?.Invoke(problem ?? WslSetupStep.For(started ? "stopped" : "packages", _distro));
            }
        }

        private void HandleLine(string line, ref bool started, ref WslSetupStep? problem)
        {
            var parts = line.Split(' ', 3);
            if (parts[0] == "HELLO" && parts.Length > 1)
            {
                started = true;
                _protocol = OpenSnitchProtocol.ForVersion(parts[1]);
                _log($"[WSL] Bridge listening for OpenSnitch {parts[1]}.");
                Connected?.Invoke();
            }
            else if (parts[0] == "ASK" && parts.Length == 3 && long.TryParse(parts[1], out long id))
            {
                OnAsk(id, Convert.FromBase64String(parts[2]));
            }
            else if (parts[0] == "CONNS" && parts.Length == 3 && long.TryParse(parts[1], out long requestId))
            {
                TaskCompletionSource<List<WslConnection>>? request;
                lock (_lock) _connectionRequests.TryGetValue(requestId, out request);
                request?.TrySetResult(ParseConnections(Convert.FromBase64String(parts[2])));
            }
            else if (parts[0] == "STREAMS" && parts.Length == 2)
            {
                _daemonListening = parts[1] != "0";
            }
            else if (parts[0] == "RULES" && parts.Length == 2)
            {
                // Temporary rules expire inside the daemon without notice, so only persistent ones are listed.
                var rules = new Dictionary<string, WslRule>();
                foreach (var rule in _protocol.ReadClientConfigRules(Convert.FromBase64String(parts[1])).Where(r => r.Duration == "always"))
                {
                    rules[rule.Name] = rule;
                }
                lock (_lock) _rules = rules;
                _log($"[WSL] {rules.Count} OpenSnitch rules loaded.");
                RulesChanged?.Invoke();
            }
            else if (parts[0] == "ERROR")
            {
                _log($"[WSL] {line}");
                problem = WslSetupStep.For(parts.ElementAtOrDefault(1) ?? "", _distro, parts.ElementAtOrDefault(2) ?? "");
            }
            else
            {
                _log($"[WSL] {line}");
            }
        }

        private void OnAsk(long id, byte[] connection)
        {
            var con = OpenSnitchProtocol.ReadConnection(connection);

            // The popup and dashboard keep one entry per path, so repeated questions
            // for the same program wait for that single decision.
            lock (_lock)
            {
                if (_waiting.TryGetValue(con.ProcessPath, out var entry) && DateTime.UtcNow - entry.Created < AskLifetime)
                {
                    entry.Ids.Add(id);
                    return;
                }
                _waiting[con.ProcessPath] = ([id], DateTime.UtcNow);
            }

            var pending = new PendingConnectionViewModel
            {
                AppPath = ToWindowsPath(con.ProcessPath),
                Direction = "Outgoing",
                Protocol = con.Protocol.StartsWith("tcp") ? "6" : con.Protocol.StartsWith("udp") ? "17" : con.Protocol,
                RemoteAddress = con.DstIp,
                RemotePort = con.DstPort.ToString(),
                ProcessId = con.ProcessId.ToString(),
                CommandLine = string.Join(' ', con.ProcessArgs),
                ProcessOwner = $"uid {con.UserId}",
            };
            pending.WslReply = (decision, duration) => Reply(con.ProcessPath, decision, duration);
            ConnectionAsked?.Invoke(pending);
        }

        private void Reply(string processPath, string decision, TimeSpan duration)
        {
            List<long> ids;
            DateTime created;
            lock (_lock)
            {
                if (!_waiting.Remove(processPath, out var entry)) return;
                (ids, created) = entry;
            }
            var (action, ruleDuration) = OpenSnitchProtocol.MapDecision(decision, duration);
            var rule = OpenSnitchProtocol.ProgramRule(processPath, action, ruleDuration);
            _log($"[WSL] {action} {ruleDuration} {processPath}");

            if (DateTime.UtcNow - created >= AnswerTimeout)
            {
                // The daemon already applied its default action; a permanent decision still goes through the
                // rule channel, anything shorter only applied to the connection that is gone.
                if (ruleDuration != "always" || !Save(rule))
                {
                    _log($"[WSL] Decision for {processPath} arrived after OpenSnitch stopped waiting; it was not applied.");
                }
                return;
            }

            bool saved = false;
            if (ruleDuration == "always")
            {
                // opensnitchd renames a second rule of the same name, so replace a disabled one and save only once.
                bool exists;
                lock (_lock) exists = _rules.ContainsKey(rule.Name);
                saved = exists && Save(rule);
            }
            string encoded = Convert.ToBase64String(_protocol.WriteRule(rule));
            string once = Convert.ToBase64String(_protocol.WriteRule(ruleDuration == "always" ? rule with { Duration = "once" } : rule));
            if (Send([.. ids.Select((id, i) => $"REPLY {id} {(i == 0 && !saved ? encoded : once)}")]) && ruleDuration == "always" && !saved)
            {
                lock (_lock) _rules[rule.Name] = rule;
                RulesChanged?.Invoke();
            }
        }
    }

    // A socket inside the WSL distro. ProcessPath is empty when no distro process owns it: without an inode the
    // socket is closing (TIME_WAIT); with one, WSL itself owns it outside the distro (DNS tunneling, time sync).
    public sealed record WslConnection(string Protocol, IPAddress LocalAddress, int LocalPort, IPAddress RemoteAddress, int RemotePort,
        int State, uint ProcessId, uint UserId, string ProcessPath, bool HasSocketInode);

    // A persistent opensnitch rule as the daemon reports it. Editable is false when it has settings this record
    // does not hold (several conditions, precedence, description...): writing it back would lose them.
    public sealed record WslRule(string Name, bool Enabled, string Action, string Duration, string OperatorType, string Operand, string Data,
        bool Sensitive = false, bool Editable = true);

    // Minimal protobuf codec for the opensnitch ui.proto messages the bridge needs. Connection is the same in 1.5
    // and 1.6; the Rule field numbers and the Action values used in Notification.type are not.
    public sealed record OpenSnitchProtocol(int NameField, int EnabledField, int ActionField, int DurationField, int OperatorField,
        int DeleteRuleAction, int ChangeRuleAction, int CreatedField)
    {
        public static readonly OpenSnitchProtocol V15 = new(1, 2, 4, 5, 6, 6, 7, 0);
        public static readonly OpenSnitchProtocol V16 = new(2, 4, 7, 8, 9, 9, 10, 1);

        public static OpenSnitchProtocol ForVersion(string version) =>
            version.StartsWith("1.5.", StringComparison.Ordinal) ? V15 : V16;

        public sealed record Connection(string Protocol, string DstIp, uint DstPort,
            uint UserId, uint ProcessId, string ProcessPath, List<string> ProcessArgs);

        public static Connection ReadConnection(byte[] data)
        {
            string protocol = "", dstIp = "", path = "";
            uint dstPort = 0, uid = 0, pid = 0;
            var args = new List<string>();
            foreach (var (field, value, bytes) in ReadFields(data))
            {
                switch (field)
                {
                    case 1: protocol = Text(bytes); break;
                    case 4: dstIp = Text(bytes); break;
                    case 6: dstPort = (uint)value; break;
                    case 7: uid = (uint)value; break;
                    case 8: pid = (uint)value; break;
                    case 9: path = Text(bytes); break;
                    case 11: args.Add(Text(bytes)); break;
                }
            }
            return new Connection(protocol, dstIp, dstPort, uid, pid, path, args);
        }

        // Reads the rules (field 7) of the ClientConfig sent by the daemon on Subscribe.
        public List<WslRule> ReadClientConfigRules(byte[] data) =>
            [.. ReadFields(data).Where(f => f.Field == 7 && f.Bytes != null).Select(f => ReadRule(f.Bytes!))];

        public WslRule ReadRule(byte[] data)
        {
            string name = "", action = "", duration = "", opType = "", operand = "", opData = "";
            bool enabled = false, sensitive = false, editable = true;
            foreach (var (field, value, bytes) in ReadFields(data))
            {
                if (field == NameField) name = Text(bytes);
                else if (field == EnabledField) enabled = value != 0;
                else if (field == ActionField) action = Text(bytes);
                else if (field == DurationField) duration = Text(bytes);
                else if (field == OperatorField)
                {
                    foreach (var (opField, opValue, opBytes) in ReadFields(bytes ?? []))
                    {
                        if (opField == 1) opType = Text(opBytes);
                        else if (opField == 2) operand = Text(opBytes);
                        else if (opField == 3) opData = Text(opBytes);
                        else if (opField == 4) sensitive = opValue != 0;
                        else editable = false;
                    }
                }
                else if (field != CreatedField && (value != 0 || bytes?.Length > 0)) editable = false;
            }
            return new WslRule(name, enabled, action, duration, opType, operand, opData, sensitive, editable && opType != "list");
        }

        // Maps a Minimal Firewall decision to an opensnitch rule action and duration.
        public static (string Action, string Duration) MapDecision(string decision, TimeSpan duration) => decision switch
        {
            "Allow" => ("allow", "always"),
            "Block" => ("deny", "always"),
            "TemporaryAllow" => ("allow", duration > TimeSpan.Zero ? $"{(long)duration.TotalSeconds}s" : "until restart"),
            // Wildcard matches: valid for this connection only, so editing or deleting the wildcard takes effect.
            "AllowOnce" => ("allow", "once"),
            "BlockOnce" => ("deny", "once"),
            _ => ("deny", "once"),
        };

        // Sensitive, because Linux paths that differ only by case are different programs.
        public static WslRule ProgramRule(string processPath, string action, string duration) =>
            new(RuleName(processPath), true, action, duration, "simple", "process.path", processPath, Sensitive: true);

        // One rule per program: a later decision replaces the earlier one. The readable part maps case and
        // punctuation together (/opt/App/run and /opt/app/run), so a hash of the exact path keeps names unique.
        // opensnitchd uses the name as a file name, which Linux limits to 255 bytes.
        public static string RuleName(string processPath)
        {
            string readable = new string(processPath.ToLowerInvariant()
                .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(processPath)))[..8];
            return $"mfw-{readable[..Math.Min(readable.Length, 200)]}-{hash.ToLowerInvariant()}";
        }

        public byte[] WriteRule(WslRule rule)
        {
            var op = new List<byte>();
            WriteString(op, 1, rule.OperatorType);
            WriteString(op, 2, rule.Operand);
            WriteString(op, 3, rule.Data);
            if (rule.Sensitive)
            {
                op.Add(4 << 3);
                op.Add(1);
            }

            var buffer = new List<byte>();
            WriteString(buffer, NameField, rule.Name);
            if (rule.Enabled)
            {
                buffer.Add((byte)(EnabledField << 3));
                buffer.Add(1);
            }
            WriteString(buffer, ActionField, rule.Action);
            WriteString(buffer, DurationField, rule.Duration);
            WriteBytes(buffer, OperatorField, op);
            return [.. buffer];
        }

        public byte[] WriteNotification(ulong id, bool delete, WslRule rule)
        {
            var buffer = new List<byte>();
            WriteVarint(buffer, 1 << 3);
            WriteVarint(buffer, id);
            WriteVarint(buffer, 4 << 3);
            WriteVarint(buffer, (ulong)(delete ? DeleteRuleAction : ChangeRuleAction));
            WriteBytes(buffer, 6, WriteRule(rule));
            return [.. buffer];
        }

        private static List<(int Field, ulong Value, byte[]? Bytes)> ReadFields(byte[] data)
        {
            var fields = new List<(int, ulong, byte[]?)>();
            int pos = 0;
            while (pos < data.Length)
            {
                ulong tag = ReadVarint(data, ref pos);
                int field = (int)(tag >> 3);
                switch ((int)(tag & 7))
                {
                    case 0:
                        fields.Add((field, ReadVarint(data, ref pos), null));
                        break;
                    case 2:
                        int length = (int)ReadVarint(data, ref pos);
                        fields.Add((field, 0, data[pos..(pos + length)]));
                        pos += length;
                        break;
                    case 1: pos += 8; break;
                    case 5: pos += 4; break;
                    default: throw new FormatException($"Unsupported wire type in field {field}.");
                }
            }
            return fields;
        }

        private static string Text(byte[]? bytes) => bytes == null ? "" : Encoding.UTF8.GetString(bytes);

        private static ulong ReadVarint(byte[] data, ref int pos)
        {
            ulong result = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = data[pos++];
                result |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80) return result;
            }
        }

        private static void WriteVarint(List<byte> buffer, ulong value)
        {
            while (value >= 0x80)
            {
                buffer.Add((byte)(value | 0x80));
                value >>= 7;
            }
            buffer.Add((byte)value);
        }

        private static void WriteString(List<byte> buffer, int field, string value) =>
            WriteBytes(buffer, field, Encoding.UTF8.GetBytes(value));

        private static void WriteBytes(List<byte> buffer, int field, IReadOnlyCollection<byte> value)
        {
            WriteVarint(buffer, (ulong)(field << 3 | 2));
            WriteVarint(buffer, (ulong)value.Count);
            buffer.AddRange(value);
        }
    }
}
