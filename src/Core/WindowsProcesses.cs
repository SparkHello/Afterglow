using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Afterglow.Core;

internal readonly record struct Sample(int Pid, int ParentPid, int Session, long StartUtcTicks, string Exe,
    long ProcessorTicks, long WorkingSet, long ReadBytes, long WrittenBytes);

/// <summary>One kernel snapshot avoids opening an elevated process handle for every sample.
/// Validate the current x64 layout before consuming it, and fail over to documented APIs.</summary>
internal static partial class WindowsProcesses
{
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct ProcessInfo64
    {
        [FieldOffset(0)] internal uint Next;
        [FieldOffset(32)] internal long Created;
        [FieldOffset(40)] internal long UserTicks;
        [FieldOffset(48)] internal long KernelTicks;
        [FieldOffset(56)] internal ushort NameBytes;
        [FieldOffset(64)] internal nint Name;
        [FieldOffset(80)] internal nint Pid;
        [FieldOffset(88)] internal nint Parent;
        [FieldOffset(100)] internal int Session;
        [FieldOffset(144)] internal long WorkingSet;
        [FieldOffset(232)] internal long Read;
        [FieldOffset(240)] internal long Written;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, nint buffer, uint length, out uint required);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint rights, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessIoCounters(SafeProcessHandle process, out IoCounters counters);
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        internal long Reads, Writes, Other, ReadBytes, WrittenBytes, OtherBytes;
    }

    internal static string ImagePath(Sample s)
    {
        using var h = OpenProcess(0x1000, false, s.Pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (h.IsInvalid || !GetProcessTimes(h, out var created, out _, out _, out _) ||
            DateTime.FromFileTimeUtc(created).Ticks != s.StartUtcTicks) return "";
        var b = new StringBuilder(1024);
        uint len = (uint)b.Capacity;
        return QueryFullProcessImageName(h, 0, b, ref len) ? b.ToString() : "";
    }

    internal static List<Sample> Read(out bool degraded)
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            try
            {
                var items = FastRead();
                if (items is not null) { degraded = false; return items; }
            }
            catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException or ArgumentException) { }
        }
        degraded = true;
        return Fallback();
    }

    private static unsafe List<Sample>? FastRead()
    {
        var capacity = 2u << 20;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = (byte*)NativeMemory.Alloc(capacity);
            try
            {
                int status = NtQuerySystemInformation(5, (nint)buffer, capacity, out var size);
                if (status == unchecked((int)0xC0000004) && size < 64u * 1024 * 1024)
                {
                    capacity = size + (256u << 10);
                    continue;
                }
                if (status < 0 || size > capacity) return null;
                var rows = new List<Sample>(320);
                bool valid = false;
                for (uint off = 0; off + sizeof(ProcessInfo64) <= size;)
                {
                    var p = (ProcessInfo64*)(buffer + off);
                    if (p->Pid > 4 && p->Created > 0 && p->NameBytes > 0)
                    {
                        if (p->Name < (nint)buffer || p->Name > (nint)buffer + size - p->NameBytes ||
                            (p->NameBytes & 1) != 0 || p->Pid > int.MaxValue || p->Session < 0)
                            return null;
                        string exe = new((char*)p->Name, 0, p->NameBytes / 2);
                        long created = DateTime.FromFileTimeUtc(p->Created).Ticks;
                        if (p->Pid == Environment.ProcessId)
                            valid = created == OwnCreated && p->Session == Session && p->WorkingSet > 0;
                        rows.Add(new((int)p->Pid, (int)p->Parent, p->Session, created, exe,
                            p->UserTicks + p->KernelTicks, p->WorkingSet, p->Read, p->Written));
                    }
                    if (p->Next == 0) return valid ? rows : null;
                    if (p->Next < sizeof(ProcessInfo64) || p->Next > size - off) return null;
                    off += p->Next;
                }
            }
            finally { NativeMemory.Free(buffer); }
        }
        return null;
    }

    internal static readonly int Session;
    private static readonly long OwnCreated;
    static WindowsProcesses()
    {
        using var self = Process.GetCurrentProcess();
        Session = self.SessionId;
        OwnCreated = self.StartTime.ToUniversalTime().Ticks;
    }

    private static List<Sample> Fallback()
    {
        var rows = new List<Sample>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    using var h = OpenProcess(0x1000, false, p.Id);
                    if (h.IsInvalid || !GetProcessTimes(h, out var created, out _, out long k, out long u)) continue;
                    GetProcessIoCounters(h, out var io);
                    rows.Add(new(p.Id, 0, p.SessionId, DateTime.FromFileTimeUtc(created).Ticks,
                        p.ProcessName + ".exe", k + u, p.WorkingSet64, io.ReadBytes, io.WrittenBytes));
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException or ArgumentException) { }
            }
        }
        return rows;
    }

    private delegate bool WindowCallback(nint hwnd, nint data);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll", EntryPoint="GetWindowLongW")]
    private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint hwnd);

    // Minimized windows remain visible. Exclude tooltips, menus, owner popups and hidden tray hosts.
    internal static HashSet<int>? VisibleWindows()
    {
        var visible = new HashSet<int>();
        bool ok = EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out int pid);
            if (pid == Environment.ProcessId || visible.Contains(pid) || pid <= 0) return true;
            int style = GetWindowLong(h, -20);
            if ((style & 0x80) != 0 || ((style & 0x40000) == 0 &&
                (GetWindow(h, 4) != 0 || GetWindowTextLength(h) == 0))) return true;
            visible.Add(pid);
            return true;
        }, 0);
        return ok ? visible : null;
    }
}
