namespace Afterglow.Shared;

/// <summary>Bytes since the last drain. Relay counters and loopback are separate ledgers.</summary>
public sealed record TrafficRow(int Pid, long Sent, long Received, long LoopbackSent,
    bool IsRelay, long StartUtcTicks = 0);

public sealed record TrafficFrame(string Status, bool Available, bool Incomplete,
    IReadOnlyList<TrafficRow> Rows)
{
    internal static TrafficFrame Offline(string reason) => new(reason, false, true, []);
}
