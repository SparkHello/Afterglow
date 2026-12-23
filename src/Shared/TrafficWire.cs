using System.Buffers.Binary;

namespace Afterglow.Shared;

internal enum TrafficHealth { Ok, Incomplete, PermissionDenied, Busy, TraceFailure, ServiceStopped }

// The client has no write access. Do not extend this protocol to carry commands.
internal static class TrafficWire
{
    internal const string ServiceName = "AfterglowMonitor";
    internal const string PipeName = "AfterglowMonitor.Network.1";
    internal const int MaxRows = 4096;
    private const int Signature = 0x31475441;
    private const int HeaderSize = 12, RowSize = 40;

    internal static byte[] Encode(TrafficHealth state, IReadOnlyList<TrafficRow> rows)
    {
        if (rows.Count > MaxRows) throw new InvalidDataException();
        var data = new byte[HeaderSize + rows.Count * RowSize];
        var output = data.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(output, Signature);
        BinaryPrimitives.WriteInt32LittleEndian(output[4..], (int)state);
        BinaryPrimitives.WriteInt32LittleEndian(output[8..], rows.Count);
        output = output[HeaderSize..];
        foreach (var row in rows)
        {
            BinaryPrimitives.WriteInt32LittleEndian(output, row.Pid);
            BinaryPrimitives.WriteInt32LittleEndian(output[4..], row.IsRelay ? 1 : 0);
            BinaryPrimitives.WriteInt64LittleEndian(output[8..], row.StartUtcTicks);
            BinaryPrimitives.WriteInt64LittleEndian(output[16..], row.Sent);
            BinaryPrimitives.WriteInt64LittleEndian(output[24..], row.Received);
            BinaryPrimitives.WriteInt64LittleEndian(output[32..], row.LoopbackSent);
            output = output[RowSize..];
        }
        return data;
    }

    internal static async Task<TrafficFrame> ReadAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        var health = (TrafficHealth)BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (BinaryPrimitives.ReadInt32LittleEndian(header) != Signature || count is < 0 or > MaxRows
            || !Enum.IsDefined(health)) throw new InvalidDataException();
        if (health > TrafficHealth.Incomplete)
        {
            if (count != 0) throw new InvalidDataException();
            return TrafficFrame.Offline(health switch
            {
                TrafficHealth.PermissionDenied => "系统未允许流量统计",
                TrafficHealth.Busy => "系统跟踪会话暂不可用",
                TrafficHealth.ServiceStopped => "流量服务已停止",
                _ => "流量统计中断，正在重试"
            });
        }
        var data = new byte[count * RowSize];
        if (count > 0) await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        var rows = new TrafficRow[count];
        for (int i = 0; i < count; i++)
        {
            var bytes = data.AsSpan(i * RowSize, RowSize);
            var pid = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            var relay = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
            var start = BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]);
            var tx = BinaryPrimitives.ReadInt64LittleEndian(bytes[16..]);
            var rx = BinaryPrimitives.ReadInt64LittleEndian(bytes[24..]);
            var loop = BinaryPrimitives.ReadInt64LittleEndian(bytes[32..]);
            if (pid < 0 || relay is not (0 or 1) || start < 0 || start > DateTime.MaxValue.Ticks
                || tx < 0 || rx < 0 || loop < 0 || (pid > 0 && start == 0))
                throw new InvalidDataException();
            rows[i] = new TrafficRow(pid, tx, rx, loop, relay == 1, start);
        }
        var gap = health == TrafficHealth.Incomplete;
        return new TrafficFrame(gap ? "部分流量数据缺失" : "正在统计流量", true, gap, rows);
    }
}
