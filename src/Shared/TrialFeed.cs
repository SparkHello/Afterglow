using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Afterglow.Shared;

public sealed record TrialHealth(string Message, bool Busy = false, bool Verified = false,
    long TcpCheckBytes = 0, long UdpCheckBytes = 0, int? ExitCode = null);

/// <summary>The unprivileged reader owns the pipe. There is no reconnect or automatic elevation.</summary>
public sealed class TrialFeed : IDisposable
{
    public const int TcpPayload = 2 * 1024 * 1024, UdpPayload = 256 * 1024;
    readonly object gate = new();
    readonly TrafficClient buffer = new(); // Start is deliberately never called here
    CancellationTokenSource? life;
    Task? reader;
    bool disposed;
    volatile TrialHealth state = new("未开启应用流量");
    public TrialHealth Health => state;
    public bool StopRequested { get { lock (gate) return life?.IsCancellationRequested == true; } }
    public TrafficFrame Drain()
    {
        var frame = buffer.Drain();
        var info = state;
        return !info.Verified ? frame with { Status = info.Message, Available = false, Incomplete = true }
            : frame;
    }
    public bool Start()
    {
        lock (gate)
        {
            if (disposed || reader is { IsCompleted: false }) return false;
            buffer.Drain();
            life?.Dispose();
            life = new();
            state = new("等待系统授权", true);
            reader = Task.Run(() => RunAsync(life.Token));
            return true;
        }
    }
    public Task StopAsync()
    {
        lock (gate)
        {
            if (reader is { IsCompleted: false }) { life?.Cancel(); return reader; }
            return Task.CompletedTask;
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            var task = StopAsync();
            var source = life;
            _ = task.ContinueWith(_ => { source?.Dispose(); buffer.Dispose(); }, TaskScheduler.Default);
        }
    }
    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle, out int pid);
    internal static NamedPipeServerStream OpenInput(Guid nonce)
    {
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        using var user = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new(user.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.Write | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create("Afterglow.Trial." + nonce.ToString("N"), PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 65536, 0, acl);
    }
    internal static FileStream OpenVerifiedFile(string file, string? pin)
    {
        if (pin?.Length != 64 || !File.Exists(file)) throw new InvalidDataException();
        var locked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!string.Equals(pin, Convert.ToHexString(SHA256.HashData(locked)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            return locked;
        }
        catch { locked.Dispose(); throw; }
    }
    async Task RunAsync(CancellationToken token)
    {
        Process? helper = null;
        NamedPipeServerStream? pipe = null;
        string reason = "采集连接中断";
        int? exit = null;
        try
        {
            using var current = Process.GetCurrentProcess();
            var started = current.StartTime.ToUniversalTime().Ticks;
            var nonce = Guid.NewGuid();
            pipe = OpenInput(nonce);
            var path = Path.Combine(AppContext.BaseDirectory, "Afterglow.Probe.exe");
            var pin = Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(x => x.Key == "ProbeHash")?.Value;
            using var file = OpenVerifiedFile(path, pin);
            token.ThrowIfCancellationRequested();
            helper = Process.Start(new ProcessStartInfo(path, $"{nonce:N} {current.Id} {started}")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory
            }) ?? throw new IOException();
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(18000);
                await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            }
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid) || pid != helper.Id)
                throw new UnauthorizedAccessException();
            async Task<TrafficFrame> Read()
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(6500);
                var frame = await TrafficWire.ReadAsync(pipe, timeout.Token).ConfigureAwait(false);
                if (!frame.Available)
                {
                    reason = frame.Status.Contains("重试") ? "系统网络事件不可用" : frame.Status;
                    throw new IOException();
                }
                return frame;
            }
            await Read();
            state = new("正在自检本机收发", true);
            var tcp = await Check(true, Read, started, token);
            state = state with { TcpCheckBytes = tcp };
            var udp = await Check(false, Read, started, token);
            state = state with { UdpCheckBytes = udp };
            if (!Pass(tcp, TcpPayload) || !Pass(udp, UdpPayload))
            {
                reason = "本机流量自检未通过";
                return;
            }
            state = state with { Message = "流量自检通过", Verified = true };
            while (!token.IsCancellationRequested)
            {
                var frame = await Read();
                buffer.Push(frame with { Rows = frame.Rows.Where(x => x.Pid != current.Id || x.StartUtcTicks != started).ToArray() });
            }
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { reason = "已取消授权"; }
        catch (InvalidDataException) { reason = "助手文件或版本不匹配"; }
        catch (UnauthorizedAccessException) { reason = "未能验证临时助手"; }
        catch (OperationCanceledException) { reason = "采集连接超时"; }
        catch (SocketException) { reason = "本机回环自检不可用"; }
        catch (IOException) { }
        catch (Exception e) { reason = "助手未能运行 · " + e.GetType().Name; }
        finally
        {
            var stopping = token.IsCancellationRequested;
            state = state with { Message = stopping ? "正在停止助手" : reason, Verified = false };
            // The helper discovers loss of its read-only consumer when its pipe
            // closes. Close the server end before waiting, otherwise a graceful
            // stop always hits the timeout while the helper waits for more data.
            if (pipe != null) { try { pipe.Dispose(); } catch { } }
            if (helper != null)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(9000);
                    await helper.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    exit = helper.ExitCode;
                }
                catch (Exception)
                {
                    // A failed apphost or an interrupted native trace start can
                    // outlive the wait. It is our own verified helper, so end that
                    // exact process instead of leaving an orphan behind.
                    try
                    {
                        if (!helper.HasExited)
                        {
                            helper.Kill();
                            exit = helper.WaitForExit(3000) ? helper.ExitCode : null;
                        }
                    }
                    catch (Exception) { }
                }
                helper.Dispose();
            }
            if (pipe != null) { try { pipe.Dispose(); } catch { } }
            if (stopping) reason = "已停止应用流量";
            if (helper != null && exit == null || exit == 22) reason = "助手停止状态待核实";
            if (exit == 21) reason = "已达两小时上限";
            if (exit is 11 or 12 or 13 or 14) reason = "助手启动检查失败";
            if (!stopping && exit.HasValue && reason is "采集连接超时" or "采集连接中断")
                reason = $"临时助手未能启动（退出码 {exit}）";
            state = state with { Message = reason, Busy = false, ExitCode = exit };
            buffer.Push(TrafficFrame.Offline(reason));
        }
    }

    internal static bool Pass(long count, int expected) => count >= expected * .98 && count <= expected * 1.10;
    static async Task<long> Check(bool tcp, Func<Task<TrafficFrame>> read, long started, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(6000);
        await SendLocal(tcp, timeout.Token);
        long seen = 0;
        for (var n = 0; n < 6; n++)
        {
            var frame = await read();
            if (frame.Incomplete) return -1;
            seen += frame.Rows.Where(x => x.Pid == Environment.ProcessId && x.StartUtcTicks == started)
                .Sum(x => x.LoopbackSent);
            if (seen >= (tcp ? TcpPayload : UdpPayload) * .98) break;
        }
        return seen;
    }
    internal static async Task SendLocal(bool tcp, CancellationToken token)
    {
        // Only loopback sockets owned by this process. No names, files, DNS or external tests.
        if (tcp)
        {
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start(1);
            using var tx = new TcpClient(AddressFamily.InterNetwork);
            await tx.ConnectAsync((IPEndPoint)server.LocalEndpoint, token);
            using var rx = await server.AcceptTcpClientAsync(token);
            if (!tx.Client.LocalEndPoint!.Equals(rx.Client.RemoteEndPoint)) throw new IOException();
            var send = tx.GetStream().WriteAsync(new byte[TcpPayload], token);
            await rx.GetStream().ReadExactlyAsync(new byte[TcpPayload], token);
            await send;
        }
        else
        {
            using var rx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var tx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            tx.Connect((IPEndPoint)rx.Client.LocalEndPoint!);
            rx.Connect((IPEndPoint)tx.Client.LocalEndPoint!);
            var payload = new byte[2048];
            for (int i = 0; i < UdpPayload / payload.Length; i++)
            {
                await tx.SendAsync(payload.AsMemory(), token);
                if ((await rx.ReceiveAsync(token)).Buffer.Length != payload.Length) throw new IOException();
            }
        }
    }
}
