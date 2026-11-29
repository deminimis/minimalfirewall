using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace MinimalFirewall;

internal sealed class ServiceWildcardMonitor : IDisposable
{
    private readonly Func<string, WildcardRule?> _match;
    private readonly Action<string, WildcardRule> _apply;
    private readonly Action<Exception> _onError;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<int> _pending = Channel.CreateBounded<int>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly object _cacheGate = new();
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _paths = new();
    private ManagementEventWatcher? _watcher;
    private Task? _worker;
    private int _rescan;
    private int _disposed;
    private long _generation;

    internal ServiceWildcardMonitor(Func<string, WildcardRule?> match,
        Action<string, WildcardRule> apply, Action<Exception> onError)
    {
        _match = match;
        _apply = apply;
        _onError = onError;
    }

    internal void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_worker != null) return;
        var watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace"));
        _watcher = watcher;
        watcher.EventArrived += ProcessStarted;
        CancellationToken stop = _stop.Token;
        _worker = Task.Run(() => RunAsync(stop));
        try { watcher.Start(); Refresh(); }
        catch { Dispose(); throw; }
    }

    internal void Refresh()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_cacheGate) { _generation++; _seen.Clear(); _paths.Clear(); }
        Interlocked.Exchange(ref _rescan, 1);
        _pending.Writer.TryWrite(0); // Wake an idle consumer; a full channel already wakes it.
    }

    internal void ApplyPath(string path)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(path)) return;
        long generation;
        lock (_cacheGate)
        {
            if (_seen.Contains(path)) return;
            generation = _generation;
        }
        try
        {
            WildcardRule? rule = _match(path);
            if (rule != null) _apply(path, rule);
            lock (_cacheGate)
            {
                if (generation != _generation || !_seen.Add(path)) return;
                _paths.Enqueue(path);
                if (_paths.Count > 2048) _seen.Remove(_paths.Dequeue());
            }
        }
        catch (Exception ex) { Report(ex); }
    }

    private void ProcessStarted(object sender, EventArrivedEventArgs args)
    {
        try
        {
            using var item = args.NewEvent;
            int processId = Convert.ToInt32(item["ProcessID"]);
            if (processId > 0 && !_pending.Writer.TryWrite(processId)
                && Interlocked.Exchange(ref _rescan, 1) == 0)
                Report(new InvalidOperationException("The process-start queue is full; current processes will be rescanned."));
        }
        catch (Exception ex) { Report(ex); }
    }

    private async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (await _pending.Reader.WaitToReadAsync(stop).ConfigureAwait(false))
            {
                int batch = 0;
                while (batch++ < 256 && _pending.Reader.TryRead(out int processId))
                {
                    stop.ThrowIfCancellationRequested();
                    if (processId > 0) ApplyProcess(processId);
                }
                if (Interlocked.Exchange(ref _rescan, 0) != 0)
                {
                    try { ScanCurrentProcesses(stop); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                    catch (Exception ex) { Report(ex); }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex); }
    }

    private void ScanCurrentProcesses(CancellationToken stop)
    {
        Process[] processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                stop.ThrowIfCancellationRequested();
                ApplyProcess(process.Id);
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private void ApplyProcess(int processId)
    {
        using var process = OpenProcess(0x1000, false, processId);
        if (process.IsInvalid) return; // Exited or protected processes are expected.
        var path = new StringBuilder(32768);
        int length = path.Capacity;
        if (QueryFullProcessImageName(process, 0, path, ref length)) ApplyPath(path.ToString());
    }

    private void Report(Exception error)
    {
        try { _onError(error); }
        catch (Exception) { Trace.TraceError(error.ToString()); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _pending.Writer.TryComplete();
        var watcher = _watcher;
        if (watcher != null)
        {
            watcher.EventArrived -= ProcessStarted;
            var stopped = Task.Run(() =>
            {
                try { watcher.Stop(); }
                catch (Exception ex) { Report(ex); }
                finally { watcher.Dispose(); }
            });
            if (!stopped.Wait(TimeSpan.FromSeconds(2)))
                Report(new TimeoutException("Stopping the process-start watcher exceeded two seconds."));
        }
        if (_worker != null && !_worker.Wait(TimeSpan.FromSeconds(2)))
            Report(new TimeoutException("Draining the process-start monitor exceeded two seconds."));
        _stop.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        StringBuilder path, ref int length);
}
