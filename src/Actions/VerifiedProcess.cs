using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Afterglow.Actions;

internal static class TargetPolicy
{
    // Shared executors can host many unrelated apps. A path-based block would catch them all.
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "secure system", "memory compression", "explorer", "svchost",
        "csrss", "lsass", "lsaiso", "taskhostw", "services", "smss", "wininit", "winlogon", "dwm",
        "conhost", "dllhost", "runtimebroker", "sihost", "backgroundtaskhost", "taskmgr", "msiexec",
        "rundll32", "regsvr32", "mshta", "cmd", "powershell", "pwsh", "wscript", "cscript", "dotnet",
        "java", "javaw", "node", "nodejs", "python", "pythonw", "py", "electron", "msedgewebview2",
        "securityhealthsystray", "msmpeng", "sense", "nissrv", "smartscreen", "mpcmdrun",
        "openvpn", "wireguard", "openconnect", "tailscale", "tailscaled", "tor", "proxifier"
    };

    private static readonly string[] Excluded =
    [
        "Afterglow", "verge-mihomo", "mihomo", "clash", "sing-box", "singbox", "v2ray",
        "xray-core", "xray.exe", "shadowsocks", "trojan-go", "tun2socks", "nekoray", "hiddify",
        "proxy", "winproxy", "privoxy", "surge.exe", "vpn", "doh-server", "flclash",
        "windows defender", "windows security", "antivirus", "antimalware", "安全卫士",
        "securityhealth", "360safe", "360tray", "huorong", "kaspersky", "eset security",
        "crowdstrike", "sentinelone", "bitdefender", "mcafee", "avast"
    ];

    internal static bool AllowedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || path.Length < 7 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || path.AsSpan(2).IndexOfAny(':', '/', '"') >= 0 || path.Any(char.IsControl)
            || path.Split('\\').Skip(1).Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' '))
            || !path.Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return false;

        foreach (var folder in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.CommonProgramFiles,
                     Environment.SpecialFolder.CommonProgramFilesX86 })
        {
            string root = Environment.GetFolderPath(folder);
            if (root.Length > 0 && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)) return false;
        var name = Path.GetFileNameWithoutExtension(path);
        return !ProtectedNames.Contains(name) &&
            !Excluded.Any(id => path.Contains(id, StringComparison.OrdinalIgnoreCase));
    }

    internal static void DemandPath(string path)
    {
        if (!AllowedPath(path) || !File.Exists(path) ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw new InvalidOperationException("仅支持已确认的本地独立应用。系统、公共宿主、代理和余迹自身不可操作。");

        // Reject aliases and links, including links in parent directories.
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("程序路径包含重定向，无法安全确认目标。");

        var version = FileVersionInfo.GetVersionInfo(path);
        var original = Path.GetFileNameWithoutExtension(version.OriginalFilename ?? "");
        if (ProtectedNames.Contains(original) ||
            Excluded.Any(id => (version.OriginalFilename + " " + version.ProductName).Contains(id, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("该程序属于共享组件或受保护应用。");
    }
}

/// <summary>Keep one kernel object open through validation and operation to prevent PID reuse.</summary>
internal sealed class VerifiedProcess : IDisposable
{
    private readonly SafeProcessHandle _handle;
    private readonly int _pid;
    private VerifiedProcess(int pid, SafeProcessHandle handle) => (_pid, _handle) = (pid, handle);

    internal static VerifiedProcess Open(ActionTarget target, bool terminate = false)
    {
        if (target.Pid <= 4 || target.Pid == Environment.ProcessId || target.StartTimeUtc.Ticks <= 0 ||
            !TargetPolicy.AllowedPath(target.ExePath))
            throw new InvalidOperationException("请选择当前用户已确认的独立程序，无法操作系统、代理、共享组件或余迹自身。");

        const uint QueryAndWait = 0x00101000, Terminate = 0x0001;
        var handle = OpenProcess(QueryAndWait | (terminate ? Terminate : 0), false, target.Pid);
        try
        {
            if (handle.IsInvalid) throw new InvalidOperationException("无法打开目标，程序可能已退出或权限受限。");
            if (!GetProcessTimes(handle, out long fileTime, out _, out _, out _) ||
                !Matches(fileTime, target.StartTimeUtc))
                throw new InvalidOperationException("进程身份已变化，请刷新后重新确认。");

            var path = new StringBuilder(32768);
            uint count = (uint)path.Capacity;
            if (!QueryFullProcessImageNameW(handle, 0, path, ref count) ||
                !string.Equals(target.ExePath, path.ToString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("进程路径与原记录不符或无法读取。");
            if (!ProcessIdToSessionId(target.Pid, out var session) || session == 0 ||
                !ProcessIdToSessionId(Environment.ProcessId, out var self) || session != self ||
                !IsProcessCritical(handle, out var critical) || critical)
                throw new InvalidOperationException("无法确认程序属于当前桌面会话中的非关键进程。");

            RequireCurrentUser(handle);
            TargetPolicy.DemandPath(path.ToString());
            if (WaitForSingleObject(handle, 0) != WaitTimeout) throw new InvalidOperationException("程序已退出。");
            return new(target.Pid, handle);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static bool Matches(long creationFileTime, DateTime observedUtc) =>
        DateTime.FromFileTimeUtc(creationFileTime).Ticks ==
        (observedUtc.Kind == DateTimeKind.Local ? observedUtc.ToUniversalTime().Ticks : observedUtc.Ticks);

    internal static void RequireCurrentUser(SafeProcessHandle handle)
    {
        if (!OpenProcessToken(handle, 0x0008, out var token))
            throw new InvalidOperationException("无法验证程序所属用户。");
        using (token)
        using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
        using (var current = WindowsIdentity.GetCurrent())
        {
            if (current.User == null || owner.User == null || !current.User.Equals(owner.User))
                throw new InvalidOperationException("不能操作其他用户的程序。");
        }
    }

    internal ActionResult Close(bool force)
    {
        if (force)
        {
            if (!TerminateProcess(_handle, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        else
        {
            using var p = Process.GetProcessById(_pid);
            var hwnd = p.MainWindowHandle;
            if (hwnd == 0 || !IsWindowEnabled(hwnd) || GetWindowThreadProcessId(hwnd, out var owner) == 0 ||
                owner != _pid || WaitForSingleObject(_handle, 0) != WaitTimeout)
                return new(false, "未找到可关闭的主窗口。请使用应用托盘菜单正常退出。");
            if (!PostMessageW(hwnd, 0x0010, 0, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return WaitForSingleObject(_handle, 2500) == 0
            ? new(true, force ? "已确认所选进程结束。" : "已确认所选进程退出。")
            : new(false, force ? "尚未确认进程结束，请稍后复查。" : "已发送关闭请求，进程尚未退出。请检查保存提示或托盘图标。");
    }

    public void Dispose() => _handle.Dispose();

    private const uint WaitTimeout = 258;
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(int pid, out uint session);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle h, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle h, uint flags, StringBuilder value, ref uint length);
    [DllImport("kernel32.dll")] private static extern bool IsProcessCritical(SafeProcessHandle process, out bool critical);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle h, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle h, uint exitCode);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int processId);
    [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);
}
