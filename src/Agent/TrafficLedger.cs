using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Afterglow.Shared;

namespace Afterglow.Agent;

/// <summary>Parses only the classic kernel send/receive events. No IPs, ports, or payload leave this method.</summary>
internal sealed class TrafficLedger
{
    internal static readonly Guid Tcp = new("9a280ac0-c8e0-11d1-84e2-00c04fb998a2");
    internal static readonly Guid Udp = new("bf3a50c5-a9c9-4988-a005-2df0b7c80f80");
    private readonly object _gate = new();
    private Dictionary<int, Bucket> _active = [], _spare = [];
    private bool _incomplete;

    private struct Bucket
    {
        public long FirstStamp, Tx, Rx, LoopTx;
    }

    internal void MarkIncomplete() { lock (_gate) _incomplete = true; }

    internal void Observe(Guid provider, int version, int opcode, long timestamp, ReadOnlySpan<byte> payload)
    {
        if ((provider != Tcp && provider != Udp) || opcode is not (10 or 11 or 26 or 27)) return;
        bool v6 = opcode >= 26;
        if (version != 2 || payload.Length < (v6 ? 44 : 20))
        {
            MarkIncomplete();
            return;
        }
        int pid = BinaryPrimitives.ReadInt32LittleEndian(payload);
        uint bytes = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]);
        if (bytes == 0) return;
        if (pid < 0) pid = 0;
        bool tx = opcode is 10 or 26;
        int addressSize = v6 ? 16 : 4;
        var dst = payload.Slice(8, addressSize);
        var src = payload.Slice(8 + addressSize, addressSize);
        bool loopback = IsLocal(dst) || IsLocal(src) || dst.SequenceEqual(src);
        if (loopback && !tx) return;
        lock (_gate)
        {
            if (_active.Count >= TrafficWire.MaxRows && !_active.ContainsKey(pid))
            {
                _incomplete = true;
                return;
            }
            ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(_active, pid, out bool existing);
            if (!existing || timestamp < bucket.FirstStamp) bucket.FirstStamp = timestamp;
            if (loopback) bucket.LoopTx += bytes;
            else if (tx) bucket.Tx += bytes;
            else bucket.Rx += bytes;
        }
    }

    private static bool IsLocal(ReadOnlySpan<byte> addr)
    {
        if (addr.Length == 4) return addr[0] == 127;
        if (addr[..10].ContainsAnyExcept((byte)0)) return false;
        if (addr[10] == 255 && addr[11] == 255) return addr[12] == 127; // ::ffff:127.x.y.z
        return addr[15] == 1 && !addr[10..15].ContainsAnyExcept((byte)0); // ::1
    }

    // One drain consumer, one ETW callback thread. No process inspection on the ETW thread.
    internal (TrafficHealth Health, IReadOnlyList<TrafficRow> Rows) Drain(Func<int, long, ProcessIdentity> resolve)
    {
        bool incomplete;
        lock (_gate)
        {
            (_active, _spare) = (_spare, _active);
            incomplete = _incomplete;
            _incomplete = false;
        }
        var rows = new List<TrafficRow>(_spare.Count);
        foreach (var (pid, bucket) in _spare)
        {
            var id = resolve(pid, bucket.FirstStamp);
            rows.Add(new TrafficRow(id.Pid, bucket.Tx, bucket.Rx, bucket.LoopTx, id.IsRelay, id.StartUtcTicks));
        }
        _spare.Clear();
        return (incomplete ? TrafficHealth.Incomplete : TrafficHealth.Ok, rows);
    }
}
