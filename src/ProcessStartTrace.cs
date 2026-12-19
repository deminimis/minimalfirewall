using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MinimalFirewall;

// Reports process starts from the Windows kernel provider through a private real-time ETW session.
// WMI (Win32_ProcessStartTrace) reports them about 1.5 seconds late, after short programs have exited.
internal sealed unsafe class ProcessStartTrace : IDisposable
{
    private const string SessionName = "MinimalFirewall-ProcessStart";
    private const ulong ProcessKeyword = 0x10;
    private const ushort ProcessStartEvent = 1;
    private const int PropertiesSize = 120;
    private const int LogFileSize = 448;
    private const uint StopSession = 1;
    private const int SessionNotFound = 4201;
    private static readonly Guid KernelProcessProvider = new("22FB2CD6-0E7B-422B-A0C7-2FAD1FD0E716");

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallback(byte* record);

    private readonly Action<int> _started;
    private readonly Action<Exception> _onError;
    private readonly EventRecordCallback _callback; // Windows holds a pointer to it while the trace is open.
    private ulong _trace = ulong.MaxValue;
    private Thread? _reader;
    private volatile bool _stopping;

    internal ProcessStartTrace(Action<int> started, Action<Exception> onError)
    {
        _started = started;
        _onError = onError;
        _callback = OnEvent;
    }

    internal void Start()
    {
        // A session outlives the process that created it, so a crash can leave one behind.
        ThrowUnless(StopTrace(), SessionNotFound);

        byte* properties = stackalloc byte[BufferSize];
        InitializeProperties(properties);
        ThrowUnless(StartTrace(out ulong session, SessionName, properties));
        try
        {
            ThrowUnless(EnableTraceEx2(session, KernelProcessProvider, 1, 4, ProcessKeyword, 0, 0, IntPtr.Zero));
            fixed (char* name = SessionName)
            {
                byte* logFile = stackalloc byte[LogFileSize]; // EVENT_TRACE_LOGFILEW, x64
                new Span<byte>(logFile, LogFileSize).Clear();
                *(char**)(logFile + 8) = name;
                *(uint*)(logFile + 28) = 0x10000100; // PROCESS_TRACE_MODE_EVENT_RECORD | PROCESS_TRACE_MODE_REAL_TIME
                *(IntPtr*)(logFile + 424) = Marshal.GetFunctionPointerForDelegate(_callback);
                _trace = OpenTrace(logFile);
                if (_trace == ulong.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        catch
        {
            StopTrace();
            throw;
        }

        _reader = new Thread(Read) { IsBackground = true, Name = "Process start trace" };
        _reader.Start();
    }

    private void Read()
    {
        ulong trace = _trace;
        int error = ProcessTrace(&trace, 1, IntPtr.Zero, IntPtr.Zero); // Returns when the session stops.
        if (!_stopping) _onError(new InvalidOperationException($"The process-start trace stopped (error {error})."));
    }

    private void OnEvent(byte* record)
    {
        // EVENT_RECORD, x64. The process ID is the first field of the process start event.
        if (*(ushort*)(record + 40) != ProcessStartEvent || *(Guid*)(record + 24) != KernelProcessProvider
            || *(ushort*)(record + 86) < sizeof(int)) return;
        try { _started(*(int*)*(byte**)(record + 96)); }
        catch (Exception ex) { _onError(ex); } // An exception must not cross into native code.
    }

    public void Dispose()
    {
        if (_stopping || _trace == ulong.MaxValue) return;
        _stopping = true;
        int error = StopTrace();
        CloseTrace(_trace);
        if (error != 0 && error != SessionNotFound) _onError(new Win32Exception(error));
        if (!_reader!.Join(TimeSpan.FromSeconds(2)))
            _onError(new TimeoutException("Stopping the process-start trace exceeded two seconds."));
        GC.KeepAlive(_callback);
    }

    private static int BufferSize => PropertiesSize + (SessionName.Length + 1) * sizeof(char);

    private static void InitializeProperties(byte* properties) // EVENT_TRACE_PROPERTIES, x64
    {
        new Span<byte>(properties, BufferSize).Clear();
        *(uint*)properties = (uint)BufferSize;
        *(uint*)(properties + 40) = 1;            // Time stamps use the performance counter.
        *(uint*)(properties + 44) = 0x20000;      // WNODE_FLAG_TRACED_GUID
        *(uint*)(properties + 48) = 16;           // Buffer size in KB
        *(uint*)(properties + 52) = 4;            // Minimum buffers
        *(uint*)(properties + 56) = 32;           // Maximum buffers
        *(uint*)(properties + 64) = 0x100 | 0x10; // EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_USE_MS_FLUSH_TIMER
        *(uint*)(properties + 68) = 100;          // Flush interval in milliseconds
        *(uint*)(properties + 116) = PropertiesSize;
    }

    private static int StopTrace()
    {
        byte* properties = stackalloc byte[BufferSize];
        InitializeProperties(properties);
        return ControlTrace(0, SessionName, properties, StopSession);
    }

    private static void ThrowUnless(int error, int accepted = 0)
    {
        if (error != 0 && error != accepted) throw new Win32Exception(error);
    }

    [DllImport("advapi32.dll", EntryPoint = "StartTraceW", CharSet = CharSet.Unicode)]
    private static extern int StartTrace(out ulong session, string name, byte* properties);

    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", CharSet = CharSet.Unicode)]
    private static extern int ControlTrace(ulong session, string name, byte* properties, uint control);

    [DllImport("advapi32.dll")]
    private static extern int EnableTraceEx2(ulong session, in Guid provider, uint control, byte level,
        ulong anyKeyword, ulong allKeyword, uint timeout, IntPtr parameters);

    [DllImport("advapi32.dll", EntryPoint = "OpenTraceW", SetLastError = true)]
    private static extern ulong OpenTrace(byte* logFile);

    [DllImport("advapi32.dll")]
    private static extern int ProcessTrace(ulong* traces, uint count, IntPtr start, IntPtr end);

    [DllImport("advapi32.dll")]
    private static extern int CloseTrace(ulong trace);
}
