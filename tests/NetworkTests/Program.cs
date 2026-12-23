using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Security.Principal;
using Afterglow.Agent;
using Afterglow.Shared;

// Synthetic input only. Does not install or start a service/ETW session or send any network traffic.
int checks = 0;
void Check(bool ok, string what)
{
    if (!ok) throw new InvalidOperationException(what);
    Console.WriteLine($"OK {++checks}: {what}");
}
byte[] Event(int pid, uint bytes, string dest, string src)
{
    var left = IPAddress.Parse(dest).GetAddressBytes();
    var right = IPAddress.Parse(src).GetAddressBytes();
    if (left.Length != right.Length) throw new InvalidDataException();
    byte[] data = new byte[12 + 2 * left.Length];
    BinaryPrimitives.WriteInt32LittleEndian(data, pid);
    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), bytes);
    left.CopyTo(data, 8);
    right.CopyTo(data, 8 + left.Length);
    return data;
}
var l = new TrafficLedger();
Guid tcp = TrafficLedger.Tcp, udp = TrafficLedger.Udp;
var v4 = Event(100, 1000, "192.0.2.1", "192.0.2.2");
var v6 = Event(100, 400, "2001:db8::1", "2001:db8::2");
var relay = Event(200, 512, "203.0.113.1", "203.0.113.2");
var loop = Event(100, 150, "127.0.0.1", "127.0.0.2");
var same = Event(100, 100, "192.0.2.4", "192.0.2.4");
var local6 = Event(100, 700, "::1", "2001:db8::1");
var mapped = Event(100, 800, "::ffff:127.1.1.1", "2001:db8::1");
foreach (var provider in new[] { tcp, udp })
{
    l.Observe(provider, 2, 10, 400, v4); l.Observe(provider, 2, 11, 401, v4);
    l.Observe(provider, 2, 26, 402, v6); l.Observe(provider, 2, 27, 403, v6);
    l.Observe(provider, 2, 10, 404, loop); l.Observe(provider, 2, 11, 405, loop);
    l.Observe(provider, 2, 10, 406, same); l.Observe(provider, 2, 26, 407, local6);
    l.Observe(provider, 2, 26, 408, mapped);
    l.Observe(provider, 2, 10, 409, relay);
    l.Observe(provider, 2, 14, 410, v4); // retransmits excluded
    l.Observe(Guid.Empty, 2, 10, 411, v4);
}
ProcessIdentity Resolve(int pid, long stamp) => new(pid, stamp, pid == 200);
var (health, rows) = l.Drain(Resolve);
Check(health == TrafficHealth.Ok && rows.Count == 2, "two process instances");
Check(rows.Single(x=>x.Pid == 100) == new TrafficRow(100, 2800, 2800, 3500, false, 400),
    "TCP + UDP, IPv4 + IPv6 totals; separate loopback and ignore retransmits");
Check(rows.Single(x=>x.Pid == 200) == new TrafficRow(200, 1024, 0, 0, true, 409), "relay separated");
Check(l.Drain(Resolve).Rows.Count == 0, "drain interval reset");
foreach (byte[] invalid in new[] { Array.Empty<byte>(), v4[..10], v6[..40] })
{
    l.Observe(tcp, 2, 26, 411, invalid);
    var frame = l.Drain(Resolve);
    Check(frame.Health == TrafficHealth.Incomplete && frame.Rows.Count == 0, "truncated input marks missing data");
}
l.Observe(udp, 1, 10, 18, v4);
Check(l.Drain(Resolve).Health == TrafficHealth.Incomplete, "unsupported event version");
l.Observe(tcp, 2, 10, 800, v4);
l.Observe(tcp, 2, 10, 500, v4);
Check(l.Drain((pid,time)=>time<600?default:Resolve(pid,time)).Rows.Single().Pid==0, "PID reused after oldest event");

var buffer = TrafficWire.Encode(health, rows);
var value = await TrafficWire.ReadAsync(new MemoryStream(buffer), default);
Check(value.Available && !value.Incomplete && value.Rows.SequenceEqual(rows), "binary IPC round trip");
foreach (int count in new[]{ -1, TrafficWire.MaxRows + 1 })
{
    var corrupt = buffer.ToArray();
    BinaryPrimitives.WriteInt32LittleEndian(corrupt.AsSpan(8), count);
    bool rejected = false;
    try { await TrafficWire.ReadAsync(new MemoryStream(corrupt), default); }
    catch (InvalidDataException) { rejected = true; }
    Check(rejected, "invalid row count rejected");
}
using (var subscriber = new TrafficClient())
{
    Check(!subscriber.Drain().Available, "offline before start");
    subscriber.Push(value);
    subscriber.Push(value);
    subscriber.Push(new TrafficFrame("gap",true,true,[]));
    var frame = subscriber.Drain();
    Check(frame.Incomplete && frame.Rows.Single(r=>r.Pid==100).Sent==5600, "gap flagged without losing prior counts");
    subscriber.Push(new TrafficFrame("ok",true,false,[]));
    Check(!subscriber.Drain().Incomplete, "coverage restored");
}

