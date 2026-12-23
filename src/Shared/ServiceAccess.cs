using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Afterglow.Shared;

internal static class ServiceAccess
{
    private const int ManagerConnect = 1, Query = 4, Start = 16, Stopped = 1, Running = 4;
    private const int AlreadyRunning = 1056;

    internal static void EnsureRunning()
    {
        using var service = Open(Query | Start);
        VerifyInstallation();
        var state = Inspect(service);
        if (state.State == Stopped && !StartServiceW(service, 0, 0))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != AlreadyRunning) throw new Win32Exception(error);
        }
    }

    private static void VerifyInstallation()
    {
        // Only request our own installation, never an unrelated service with a matching name.
        using var user = WindowsIdentity.GetCurrent();
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var marker = machine.OpenSubKey(@"SOFTWARE\Afterglow\Install");
        using var service = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + TrafficWire.ServiceName);
        var owner = user.User?.Value;
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Afterglow");
        string command = $"\"{Path.Combine(expected, "Afterglow.Agent.exe")}\" --owner {owner}";
        if (owner is null || !string.Equals(Environment.ProcessPath, Path.Combine(expected, "Afterglow.exe"), StringComparison.OrdinalIgnoreCase)
            || marker?.GetValue("PackageId") as string != "Afterglow-15C73C1A-5B97-4E07-A379-9BA0D2E1C476"
            || marker.GetValue("OwnerSID") as string != owner
            || !string.Equals(service?.GetValue("ImagePath") as string, command, StringComparison.OrdinalIgnoreCase)
            || service!.GetValue("Start") is not 3 || service.GetValue("Type") is not 0x10
            || !string.Equals(service.GetValue("ObjectName") as string, "LocalSystem", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
    }

    internal static bool IsOurService(SafePipeHandle pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe, out int pid) || pid <= 0) return false;
        using var service = Open(Query);
        var state = Inspect(service);
        return state.Pid == pid && state.State == Running;
    }

    private static ServiceHandle Open(int access)
    {
        using var manager = OpenSCManagerW(null, null, ManagerConnect);
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var service = OpenServiceW(manager, TrafficWire.ServiceName, access);
        if (service.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return service;
    }

    private static ServiceStatus Inspect(ServiceHandle service)
    {
        if (!QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return status;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        internal int Type, State, ControlsAccepted, Win32ExitCode, SpecificExitCode, CheckPoint, WaitHint, Pid, Flags;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ServiceHandle OpenSCManagerW(string? server, string? database, int access);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, int access);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool StartServiceW(ServiceHandle service, int count, nint args);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, int level, out ServiceStatus status, int size, out int needed);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint service);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
}
