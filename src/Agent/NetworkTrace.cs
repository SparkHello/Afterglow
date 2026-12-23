using System.Runtime.InteropServices;
using System.Security.Principal;
using Afterglow.Shared;

namespace Afterglow.Agent;

/// <summary>A separately named real-time system logger. No data file and no packet content.</summary>
internal sealed unsafe class NetworkTrace : IDisposable
{
#if TEMPORARY_PROBE
    private const string Name = "Afterglow.Network.Trial";
    private static readonly Guid SessionId = new("edfa02c9-4b5f-4877-a711-08191fafe30e");
#else
    private const string Name = "Afterglow.Network.Monitor";
    private static readonly Guid SessionId = new("f0cb5e9f-750e-40b2-80cf-eeca1b90df77");
#endif
    public uint NativeError { get; private set; }
    public bool StopVerified { get; private set; }
    private const uint RealTime = 0x100, SystemLogger = 0x02000000, StopAtShutdown = 0x00400000;
    private const uint NetworkTcpIp = 0x10000, NoSysConfig = 0x10000000;
    private const uint Query = 0, Stop = 1, AlreadyExists = 183, NotFound = 4201;

    private ulong _session;
    private ulong _reader = ulong.MaxValue;
    private nint _name;
    private readonly EventCallback _callback;
    private readonly TrafficLedger _ledger = new();
    private Thread? _pump;
    private volatile bool _ended;
    private uint _eventsLost, _buffersLost;
    private long _lastDrain;

    public NetworkTrace() => _callback = Receive;

    public TrafficHealth Start()
    {
        if (!Environment.Is64BitProcess) return TrafficHealth.TraceFailure;
        var props = Settings();
        var status = StartTraceW(out ulong id, Name, ref props);
#if !TEMPORARY_PROBE
        if (status == AlreadyExists && TryStopOrphan())
        {
            props = Settings();
            status = StartTraceW(out id, Name, ref props);
        }
#endif
        NativeError = status;
        if (status != 0) return status switch
        {
            5 or 1314 => TrafficHealth.PermissionDenied,
            AlreadyExists or 1450 => TrafficHealth.Busy,
            _ => TrafficHealth.TraceFailure
        };
        _session = id;
        _name = Marshal.StringToHGlobalUni(Name);
        var source = new RealtimeLog
        {
            LoggerName = _name,
            Mode = RealTime | 0x10000000, // PROCESS_TRACE_MODE_EVENT_RECORD, normalized FILETIME timestamps
            Callback = Marshal.GetFunctionPointerForDelegate(_callback)
        };
        _reader = OpenTraceW(ref source);
        if (_reader == ulong.MaxValue) { NativeError = (uint)Marshal.GetLastWin32Error(); return TrafficHealth.TraceFailure; }
        _lastDrain = Environment.TickCount64;
        _pump = new Thread(Pump) { Name = Name, IsBackground = true };
        _pump.Start();
        return TrafficHealth.Ok;
    }

    private static TraceProperties Settings() => new()
    {
        Size = (uint)sizeof(TraceProperties), Guid = SessionId, Clock = 1, Flags = 0x20000,
        BufferSize = 64, LogMode = SystemLogger | RealTime | StopAtShutdown, FlushTimer = 1,
        EnableFlags = NetworkTcpIp | NoSysConfig, NameOffset = 120
    };

    private static TraceProperties QueryBuffer() => new()
    {
        Size = (uint)sizeof(TraceProperties), NameOffset = 120, FileOffset = 2172
    };

    private static bool TryStopOrphan()
    {
        // The SCM and a first-instance pipe ensure there is no second running collector.
        // A same-name trace belonging to someone else is never ours to stop.
        var query = QueryBuffer();
        if (ControlTraceW(0, Name, ref query, Query) != 0 || query.Guid != SessionId ||
            (query.LogMode & (SystemLogger | RealTime)) != (SystemLogger | RealTime) ||
            (query.EnableFlags & NetworkTcpIp) == 0) return false;
        var stop = QueryBuffer();
        stop.Guid = SessionId;
        return ControlTraceW(0, Name, ref stop, Stop) is 0 or NotFound;
    }

