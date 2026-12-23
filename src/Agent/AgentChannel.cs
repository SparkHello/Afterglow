using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Afterglow.Shared;
using Microsoft.Win32.SafeHandles;

namespace Afterglow.Agent;

internal static class AgentChannel
{
    public static NamedPipeServerStream Create(SecurityIdentifier owner, string pipeName = TrafficWire.PipeName)
    {
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.Read | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            0, 32 * 1024, acl);
    }

    public static async Task ServeAsync(NamedPipeServerStream pipe, SecurityIdentifier owner, CancellationToken stop)
    {
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
        }
        var handle = pipe.SafePipeHandle;
        if (!GetNamedPipeClientProcessId(handle, out int pid) || !GetNamedPipeClientSessionId(handle, out int session)
            || session <= 0 || pid <= 0 || !ProcessIdentity.IsClient(pid, session, owner))
            return;

        using var collector = new NetworkTrace();
        var health = collector.Start();
        await SendAsync(pipe, health, [], stop).ConfigureAwait(false);
        if (health != TrafficHealth.Ok) return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
        {
            var data = collector.Collect(session, owner);
            await SendAsync(pipe, data.Health, data.Rows, stop).ConfigureAwait(false);
            if (data.Health > TrafficHealth.Incomplete) return;
        }
    }

    private static async Task SendAsync(NamedPipeServerStream pipe, TrafficHealth health,
        IReadOnlyList<TrafficRow> rows, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        await pipe.WriteAsync(TrafficWire.Encode(health, rows), deadline.Token).ConfigureAwait(false);
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out int session);
}
