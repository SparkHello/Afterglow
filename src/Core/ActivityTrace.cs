namespace Afterglow.Core;

public enum ComponentKind { Driver, Service, Startup, Task, Firewall }
public sealed record ComponentState(ComponentKind Kind, string Name, string Status, bool Active = false);
public readonly record struct ActivityPoint(long Tick, double Cpu, long WorkingSet);
public enum MemoryTrend { Pending, Stable, Rising, Falling, Variable }

/// <summary>Short-lived local samples. Durations use monotonic time and can outlast the chart.</summary>
public sealed record ActivityTrace(IReadOnlyList<ActivityPoint> Points, long? WindowHiddenAt,
    int CpuSeconds, int GpuSeconds, int IoSeconds, MemoryTrend Memory)
{
    public static readonly ActivityTrace Empty = new([], null, -1, -1, -1, MemoryTrend.Pending);
    public const double HighCpu = 12, HighGpu = 55;
    public const long HighIo = 25 * 1024 * 1024;
    public const int Sustained = 60;
    public const long Horizon = 120_000;
    public bool HasSample => Points.Count > 0;
    public string? SustainedResource => CpuSeconds >= Sustained ? "CPU" : GpuSeconds >= Sustained ? "GPU 引擎" : IoSeconds >= Sustained ? "I/O" : null;
}

internal sealed class ActivityRecorder
{
    readonly Queue<ActivityPoint> points = new();
    long? cpuSince, gpuSince, ioSince, hiddenAt, previous;
    bool wasVisible;
    internal void Reset()
    {
        points.Clear();
        previous = hiddenAt = cpuSince = gpuSince = ioSince = null;
        wasVisible = false;
    }
    internal ActivityTrace Track(long now, Reading? reading, bool visible)
    {
        if (reading == null || !reading.HasDelta)
        {
            Reset();
            return ActivityTrace.Empty;
        }
        if (previous is long last && (now <= last || now - last > 12_000))
        {
            Reset();
            return ActivityTrace.Empty;
        }
        if (previous != null && wasVisible != visible)
        {
            hiddenAt = visible ? null : now;
            cpuSince = gpuSince = ioSince = null;
        }
        previous = now;
        wasVisible = visible;
        points.Enqueue(new(now, Math.Clamp(reading.Cpu, 0, 100), reading.Memory));
        while (points.Count > 64 || now - points.Peek().Tick > ActivityTrace.Horizon) points.Dequeue();
        var samples = points.ToArray();
        int Duration(ref long? start, bool high)
        {
            if (!high) { start = null; return -1; }
            start ??= now;
            return (int)((now - start.Value) / 1000);
        }
        return new(samples, hiddenAt,
            Duration(ref cpuSince, reading.Cpu >= ActivityTrace.HighCpu),
            Duration(ref gpuSince, reading.Gpu >= ActivityTrace.HighGpu),
            Duration(ref ioSince, reading.Read + reading.Write >= ActivityTrace.HighIo), Trend(samples));
    }
    static MemoryTrend Trend(ActivityPoint[] samples)
    {
        if (samples.Length < 6 || samples[^1].Tick - samples[0].Tick < 30_000 || samples[^1].WorkingSet <= 0)
            return MemoryTrend.Pending;
        long min = long.MaxValue, max = 0;
        double first = 0, last = 0;
        int count = samples.Length / 3;
        for (int i = 0; i < samples.Length; i++)
        {
            long size = samples[i].WorkingSet;
            if (size <= 0) return MemoryTrend.Pending;
            min = Math.Min(min, size); max = Math.Max(max, size);
            if (i < count) first += size;
            if (i >= samples.Length - count) last += size;
        }
        first /= count; last /= count;
        double delta = Math.Max(32 * 1024 * 1024, first * .15);
        if (last - first >= delta) return MemoryTrend.Rising;
        if (first - last >= delta) return MemoryTrend.Falling;
        return max - min >= delta ? MemoryTrend.Variable : MemoryTrend.Stable;
    }
}