using var self = Process.GetCurrentProcess();
using var identity = WindowsIdentity.GetCurrent();
var owner = identity.User!;
var now = DateTime.UtcNow.ToFileTimeUtc();
var process = ProcessIdentity.Resolve(self.Id, now, self.SessionId, owner);
Check(process.Pid == self.Id && process.StartUtcTicks == self.StartTime.ToUniversalTime().Ticks, "current PID + process birth checked");
Check(ProcessIdentity.Resolve(self.Id, 1, self.SessionId, owner) == default, "stale PID not used");
Check(ProcessIdentity.Resolve(self.Id, now, self.SessionId+1, owner) == default, "other session identity hidden");
Check(ProcessIdentity.Resolve(self.Id, now, self.SessionId, new(WellKnownSidType.WorldSid,null)) == default, "other user identity hidden");
Check(!ProcessIdentity.IsClient(self.Id,self.SessionId,owner), "untrusted client image rejected");
// A separate random endpoint avoids accidentally connecting to the installed service.
var fixturePipe = "AfterglowTest." + Guid.NewGuid().ToString("N");
using (var server = AgentChannel.Create(owner, fixturePipe))
using (var client = new NamedPipeClientStream(".",fixturePipe,PipeDirection.In,PipeOptions.Asynchronous,TokenImpersonationLevel.Identification))
using (var time = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
{
    var waiting = AgentChannel.ServeAsync(server,owner,time.Token);
    await client.ConnectAsync(time.Token);
    await waiting;
    Check(!time.IsCancellationRequested, "local ACL + rejection of unofficial reader");
}
async Task<TrafficFrame> WaitFor(TrafficClient view, Func<TrafficFrame,bool> ready)
{
    var deadline=Environment.TickCount64+3500;
    do
    {
        var current=view.Drain();
        if (ready(current)) return current;
        await Task.Delay(25);
    } while (Environment.TickCount64<deadline);
    throw new TimeoutException();
}
foreach (var item in new[]{(5,"权限"), (1060,"未安装"), (1058,"禁用")})
{
    using var view=new TrafficClient(fixturePipe, () => throw new System.ComponentModel.Win32Exception(item.Item1), _=>false);
    view.Start();
    var state=await WaitFor(view, frame=>frame.Status.Contains(item.Item2));
    Check(!state.Available && state.Incomplete && state.Rows.Count==0, $"SCM status {item.Item1} reported as unavailable");
}
// Our executable is deliberately not the installed UI. If the real service exists,
// VerifyInstallation must refuse us before StartServiceW can be called.
if (Path.GetFileName(Environment.ProcessPath) != "Afterglow.exe")
{
    using var ordinary=new TrafficClient();
    ordinary.Start();
    var state=await WaitFor(ordinary, frame=>frame.Status.Contains("未安装") || frame.Status.Contains("权限") || frame.Status.Contains("禁用"));
    Check(!state.Available && state.Incomplete, "ordinary Windows SCM lookup, no service start");
}
using (var server=AgentChannel.Create(owner,fixturePipe))
using (var time=new CancellationTokenSource(TimeSpan.FromSeconds(4)))
using (var view=new TrafficClient(fixturePipe, ()=>{}, _=>false))
{
    view.Start();
    await server.WaitForConnectionAsync(time.Token);
    var state=await WaitFor(view, frame=>frame.Status.Contains("权限"));
    Check(!state.Available && state.Incomplete, "client rejects unofficial server");
}
using (var server=AgentChannel.Create(owner,fixturePipe))
using (var time=new CancellationTokenSource(TimeSpan.FromSeconds(4)))
using (var view=new TrafficClient(fixturePipe, ()=>{}, _=>true))
{
    view.Start();
    await server.WaitForConnectionAsync(time.Token);
    await server.WriteAsync(buffer,time.Token);
    var packet=await WaitFor(view, frame=>frame.Available);
    Check(packet.Rows.SequenceEqual(rows),"live IPC synthetic heartbeat");
    view.Dispose();
    bool disconnected=false;
    try
    {
        while(!time.IsCancellationRequested)
        {
            await server.WriteAsync(buffer,time.Token);
            await Task.Delay(30,time.Token);
        }
    }
    catch(IOException){disconnected=true;}
    Check(disconnected && !view.Drain().Available,"pending reader cancellation releases the pipe");
}
using (var server=AgentChannel.Create(owner,fixturePipe))
using (var time=new CancellationTokenSource(TimeSpan.FromSeconds(4)))
using (var view=new TrafficClient(fixturePipe, ()=>{}, _=>true))
{
    view.Start();
    await server.WaitForConnectionAsync(time.Token);
    await server.WriteAsync(buffer,time.Token);
    await WaitFor(view, frame=>frame.Available);
    server.Dispose();
    var packet=await WaitFor(view, frame=>!frame.Available);
    Check(packet.Incomplete, "server disconnect marks coverage interruption");
}
Check(Afterglow.Agent.Program.Main(["--owner","bad sid"]) == 87, "service rejects invalid owner");
if(!identity.IsSystem)
{
    Check(Afterglow.Agent.Program.Main(["--owner", owner.Value]) == 5, "ordinary process cannot run privileged service");
    Check(Afterglow.Agent.Program.Main(["--owner", "S-1-12-1-1234-5678-91011-121314"]) == 5, "Entra account recognized without granting privileges");
}
Console.WriteLine($"{checks} checks passed.");