    private void Pump()
    {
        var reader = _reader;
        try { _ = ProcessTrace(ref reader, 1, 0, 0); }
        finally { _ended = true; }
    }

    private void Receive(EventRecord* evt)
    {
        try
        {
            if (evt == null || evt->UserData == null) return;
            _ledger.Observe(evt->Provider, evt->Version, evt->Opcode, evt->Time,
                new ReadOnlySpan<byte>(evt->UserData, evt->Length));
        }
        catch (Exception) { _ledger.MarkIncomplete(); } // no exceptions across a native callback
    }

    public (TrafficHealth Health, IReadOnlyList<TrafficRow> Rows) Collect(int session, SecurityIdentifier owner)
    {
        var query = QueryBuffer();
        if (_ended || ControlTraceW(_session, null, ref query, Query) != 0 || query.Guid != SessionId)
            return (TrafficHealth.TraceFailure, []);
        long now = Environment.TickCount64;
        if (query.EventsLost != _eventsLost || query.BuffersLost != _buffersLost || now - _lastDrain > 3500)
            _ledger.MarkIncomplete();
        _lastDrain = now;
        _eventsLost = query.EventsLost;
        _buffersLost = query.BuffersLost;
        return _ledger.Drain((pid, stamp) => ProcessIdentity.Resolve(pid, stamp, session, owner));
    }

    public void Dispose()
    {
        if (_session != 0)
        {
            var stop = QueryBuffer();
            stop.Guid = SessionId;
            if (ControlTraceW(_session, null, ref stop, Stop) is not (0 or NotFound))
                TryStopOrphan();
            var verification = QueryBuffer();
            StopVerified = ControlTraceW(0, Name, ref verification, Query) == NotFound;
            _session = 0;
        }
        if (_reader != ulong.MaxValue)
        {
            _ = CloseTrace(_reader);
            _pump?.Join(3000);
            _reader = ulong.MaxValue;
        }
        if (_name != 0) Marshal.FreeHGlobal(_name);
        _name = 0;
        GC.KeepAlive(_callback);
    }

    // Windows x64 layouts from evntrace.h and evntcons.h. Unused members remain zero.
    // EVENT_TRACE_PROPERTIES is followed by two 1026-character name buffers.
    [StructLayout(LayoutKind.Explicit, Size = 4224)]
    private struct TraceProperties
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(24)] public Guid Guid;
        [FieldOffset(40)] public uint Clock;
        [FieldOffset(44)] public uint Flags;
        [FieldOffset(48)] public uint BufferSize;
        [FieldOffset(64)] public uint LogMode;
        [FieldOffset(68)] public uint FlushTimer;
        [FieldOffset(72)] public uint EnableFlags;
        [FieldOffset(88)] public uint EventsLost;
        [FieldOffset(100)] public uint BuffersLost;
        [FieldOffset(112)] public uint FileOffset;
        [FieldOffset(116)] public uint NameOffset;
    }

    // EVENT_TRACE_LOGFILEW contains EVENT_TRACE (88 bytes) and TRACE_LOGFILE_HEADER (280 bytes).
    [StructLayout(LayoutKind.Explicit, Size = 448)]
    private struct RealtimeLog
    {
        [FieldOffset(8)] public nint LoggerName;
        [FieldOffset(28)] public uint Mode;
        [FieldOffset(424)] public nint Callback;
    }

    [StructLayout(LayoutKind.Explicit, Size = 112)]
    private struct EventRecord
    {
        [FieldOffset(16)] public long Time;
        [FieldOffset(24)] public Guid Provider;
        [FieldOffset(42)] public byte Version;
        [FieldOffset(45)] public byte Opcode;
        [FieldOffset(86)] public ushort Length;
        [FieldOffset(96)] public byte* UserData;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventCallback(EventRecord* data);
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong handle, string name, ref TraceProperties properties);
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong handle, string? name, ref TraceProperties properties, uint control);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern ulong OpenTraceW(ref RealtimeLog log);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint ProcessTrace(ref ulong handle, uint count, nint start, nint end);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint CloseTrace(ulong handle);
}
