using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Afterglow.Actions;

/// <summary>A single, confirmed restriction owned by this UI instance. Disposing restores networking.</summary>
public sealed class NetworkLease : IDisposable
{
    private static readonly ConcurrentDictionary<string, NetworkLease> Live = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Starting = new(1, 1);
    private static int _generation;
    private readonly NamedPipeServerStream _channel;
    private readonly TaskCompletionSource<bool> _complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _released;
    public ActionTarget Target { get; }
    public DateTime ExpiresAt { get; }
    public bool Active => !_complete.Task.IsCompleted;

    private NetworkLease(ActionTarget target, DateTime expiresAt, NamedPipeServerStream channel)
    {
        Target = target;
        ExpiresAt = expiresAt;
        _channel = channel;
    }

    internal static async Task<(ActionResult Result, NetworkLease? Lease)> StartAsync(ActionTarget target, int minutes)
    {
        if (minutes is < 1 or > 60) return (new(false, "限时断网需设置为 1 至 60 分钟。"), null);
        if (!await Starting.WaitAsync(0).ConfigureAwait(false)) return (new(false, "请等待上次授权结束。"), null);
        int generation = Volatile.Read(ref _generation);
        NamedPipeServerStream? server = null;
        try
        {
            var check = ManualActions.Check(target);
            if (!check.Success) return (check, null);
            if (Live.ContainsKey(target.ExePath)) return (new(false, "该程序已有限时限制，请先恢复。"), null);

            if (!TrustedInstallation(Environment.ProcessPath, out string helper))
                return (new(false, "临时断网仅适用于当前桌面用户从开始菜单运行的已安装版。请先安装或修复余迹。"), null);

            string nonce = Guid.NewGuid().ToString("N");
            server = new NamedPipeServerStream("Afterglow-Limit-" + nonce, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var info = new ProcessStartInfo(helper)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(helper)!,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            info.ArgumentList.Add(nonce);
            using var child = await Task.Run(() => Process.Start(info)).ConfigureAwait(false);
            if (child is null) return (new(false, "未启动限网助手。"), null);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await server.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out int client) || client != child.Id ||
                generation != Volatile.Read(ref _generation))
                return (new(false, "启动请求已失效。"), null);

            // Client PID verification precedes sending any data. This channel accepts no unsolicited actions.
            using (var writer = new BinaryWriter(server, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(target.Pid);
                writer.Write(target.StartTimeUtc.Kind == DateTimeKind.Local
                    ? target.StartTimeUtc.ToUniversalTime().Ticks : target.StartTimeUtc.Ticks);
                writer.Write(minutes);
                var bytes = Encoding.UTF8.GetBytes(target.ExePath);
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            var status = new byte[9];
            await server.ReadExactlyAsync(status, timeout.Token).ConfigureAwait(false);
            if (status[0] != 1)
                return (new(false, status[0] == 2
                    ? "已拒绝操作。目标身份、用户或程序路径未通过复核。"
                    : "未启用网络限制。Windows 筛选平台返回 0x" + BitConverter.ToUInt32(status, 1).ToString("X8") + "。"), null);

            var lease = new NetworkLease(target, new DateTime(BitConverter.ToInt64(status, 1), DateTimeKind.Utc).ToLocalTime(), server);
            if (!Live.TryAdd(target.ExePath, lease)) return (new(false, "该程序已有临时限制。"), null);
            server = null;
            _ = lease.ObserveAsync();
            if (generation != Volatile.Read(ref _generation))
            {
                lease.Dispose();
                return (new(false, "已撤销本次限制请求。"), null);
            }
            return (new(true, "已安装临时网络限制。请复查实际流量，既有连接可能稍后才中断。"), lease);
        }
        catch (OperationCanceledException) { return (new(false, "未能确认限网助手状态，已关闭控制通道。"), null); }
        catch (EndOfStreamException) { return (new(false, "限网助手未能确认目标或授权，请检查是否为同一用户。"), null); }
        catch (Exception ex) { return (ActionResult.Fail(ex), null); }
        finally
        {
            server?.Dispose();
            Starting.Release();
        }
    }

    internal static bool TrustedInstallation(string? controller, out string helper)
    {
        const string package = "Afterglow-15C73C1A-5B97-4E07-A379-9BA0D2E1C476";
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string root = Path.Combine(pf, "Afterglow");
        string dir = Path.Combine(root, "Limiter");
        helper = Path.Combine(dir, "Afterglow.Limiter.exe");
        if (!Environment.Is64BitProcess || string.IsNullOrEmpty(pf) || controller is null ||
            !string.Equals(controller, Path.Combine(root, "Afterglow.exe"), StringComparison.OrdinalIgnoreCase))
            return false;
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var marker = machine.OpenSubKey(@"SOFTWARE\Afterglow\Install");
        using var user = WindowsIdentity.GetCurrent();
        if (marker is null || marker.GetValue("PackageId") as string != package ||
            user.User is null || marker.GetValue("OwnerSID") as string != user.User.Value)
            return false;
        foreach (string path in new[] { pf, root, controller, dir, helper })
            if ((!File.Exists(path) && !Directory.Exists(path)) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return false;
        return true;
    }

    private async Task ObserveAsync()
    {
        bool restored = false;
        try
        {
            var ack = new byte[1];
            restored = await _channel.ReadAsync(ack).ConfigureAwait(false) == 1 && ack[0] == 1;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            Live.TryRemove(Target.ExePath, out _);
            _channel.Dispose();
            _complete.TrySetResult(restored);
        }
    }

    public async Task<ActionResult> RestoreAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0 && Active)
        {
            try { await _channel.WriteAsync(new byte[] { 0 }).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            { _channel.Dispose(); }
        }
        try
        {
            return await _complete.Task.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false)
                ? new(true, "余迹的临时网络限制已解除。")
                : new(false, "助手已断开，未能复核解除结果。");
        }
        catch (TimeoutException)
        {
            _channel.Dispose();
            return new(false, "已断开控制通道，未收到限网助手的恢复确认。");
        }
    }

    public void Dispose() => _channel.Dispose();

    internal static void StopAll()
    {
        Interlocked.Increment(ref _generation);
        var active = Live.Values.ToArray();
        if (active.Length == 0) return;
        Task.WhenAll(active.Select(x => x.RestoreAsync())).GetAwaiter().GetResult();
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
}
