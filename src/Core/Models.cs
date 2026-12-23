namespace Afterglow.Core;

/// <summary>StartUtcTicks uses DateTime.UtcNow.Ticks units, not Windows FILETIME.</summary>
public sealed record ProcessItem(int Pid, string Name, string Path, long StartUtcTicks)
{
    public double? CpuPercent { get; init; }
    public bool HasWindow { get; init; }
    public int ParentPid { get; init; }
    public bool IsPrimary { get; init; }
}

public sealed record AppSnapshot(
    string Id, string Name, string State, bool HasWindow, double CpuPercent, long WorkingSet,
    IReadOnlyList<ProcessItem> Processes, IReadOnlyList<string> Evidence)
{
    public long IOReadBytesPerSecond { get; init; }
    public long IOWriteBytesPerSecond { get; init; }
    public double? GpuPercent { get; init; }
    public bool WasVisible { get; init; }
    public bool SeenRunning { get; init; }
    public bool MainEnded { get; init; }
    public string Association { get; init; } = "";
    public IReadOnlyList<ComponentState> Components { get; init; } = [];
    public ActivityTrace Trace { get; init; } = ActivityTrace.Empty;
    public bool Exited => Processes.Count == 0;
}

public sealed record Observation(string AppId, string Title, string Detail, bool Alert);

public sealed record MonitorFrame(IReadOnlyList<AppSnapshot> Apps, IReadOnlyList<Observation> Events)
{
    public bool ProcessSnapshotLimited { get; init; }
    public bool WindowSnapshotLimited { get; init; }
    public IReadOnlyList<string> SystemEvidence { get; init; } = Array.Empty<string>();
}
