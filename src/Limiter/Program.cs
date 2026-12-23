using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Afterglow.Actions;
using Microsoft.Win32.SafeHandles;

namespace Afterglow.Limiter;

internal static class Program
{
    // No standalone command mode. A controller can request exactly one timed restriction.
    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 1 || !Guid.TryParseExact(args[0], "N", out _)) return 2;
        try
        {
            using var current = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator)) return 2;
            using var pipe = new NamedPipeClientStream(".", "Afterglow-Limit-" + args[0],
                PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(8000);
            using var controller = VerifyController(pipe.SafePipeHandle);
            WfpSession session;
            int minutes;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var request = await ReadRequestAsync(pipe, timeout.Token);
                minutes = request.Minutes;
                using var target = VerifiedProcess.Open(request.Target);
                if (controller.HasExited) return 3;
                session = WfpSession.Restrict(request.Target.ExePath, current.User!);
            }
            catch (Exception e)
            {
                var fail = new byte[9];
                fail[0] = (byte)(e is WfpException ? 3 : 2);
                if (e is WfpException we) BitConverter.TryWriteBytes(fail.AsSpan(1), we.Code);
                await pipe.WriteAsync(fail);
                return 4;
            }
            using (session)
            {
                var lifetime = TimeSpan.FromMinutes(minutes);
                var expires = DateTime.UtcNow.Add(lifetime);
                var status = new byte[9];
                status[0] = 1;
                BitConverter.TryWriteBytes(status.AsSpan(1), expires.Ticks);
                await pipe.WriteAsync(status);

                // A release byte, pipe EOF, parent exit, timeout or error all take the same cleanup path.
                using var lifetimeToken = new CancellationTokenSource();
                var restore = pipe.ReadAsync(new byte[1], lifetimeToken.Token).AsTask();
                var exit = controller.WaitForExitAsync(lifetimeToken.Token);
                try
                {
                    while (DateTime.UtcNow < expires && lifetime > TimeSpan.Zero)
                    {
                        var delay = lifetime < TimeSpan.FromSeconds(5) ? lifetime : TimeSpan.FromSeconds(5);
                        var tick = Task.Delay(delay, lifetimeToken.Token);
                        if (await Task.WhenAny(restore, exit, tick) != tick) break;
                        lifetime -= delay;
                    }
                }
                finally { lifetimeToken.Cancel(); }
            }

            await pipe.WriteAsync(new byte[] { session.ClosedCleanly ? (byte)1 : (byte)0 });
            return session.ClosedCleanly ? 0 : 5;
        }
        catch { return 6; }
    }

    internal static async Task<(ActionTarget Target, int Minutes)> ReadRequestAsync(Stream pipe, CancellationToken token)
    {
        byte[] prefix = new byte[20];
        await pipe.ReadExactlyAsync(prefix, token);
        int pid = BitConverter.ToInt32(prefix);
        long start = BitConverter.ToInt64(prefix, 4);
        int minutes = BitConverter.ToInt32(prefix, 12);
        int size = BitConverter.ToInt32(prefix, 16);
        if (pid <= 4 || start < DateTime.UnixEpoch.Ticks || start > DateTime.MaxValue.Ticks ||
            minutes is < 1 or > 60 || size is < 7 or > 98304)
            throw new InvalidDataException();
        byte[] path = new byte[size];
        await pipe.ReadExactlyAsync(path, token);
        string exe = new UTF8Encoding(false, true).GetString(path);
        if (!TargetPolicy.AllowedPath(exe)) throw new InvalidDataException();
        return (new ActionTarget(pid, start, exe), minutes);
    }

    private static Process VerifyController(SafePipeHandle pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe, out int pid) || pid <= 4 || pid == Environment.ProcessId)
            throw new InvalidDataException();
        var controller = Process.GetProcessById(pid);
        try
        {
            VerifiedProcess.RequireCurrentUser(controller.SafeHandle);
            using var self = Process.GetCurrentProcess();
            if (controller.HasExited || controller.SessionId != self.SessionId ||
                !NetworkLease.TrustedInstallation(controller.MainModule?.FileName, out var expected) ||
                !string.Equals(expected, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            return controller;
        }
        catch { controller.Dispose(); throw; }
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
}
