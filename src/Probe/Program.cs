using Afterglow.Agent;
using Afterglow.Shared;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Afterglow.Probe;

// No commands, paths, process filters or log file names can be supplied by the subscriber.
// A single local consumer owns the lifetime. Broken pipe, parent exit and timeout all stop ETW.
internal static class Program
{
    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int serverId);

    static async Task<int> Main(string[] args)
    {
        if (args.Length != 3 || !Guid.TryParseExact(args[0], "N", out var key) ||
            !int.TryParse(args[1], out var id) || id <= 4 || !long.TryParse(args[2], out var start)) return 11;
        try
        {
            using var self = Process.GetCurrentProcess();
            using var parent = Process.GetProcessById(id);
            var owner = ProcessIdentity.TrialOwner(id, start, self.SessionId);
            if (owner == null || parent.HasExited) return 12;
            using var pipe = new NamedPipeClientStream(".", "Afterglow.Trial." + key.ToString("N"), PipeDirection.Out,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            await pipe.ConnectAsync(12000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != id || parent.HasExited) return 13;
            using var life = new CancellationTokenSource(TimeSpan.FromHours(2));
            var trace = new NetworkTrace();
            int code = 0;
            bool started = false;
            try
            {
                var health = trace.Start();
                started = health == TrafficHealth.Ok;
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                do
                {
                    if (parent.HasExited) break;
                    var flow = started ? trace.Collect(self.SessionId, owner) : (Health: health, Rows: Array.Empty<TrafficRow>() as IReadOnlyList<TrafficRow>);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    await pipe.WriteAsync(TrafficWire.Encode(flow.Health, flow.Rows), deadline.Token);
                    if (flow.Health > TrafficHealth.Incomplete)
                    {
                        code = trace.NativeError == 0 ? 20 : (int)trace.NativeError + 1000;
                        break;
                    }
                } while (await timer.WaitForNextTickAsync(life.Token));
            }
            catch (IOException) { } // the read-only subscriber disconnected
            catch (OperationCanceledException) { if (life.IsCancellationRequested) code = 21; }
            finally { trace.Dispose(); }
            return started && !trace.StopVerified ? 22 : code;
        }
        catch (Exception) { return 14; }
    }
}
