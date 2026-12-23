using System.Runtime.InteropServices;

namespace Afterglow.Core;

/// <summary>GPU engine counters are optional. Silence, new instances and unsupported hardware map to null.</summary>
internal sealed class GpuSampler : IDisposable
{
    private nint _query, _counter;
    private long _next;
    private readonly Dictionary<int,double> _values = [];
    private bool _disabled;

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, nuint user, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(nint query, string path, nuint user, out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint bytes, out uint count, nint items);
    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue
    {
        internal nint Name;
        internal uint Status;
        internal double Percentage;
    }

    internal long IntervalStart { get; private set; }
    private long _lastTicks;
    internal unsafe IReadOnlyDictionary<int,double> Poll()
    {
        long now = Environment.TickCount64;
        if (_disabled || now < _next) return _values;
        _next = now + 10_000;
        _values.Clear();
        try
        {
            if (_query == 0 && (PdhOpenQuery(null, 0, out _query) != 0 ||
                PdhAddEnglishCounter(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _counter) != 0))
            {
                Dispose();
                return _values;
            }
            IntervalStart = _lastTicks;
            _lastTicks = DateTime.UtcNow.Ticks;
            if (PdhCollectQueryData(_query) != 0 || IntervalStart == 0) return _values;
            const uint pdhDouble = 0x200;
            uint bytes = 0;
            if (PdhGetFormattedCounterArray(_counter, pdhDouble, ref bytes, out _, 0) != 0x800007D2 ||
                bytes == 0 || bytes > 16 * 1024 * 1024) return _values;
            uint capacity = bytes;
            var data = (CounterValue*)NativeMemory.Alloc(capacity);
            try
            {
                if (PdhGetFormattedCounterArray(_counter, pdhDouble, ref bytes, out var count, (nint) data) != 0 ||
                    count > capacity / sizeof(CounterValue)) return _values;
                for (int i = 0; i < count; i++)
                {
                    var c = data[i];
                    if (c.Name == 0 || c.Status > 1 || !double.IsFinite(c.Percentage)) continue;
                    var name = Marshal.PtrToStringUni(c.Name).AsSpan();
                    if (!name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) continue;
                    int sep = name[4..].IndexOf('_');
                    if (sep <= 0 || !int.TryParse(name.Slice(4,sep), out int pid) || pid < 1) continue;
                    _values[pid] = Math.Clamp(Math.Max(_values.GetValueOrDefault(pid), c.Percentage), 0.0, 100.0);
                }
            }
            finally { NativeMemory.Free(data); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { Dispose(); }
        return _values;
    }

    public void Dispose()
    {
        _disabled = true;
        if (_query != 0) PdhCloseQuery(_query);
        _query = 0;
    }
}
