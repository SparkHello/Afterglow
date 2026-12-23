using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Afterglow.Actions;
using Afterglow.Limiter;
using Microsoft.Win32;
using LimiterEntry = Afterglow.Limiter.Program;

// No registry writes, UAC, WFP changes, or process mutations. Only in-memory protocol and policy checks.
int assertions = 0;
void Require(bool ok, string description)
{
    if (!ok) throw new Exception(description);
    assertions++;
}

const string exe = @"C:\Program Files\Example Drive\Drive.exe";
const string command = "\""+exe+"\" --tray";
Require(TargetPolicy.AllowedPath(exe), "normal direct executable");
foreach (var rejected in new[]
{
    "", "example.exe", @"..\test.exe", @"C:\app\..\host.exe", @"\\host\share\test.exe",
    @"C:\Apps\Clash\app.exe", @"C:\Apps\verge-mihomo.exe", @"C:\Apps\Afterglow.Agent.exe",
    @"C:\Apps\dotnet.exe", @"C:\Apps\msedgewebview2.exe", @"C:\Apps\svchost.exe",
    @"C:\Apps\cmd.exe", @"C:\Apps\file.exe:other.exe", Path.Combine(Environment.SystemDirectory, "notepad.exe")
})
    Require(!TargetPolicy.AllowedPath(rejected), "exclude " + rejected);
var now = DateTime.UtcNow;
Require(VerifiedProcess.Matches(now.ToFileTimeUtc(), now), "exact process identity");
Require(!VerifiedProcess.Matches(now.ToFileTimeUtc(), now.AddTicks(1)), "reused PID");
Require(!ManualActions.Check(new ActionTarget(Environment.ProcessId, now, exe)).Success, "self exclusion");
Require(!NetworkLease.TrustedInstallation(@"C:\Downloads\Afterglow.exe", out _), "untrusted UI path");
Require(StartupManager.Executable(command) == exe, "quoted direct target");
Require(StartupManager.Executable(exe) is null, "ambiguous unquoted path");
Require(StartupManager.Executable("\"" + exe + "\"suffix") is null, "invalid command boundary");

var data = new MemoryValues();
const string name = "Example";
var original = new StartupManager.Value(command, RegistryValueKind.ExpandString);
data.Write(false, name, original);
var row = StartupManager.Describe(data, name)!;
Require(StartupManager.Transfer(data, row, false).Success, "disable");
Require(data.Get(true, name) == original && data.Get(false, name) is null, "preserve command and kind");
var off = StartupManager.Describe(data, name)!;
Require(off.Disabled && StartupManager.Transfer(data, off, true).Success, "restore");
Require(data.Get(false, name) == original && data.Get(true, name) is null, "restored exactly");
data.Write(true, name, original);
var restored = StartupManager.Describe(data, name)!;
Require(restored.Reactivated && !restored.Conflict, "detect reactivation");
Require(StartupManager.Transfer(data, restored, false).Success, "disable reactivated entry");
data.Write(false, name, original with { Command = command + " --different" });
Require(!StartupManager.Transfer(data, off, true).Success, "refuse stale selection");
var conflict = StartupManager.Describe(data, name)!;
Require(conflict.Conflict && conflict.Reactivated && !StartupManager.Transfer(data, conflict, false).Success, "never overwrite conflict");
Require(data.Get(true, name) == original && data.Get(false, name) != original, "stored original retained");

Require(WfpSession.SupportedLayout, "Windows x64 WFP native layout");
Require(WfpSession.Layers.Distinct().Count() == 4, "v4 + v6, inbound + outbound");
var testSid = new SecurityIdentifier("S-1-5-21-111-222-333-1001");
var desc = new RawSecurityDescriptor(WfpSession.UserDescriptor(testSid), 0);
Require(desc.DiscretionaryAcl is { Count: 1 } acl && acl[0] is CommonAce
    { AccessMask: 1, AceQualifier: AceQualifier.AccessAllowed } ace &&
    ace.SecurityIdentifier.Equals(testSid), "only selected owner matches WFP filter");

static MemoryStream Packet(string path, int minutes, int? size = null)
{
    var ms = new MemoryStream();
    using var write = new BinaryWriter(ms, Encoding.UTF8, true);
    write.Write(42);
    write.Write(DateTime.UtcNow.Ticks);
    write.Write(minutes);
    var bytes = Encoding.UTF8.GetBytes(path);
    write.Write(size ?? bytes.Length);
    write.Write(bytes);
    ms.Position = 0;
    return ms;
}
var request = await LimiterEntry.ReadRequestAsync(Packet(exe, 5), default);
Require(request.Target.ExePath == exe && request.Minutes == 5, "valid request");
foreach (var invalid in new[] { Packet(exe,0), Packet(exe,61), Packet(exe,1,int.MaxValue),
    Packet(exe,1,-1), Packet(@"C:\Apps\mihomo.exe", 10), Packet("example", 10, 400) })
{
    bool rejected = false;
    try { await LimiterEntry.ReadRequestAsync(invalid, default); }
    catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { rejected = true; }
    Require(rejected, "reject malformed request");
}

Console.WriteLine($"PASS {assertions} actions checks, no administrator actions or system writes.");

sealed class MemoryValues : StartupManager.IValues
{
    private readonly Dictionary<(bool, string), StartupManager.Value> _data = new();
    public StartupManager.Value? Get(bool backup, string name) => _data.GetValueOrDefault((backup, name));
    public void Write(bool backup, string name, StartupManager.Value value) => _data[(backup, name)] = value;
    public void Delete(bool backup, string name) => _data.Remove((backup, name));
}
