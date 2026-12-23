using System.ComponentModel;

namespace Afterglow.Actions;

/// <summary>Immutable identity captured by the monitor. The file path must be absolute.</summary>
public sealed record ActionTarget(int Pid, DateTime StartTimeUtc, string ExePath)
{
    public ActionTarget(int pid, long startUtcTicks, string exePath)
        : this(pid, new DateTime(startUtcTicks, DateTimeKind.Utc), exePath) { }
}

public sealed record ActionResult(bool Success, string Message)
{
    internal static ActionResult Fail(Exception ex) =>
        new(false, ex is Win32Exception { NativeErrorCode: 1223 } ? "已取消管理员授权，未启用限制。" :
            ex is UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 } ? "权限不足，未能完成操作。" :
            ex.Message);
}

/// <summary>Run entry managed only in HKCU. A conflicting edit must be reconciled manually.</summary>
public sealed record StartupEntry(string Name, string Command, string ExePath, bool Disabled, bool Conflict)
{
    public bool Reactivated { get; internal init; }
    internal Microsoft.Win32.RegistryValueKind Kind { get; init; }
}

/// <summary>
/// The UI must obtain separate, explicit consent before every mutating call.
/// Never invoke actions from a rule, collector, imported report or command line.
/// </summary>
public static class ManualActions
{
    public static ActionResult Check(ActionTarget target)
    {
        try
        {
            using var process = VerifiedProcess.Open(target);
            return new(true, "已核对当前会话、用户、程序路径和进程启动时间。");
        }
        catch (Exception e) { return ActionResult.Fail(e); }
    }

    public static Task<ActionResult> CloseAsync(ActionTarget target, bool force) => Task.Run(() =>
    {
        try
        {
            using var process = VerifiedProcess.Open(target, force);
            return process.Close(force);
        }
        catch (Exception e) { return ActionResult.Fail(e); }
    });

    public static IReadOnlyList<StartupEntry> Startups() => StartupManager.Read();

    public static ActionResult SetStartup(StartupEntry entry, bool enabled)
    {
        try { return StartupManager.Change(entry, enabled); }
        catch (Exception e) { return ActionResult.Fail(e); }
    }

    /// <summary>Only this explicit action can initiate a UAC prompt.</summary>
    public static Task<(ActionResult Result, NetworkLease? Lease)> LimitAsync(ActionTarget target, int minutes) =>
        NetworkLease.StartAsync(target, minutes);

    /// <summary>Disconnect all owned sessions. Each child also watches for parent termination.</summary>
    public static void RestoreAll() => NetworkLease.StopAll();
}
