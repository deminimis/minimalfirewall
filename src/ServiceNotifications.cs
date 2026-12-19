using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace MinimalFirewall;

internal sealed class ServiceNotifications
{
    internal const int Capacity = 128;
    internal const int PendingByteBudget = 512 * 1024;
    private readonly object _gate = new();
    private readonly List<PendingConnectionViewModel> _pending = [];
    private readonly Dictionary<int, (PipePeer Peer, Channel<byte> Updates)> _subscribers = [];
    private readonly Dictionary<(int SessionId, string UserSid), int> _dropped = [];
    private int _unassignedDropped;
    private long _revision;
    internal event Action<PendingConnectionViewModel>? Evicted;
    internal event Action<PendingConnectionViewModel>? Released;

    internal static (int SessionId, string UserSid) LocateProcess(string value, DateTime observedAt)
    {
        try
        {
            int pid = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? int.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : int.Parse(value, CultureInfo.InvariantCulture);
            using var handle = OpenProcess(0x1000, false, pid);
            if (handle.IsInvalid || !GetProcessTimes(handle, out var created, out _, out _, out _)) return (0, "");
            long createdAt = ((long)created.dwHighDateTime << 32) | (uint)created.dwLowDateTime;
            if (DateTime.FromFileTimeUtc(createdAt) > observedAt.ToUniversalTime()) return (0, "");
            if (!OpenProcessToken(handle, 0x0008, out var token)) return (0, "");
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                if (!GetTokenInformation(token, 12, out int sessionId, sizeof(int), out _) || sessionId < 0) return (0, "");
                return (sessionId, identity.User?.Value ?? "");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception
            or FormatException or OverflowException or UnauthorizedAccessException) { return (0, ""); }
    }

    internal void Add(PendingConnectionViewModel pending)
    {
        PendingConnectionViewModel? evicted = null;
        lock (_gate)
        {
            if (_pending.Any(p => p.ServiceEventId == pending.ServiceEventId)) return;
            if (_pending.Count == Capacity)
            {
                evicted = _pending[0];
                _pending.RemoveAt(0);
                RecordDrop(evicted);
            }
            // Bound native event strings before storing or broadcasting a snapshot.
            pending.CommandLine = pending.CommandLine.Length > 1024 ? pending.CommandLine[..1024] : pending.CommandLine;
            _pending.Add(pending);
            AssignSystemEvents();
            Signal();
        }
        if (evicted != null) Evicted?.Invoke(evicted);
    }

    private void AssignSystemEvents()
    {
        uint console = WTSGetActiveConsoleSessionId();
        PipePeer? admin = _subscribers.Values.Select(s => s.Peer).Where(p => p.IsAdministratorAccount)
            .OrderByDescending(p => p.SessionId == console).ThenBy(p => p.SessionId).FirstOrDefault();
        if (admin == null) return;
        foreach (var pending in _pending.Where(p => p.TargetSessionId == 0))
        {
            pending.TargetSessionId = admin.SessionId;
            pending.TargetUserSid = admin.UserSid;
        }
        if (_unassignedDropped != 0)
        {
            AddDroppedCount(admin.SessionId, admin.UserSid, _unassignedDropped);
            _unassignedDropped = 0;
        }
    }

    internal static bool CanRead(PendingConnectionViewModel pending, PipePeer peer) =>
        pending.TargetSessionId == peer.SessionId &&
        (pending.TargetUserSid == peer.UserSid || peer.IsAdministratorAccount);

    internal PendingConnectionViewModel Get(Guid id, PipePeer peer)
    {
        lock (_gate)
        {
            var pending = _pending.FirstOrDefault(p => p.ServiceEventId == id);
            if (pending == null || !CanRead(pending, peer))
                throw new UnauthorizedAccessException("This pending connection does not belong to the requesting session.");
            return pending;
        }
    }

