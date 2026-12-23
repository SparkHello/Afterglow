using System.Net;
using System.Runtime.InteropServices;

namespace Afterglow.Core;

/// <summary>Read-only SCM and IP Helper calls. No driver install, routing writes or packet capture.</summary>
internal static class InventoryNative
{
    internal readonly record struct Service(string Name, string DisplayName, uint Pid, bool Driver, uint State)
    {
        internal string Status => State switch { 1 => "已停止",2 => "正在启动",3 => "正在停止",4 => "运行中",7 => "已暂停",_=>"状态过渡中" };
    }

    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern nint OpenSCManager(string? machine,string? database,uint rights);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint h);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern bool EnumServicesStatusEx(nint scm, int level, uint types, uint states,
        nint buffer, uint size, out uint required, out uint count, ref uint resume,string? group);
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        internal nint Name, DisplayName;
        internal uint Type, State, Accepted, Exit, ServiceExit, Checkpoint, Wait, Pid,Flags;
    }

    internal static unsafe List<Service>? Services()
    {
        var manager = OpenSCManager(null,null,4);
        if (manager == 0) return null;
        const uint capacity = 256 * 1024;
        var buffer = (ServiceStatus*)NativeMemory.Alloc(capacity);
        try
        {
            var services = new List<Service>();
            uint resume = 0;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                bool done = EnumServicesStatusEx(manager,0,0x3B,3,(nint)buffer,capacity,out _,out uint count,ref resume,null);
                int error = Marshal.GetLastWin32Error();
                if (!done && error != 234 || count > capacity / sizeof(ServiceStatus)) return null;
                for (int i = 0; i < count; i++)
                {
                    var item = buffer[i];
                    var name = Marshal.PtrToStringUni(item.Name) ?? "";
                    if (name.Length != 0)
                        services.Add(new(name,Marshal.PtrToStringUni(item.DisplayName)??name,item.Pid,
                            (item.Type & 0xB)!=0,item.State));
                }
                if (done) return services;
            }
            return null;
        }
        finally { NativeMemory.Free(buffer); CloseServiceHandle(manager); }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpForwardTable2(ushort family, out nint table);
    [DllImport("iphlpapi.dll")] private static extern void FreeMibTable(nint table);

    // Windows x64 MIB_IPFORWARD_ROW2, destination length zero indicates a default route.
    [StructLayout(LayoutKind.Explicit, Size=104)]
    private struct Route
    {
        [FieldOffset(8)] internal uint Index;
        [FieldOffset(12)] internal ushort AddressFamily;
        [FieldOffset(40)] internal byte PrefixLength;
        [FieldOffset(48)] internal uint V4;
        [FieldOffset(52)] internal ulong V6First;
        [FieldOffset(60)] internal ulong V6Last;
        [FieldOffset(84)] internal uint Metric;
    }
    internal static unsafe List<(uint Index, string Family, uint Metric, int Hop)>? Routes()
    {
        if (!Environment.Is64BitProcess || GetIpForwardTable2(0,out nint table) != 0 || table == 0) return null;
        try
        {
            uint count = *(uint*)table;
            if (count > 1_000_000) return null;
            var rows = (Route*)(table+8);
            var result = new List<(uint Index, string Family, uint Metric, int Hop)>();
            for (int i = 0; i < count; i++)
            {
                if (rows[i].AddressFamily is not (2 or 23)) return null;
                if (rows[i].PrefixLength == 0)
                    result.Add((rows[i].Index, rows[i].AddressFamily == 2 ? "IPv4":"IPv6", rows[i].Metric,
                        rows[i].AddressFamily == 2 ? HashCode.Combine(rows[i].V4) : HashCode.Combine(rows[i].V6First, rows[i].V6Last)));
            }
            return result;
        }
        finally { FreeMibTable(table); }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(nint buffer,ref uint size,bool sort,uint family,int kind,uint reserved);

    // Only resolve listening IPv4 loopback / wildcard endpoints. No remote endpoint data is read.
    internal static unsafe int? ProxyListener(int port)
    {
        uint size = 0;
        if (GetExtendedTcpTable(0,ref size,false,2,3,0) != 122 || size < 4 || size > 8 * 1024 * 1024) return null;
        uint capacity = size;
        nint mem = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetExtendedTcpTable(mem,ref size,false,2,3,0) != 0) return null;
            var table = (uint*)mem;
            if (*table > (capacity - 4) / 24) return null;
            int? owner = null;
            for (int i = 0; i < *table; i++)
            {
                var row = table + 1 + i * 6;
                if (row[1] is not (0 or 0x0100007F)) continue;
                if ((ushort)IPAddress.NetworkToHostOrder((short)row[2]) != port) continue;
                if (owner != null && owner != (int)row[5]) return null;
                owner = (int)row[5];
            }
            return owner;
        }
        finally { Marshal.FreeHGlobal(mem); }
    }
}
