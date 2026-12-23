using System.Runtime.InteropServices;
using System.Security.Principal;
using Afterglow.Shared;

namespace Afterglow.Agent;

/// <summary>SCM-only, demand-start, one process per connection. Never runs an interactive collector.</summary>
internal static class Program
{
    private const uint OwnProcess = 0x10, StartPending = 2, Running = 4, StopPending = 3, Stopped = 1;
    private static readonly CancellationTokenSource Stop = new();
    private static readonly HandlerDelegate Handler = HandleControl;
    private static readonly ServiceMainDelegate Entry = Run;
    private static nint _statusHandle;
    private static SecurityIdentifier _owner = null!;

    public static int Main(string[] args)
    {
        if (args is not ["--owner", var sid] || !Environment.Is64BitProcess) return 87;
        try
        {
            _owner = new SecurityIdentifier(sid);
            // IsAccountSid() covers AD/local accounts, but not Entra (S-1-12-1-A-B-C-D).
            bool local = _owner.Value.StartsWith("S-1-5-21-", StringComparison.Ordinal) && _owner.IsAccountSid();
            bool entra = _owner.Value.StartsWith("S-1-12-1-", StringComparison.Ordinal) && _owner.BinaryLength == 28;
            if (!local && !entra) return 87;
        }
        catch (ArgumentException) { return 87; }
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem) return 5;
        ServiceTableEntry[] table = [new() { Name = TrafficWire.ServiceName, Main = Entry }, default];
        return StartServiceCtrlDispatcherW(table) ? 0 : Marshal.GetLastPInvokeError();
    }

    private static void Run(uint argc, nint argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerExW(TrafficWire.ServiceName, Handler, 0);
        if (_statusHandle == 0) return;
        Notify(StartPending);
        uint result = 0;
        try
        {
            using var channel = AgentChannel.Create(_owner);
            Notify(Running);
            AgentChannel.ServeAsync(channel, _owner, Stop.Token).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Normal shutdown, client exit or service start without a matching subscriber.
        }
        catch (Exception) { result = 1359; }
        finally { Notify(Stopped, result); }
    }

    private static void Notify(uint state, uint error = 0)
    {
        var status = new Status
        {
            Type = OwnProcess, State = state, Accepted = state == Running ? 5U : 0,
            ExitCode = error, WaitHint = state is StartPending or StopPending ? 10_000U : 0
        };
        SetServiceStatus(_statusHandle, ref status);
    }

    private static uint HandleControl(uint control, uint eventType, nint data, nint context)
    {
        if (control is 1 or 5) // SERVICE_CONTROL_STOP, SERVICE_CONTROL_SHUTDOWN
        {
            Notify(StopPending);
            Stop.Cancel();
            return 0;
        }
        return control == 4 ? 0U : 120U;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        public string? Name;
        public ServiceMainDelegate? Main;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Type, State, Accepted, ExitCode, SpecificExit, Checkpoint, WaitHint;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainDelegate(uint argc, nint argv);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint HandlerDelegate(uint control, uint eventType, nint data, nint context);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool StartServiceCtrlDispatcherW([In] ServiceTableEntry[] table);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint RegisterServiceCtrlHandlerExW(string serviceName, HandlerDelegate handler, nint context);
    [DllImport("advapi32.dll")]
    private static extern bool SetServiceStatus(nint handle, ref Status status);
}
