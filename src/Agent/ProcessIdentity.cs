using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Afterglow.Agent;

internal readonly record struct ProcessIdentity(int Pid, long StartUtcTicks, bool IsRelay)
{
    private static readonly HashSet<string> RelayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "verge-mihomo.exe", "verge-mihomo-alpha.exe", "clash-verge.exe", "clash.exe", "clash-meta.exe",
        "mihomo.exe", "sing-box.exe", "xray.exe", "v2ray.exe", "hysteria.exe", "privoxy.exe"
    };

#if TEMPORARY_PROBE
    internal static SecurityIdentifier? TrialOwner(int pid, long startedAt, int session)
    {
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid || !GetProcessTimes(process, out long birth, out _, out _, out _) ||
            DateTime.FromFileTimeUtc(birth).Ticks != startedAt ||
            !ProcessIdToSessionId(pid, out int actual) || actual != session) return null;
        var image = ImagePath(process);
        if (!new[] { "Afterglow.exe", "Afterglow.FieldRun.exe" }.Any(file =>
            string.Equals(image, Path.Combine(AppContext.BaseDirectory, file), StringComparison.OrdinalIgnoreCase)))
            return null;
        if (!OpenProcessToken(process, 8, out var token)) return null;
        using (token)
        {
            Span<byte> data = stackalloc byte[128];
            unsafe
            {
                fixed (byte* ptr = data)
                    return GetTokenInformation(token, 1, (nint)ptr, data.Length, out _) ? new SecurityIdentifier(*(nint*)ptr) : null;
            }
        }
    }
#endif
    internal static bool IsClient(int pid, int session, SecurityIdentifier owner)
    {
        using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION only
        var expected = Path.Combine(AppContext.BaseDirectory, "Afterglow.exe");
        return !process.IsInvalid && Matches(process, pid, session, owner) &&
               StringComparer.OrdinalIgnoreCase.Equals(ImagePath(process), expected);
    }

    // We resolve at drain time, not for each packet. If a PID has been reused since the
    // oldest event in this bucket, don't assign *any* bytes to the later process.
    internal static ProcessIdentity Resolve(int pid, long firstFileTime, int session, SecurityIdentifier owner)
    {
        if (pid <= 4 || firstFileTime <= 0) return default;
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid || !GetProcessTimes(process, out long birth, out _, out _, out _)
            || birth <= 0 || birth > firstFileTime) return default;
        var name = Path.GetFileName(ImagePath(process));
        if (string.IsNullOrEmpty(name)) return default;
        bool relay = RelayNames.Contains(name);
        if (!Matches(process, pid, session, owner))
            return new ProcessIdentity(0, 0, relay);
        return new ProcessIdentity(pid, DateTime.FromFileTimeUtc(birth).Ticks, relay);
    }

    private static bool Matches(SafeProcessHandle process, int pid, int session, SecurityIdentifier owner)
    {
        if (!ProcessIdToSessionId(pid, out int actual) || actual != session ||
            !OpenProcessToken(process, 8, out var token)) return false;
        using (token)
        {
            Span<byte> data = stackalloc byte[128];
            unsafe
            {
                fixed (byte* ptr = data)
                {
                    if (!GetTokenInformation(token, 1, (nint)ptr, data.Length, out _)) return false;
                    return new SecurityIdentifier(*(nint*)ptr).Equals(owner);
                }
            }
        }
    }

    private static unsafe string ImagePath(SafeProcessHandle process)
    {
        int size = 1024;
        char* buffer = stackalloc char[size];
        return QueryFullProcessImageNameW(process, 0, buffer, ref size) ? new string(buffer, 0, size) : "";
    }

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int id);
    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(int pid, out int session);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe bool QueryFullProcessImageNameW(SafeProcessHandle handle, int flags, char* path, ref int size);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long creation, out long exit, out long kernel, out long user);
    [DllImport("advapi32.dll")]
    private static extern bool OpenProcessToken(SafeProcessHandle handle, int access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int category, nint data, int size, out int needed);
}