    internal (List<PendingConnectionViewModel> Pending, int Dropped, long Revision) Snapshot(PipePeer peer)
    {
        var visible = new List<PendingConnectionViewModel>();
        var evicted = new List<PendingConnectionViewModel>();
        int dropped;
        long revision;
        lock (_gate)
        {
            int bytes = 2; // JSON array brackets; each entry also reserves its separator.
            foreach (var pending in _pending.Where(p => CanRead(p, peer)).Reverse())
            {
                int size = JsonSerializer.SerializeToUtf8Bytes(pending).Length + 1;
                if (size > PendingByteBudget - bytes)
                    evicted.Add(pending);
                else { visible.Add(pending); bytes += size; }
            }
            foreach (var pending in evicted)
            {
                _pending.Remove(pending);
                RecordDrop(pending);
            }
            if (evicted.Count != 0) Signal();
            visible.Reverse();
            dropped = (int)Math.Min(int.MaxValue, _dropped.Where(p => p.Key.SessionId == peer.SessionId
                && (p.Key.UserSid == peer.UserSid || peer.IsAdministratorAccount)).Sum(p => (long)p.Value));
            revision = _revision;
        }
        foreach (var pending in evicted) Evicted?.Invoke(pending);
        return (visible, dropped, revision);
    }

    private void RecordDrop(PendingConnectionViewModel pending)
    {
        if (pending.TargetSessionId == 0)
            _unassignedDropped = (int)Math.Min(int.MaxValue, (long)_unassignedDropped + 1);
        else
        {
            AddDroppedCount(pending.TargetSessionId, pending.TargetUserSid, 1);
        }
    }

    private void AddDroppedCount(int sessionId, string userSid, int count)
    {
        var key = (sessionId, userSid);
        // Keep metadata bounded across long-lived services and repeated user logons.
        if (!_dropped.ContainsKey(key) && _dropped.Count >= 256)
        {
            var inactive = _dropped.Keys.FirstOrDefault(k => !_subscribers.ContainsKey(k.SessionId)
                && !_pending.Any(p => p.TargetSessionId == k.SessionId && p.TargetUserSid == k.UserSid));
            _dropped.Remove(inactive.UserSid != null ? inactive : _dropped.Keys.First());
        }
        _dropped[key] = (int)Math.Min(int.MaxValue, (long)_dropped.GetValueOrDefault(key) + count);
    }

    internal void Resolve(PendingConnectionViewModel pending, bool allMatching)
    {
        List<PendingConnectionViewModel> released;
        lock (_gate)
        {
            released = _pending.Where(p => p.ServiceEventId == pending.ServiceEventId || (allMatching &&
                p.AppPath.Equals(pending.AppPath, StringComparison.OrdinalIgnoreCase) && p.Direction == pending.Direction)).ToList();
            _pending.RemoveAll(p => p.ServiceEventId == pending.ServiceEventId || (allMatching &&
                p.AppPath.Equals(pending.AppPath, StringComparison.OrdinalIgnoreCase) && p.Direction == pending.Direction));
            Signal();
        }
        foreach (var item in released) Released?.Invoke(item);
    }

    internal ChannelReader<byte> Subscribe(PipePeer peer)
    {
        lock (_gate)
        {
            if (_subscribers.ContainsKey(peer.SessionId)) throw new InvalidOperationException("A UI is already connected in this session.");
            var updates = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
            _subscribers.Add(peer.SessionId, (peer, updates));
            AssignSystemEvents();
            Signal();
            return updates.Reader;
        }
    }

    internal void Unsubscribe(PipePeer peer)
    {
        lock (_gate)
        {
            if (_subscribers.Remove(peer.SessionId, out var subscription)) subscription.Updates.Writer.TryComplete();
        }
    }

    internal void Publish() { lock (_gate) Signal(); }
    private void Signal()
    {
        _revision++;
        foreach (var subscriber in _subscribers.Values) subscriber.Updates.Writer.TryWrite(0);
    }
    internal void Clear() { lock (_gate) { _pending.Clear(); Signal(); } }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process,
        out System.Runtime.InteropServices.ComTypes.FILETIME created,
        out System.Runtime.InteropServices.ComTypes.FILETIME exited,
        out System.Runtime.InteropServices.ComTypes.FILETIME kernel,
        out System.Runtime.InteropServices.ComTypes.FILETIME user);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        out int value, int informationLength, out int returnLength);
}
