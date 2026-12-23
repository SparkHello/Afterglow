using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Afterglow.Core;

public readonly record struct AdapterBytes(long Sent, long Received);
public readonly record struct Endpoints(int NonLoopbackTcp, int LoopbackTcp, int UdpPorts,
    int? LoopbackListeners = null, int? OtherListeners = null);
public readonly record struct NetworkContext(AdapterBytes? Physical, Endpoints? Sockets);

/// <summary>Read only during a focused test. No local or remote addresses leave the sampler.</summary>
public sealed class ContextSampler
{
    Dictionary<ulong, AdapterBytes>? previous;
    [DllImport("iphlpapi.dll")] static extern uint GetIfTable2(out nint data);
    [DllImport("iphlpapi.dll")] static extern void FreeMibTable(nint data);
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(byte[]? data, ref int size, bool order, int family, int kind, int reserved);
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedUdpTable(byte[]? data, ref int size, bool order, int family, int kind, int reserved);

    // MIB_IF_ROW2 from netioapi.h, Windows x64. Table has 8-byte alignment.
    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    struct Nic
    {
        [FieldOffset(0)] public ulong Luid;
        [FieldOffset(1152)] public byte Flags;
        [FieldOffset(1156)] public int Status;
        [FieldOffset(1208)] public long In;
        [FieldOffset(1280)] public long Out;
    }
    static unsafe Dictionary<ulong, AdapterBytes>? Interfaces()
    {
        if (!Environment.Is64BitProcess || GetIfTable2(out var data) != 0 || data == 0) return null;
        try
        {
            var n = Marshal.ReadInt32(data);
            if (n is < 1 or > 4096) return null;
            var current = new Dictionary<ulong, AdapterBytes>();
            var entries = new ReadOnlySpan<Nic>((void*)(data + 8), n);
            foreach (var entry in entries)
            {
                if (entry.Status == 1 && (entry.Flags & 3) == 1 && entry.In >= 0 && entry.Out >= 0)
                    current[entry.Luid] = new(entry.Out, entry.In);
            }
            return current.Count == 0 ? null : current;
        }
        finally { FreeMibTable(data); }
    }
    internal static AdapterBytes? Delta(Dictionary<ulong,AdapterBytes>? prior, Dictionary<ulong,AdapterBytes>? current)
    {
        if (prior == null || current == null || current.Count == 0 || prior.Count != current.Count) return null;
        long up = 0, down = 0;
        foreach (var (id, value) in current)
        {
            if (!prior.TryGetValue(id, out var old) || value.Sent < old.Sent || value.Received < old.Received) return null;
            up += value.Sent - old.Sent;
            down += value.Received - old.Received;
        }
        return new(up, down);
    }
    public NetworkContext Read(AppSnapshot? target)
    {
        var current = Interfaces();
        var physical = Delta(previous, current);
        previous = current;
        return new(physical, target is not { Exited:false } ? null : Counts(target.Processes));
    }
    static Endpoints? Counts(IReadOnlyList<ProcessItem> processes)
    {
        var ids = processes.Select(x => x.Pid).ToHashSet();
        if (ids.Count == 0) return null;
        int remote = 0, local = 0, udp = 0, listeners = 0, otherListeners = 0;
        foreach (bool tcp in new[] { true, false })
        foreach (bool v6 in new[] { false, true })
        {
            int family = v6 ? 23 : 2, size = 0;
            uint ReadTable(byte[]? b) => tcp ? GetExtendedTcpTable(b, ref size, false, family, 5, 0)
                : GetExtendedUdpTable(b, ref size, false, family, 1, 0);
            if (ReadTable(null) != 122 || size is < 4 or > 16777216) return null;
            var data = new byte[size + 4096];
            size = data.Length;
            if (ReadTable(data) != 0) return null;
            int count = BinaryPrimitives.ReadInt32LittleEndian(data);
            int stride = tcp ? (v6 ? 56 : 24) : (v6 ? 28 : 12);
            if (count < 0 || count > (data.Length - 4) / stride) return null;
            for (int j = 0; j < count; j++)
            {
                var b = data.AsSpan(4 + j * stride, stride);
                if (!ids.Contains(BinaryPrimitives.ReadInt32LittleEndian(b[^4..]))) continue;
                if (!tcp) { udp++; continue; }
                int state = BinaryPrimitives.ReadInt32LittleEndian(b[(v6 ? 48 : 0)..]);
                var src = v6 ? b[..16] : b.Slice(4, 4);
                if (state == 2) // LISTEN. A binding is not a transfer or proof of reachability.
                {
                    if (System.Net.IPAddress.IsLoopback(new System.Net.IPAddress(src))) listeners++;
                    else otherListeners++;
                    continue;
                }
                if (state != 5) continue;
                var dst = v6 ? b.Slice(24, 16) : b.Slice(12, 4);
                if (src.SequenceEqual(dst) || System.Net.IPAddress.IsLoopback(new System.Net.IPAddress(dst))) local++;
                else remote++;
            }
        }
        // Check after reading the tables, to reject sockets opened after PID reuse.
        foreach (var item in processes)
        {
            try
            {
                using var p = Process.GetProcessById(item.Pid);
                if (item.StartUtcTicks <= 0 || p.StartTime.ToUniversalTime().Ticks != item.StartUtcTicks || p.HasExited) return null;
            }
            catch (Exception e) when (AppIdentity.Missing(e) || e is InvalidOperationException) { return null; }
        }
        return new(remote, local, udp, listeners, otherListeners);
    }
}
