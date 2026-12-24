using Afterglow.Shared;
using Afterglow.Core;
using Afterglow.Rules;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Security.Principal;
using System.Security.Cryptography;

if (args is ["--replay", var inputFile, var exportDir])
{
    Replay.Run(inputFile, exportDir);
    return;
}
int n = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine($"PASS {++n} {label}");
}
const long MiB = 1048576L;
using var self = Process.GetCurrentProcess();
var proc = new ProcessItem(self.Id, "private.exe", Environment.ProcessPath!, self.StartTime.ToUniversalTime().Ticks) { CpuPercent = .4 };
var app = new AppSnapshot("app.canary","CANARY","",false,.4,900000,[proc],[]) { WasVisible = true };
var foreground = app with { HasWindow = true };
var empty = app with { Processes = [], SeenRunning = true, WorkingSet = 0 };
DateTime start = DateTime.Now;
using var db = new Ledger(":memory:");
var settings = new Settings { AlertMiB = 2 };
var engine = new Engine(db,settings);
var ctx = new NetworkContext(new(100,250),new(1,2,3));
Snapshot Step(int t, AppSnapshot? target, long bytes=0, bool partial=false, bool offline=false, long loop=0, bool relay=false)
{
    var frame = new MonitorFrame(target == null ? [] : [target],[]);
    var f = new TrafficFrame("ok",!offline,partial || offline,offline ? [] : [new(proc.Pid,bytes,20,loop,relay,proc.StartUtcTicks)]);
    return engine.Update(frame,f,start.AddSeconds(t));
}
void Reset() { engine.Clear(); engine = new Engine(db,settings); }
int Alerts() => db.History(app.Id).Count(x => x.Alert);
var book = new StudyBook(db);
Check(book.Start(app.Id,app.Name,0) && !book.Start("other","other",0), "only one study at a time");
book.Update(Step(0,null,offline:true),0,ctx);
book.Update(Step(3,foreground,MiB),3000,ctx);
book.Mark(Label.Close);
var transition = Step(6,app,80*MiB);
Check(transition.Current[app.Id].AfterClose == 0, "pre-close burst not billed after close");
book.Update(transition,6000,ctx);
book.Update(Step(9,app,2),9000,ctx);
book.Update(Step(12,app,3,partial:true),12000,ctx);
book.Update(Step(15,app with { MainEnded=true }),15000,ctx);
book.Update(Step(18,empty),18000,ctx);
book.Update(Step(21,null),21000,ctx);
book.Update(Step(42,app),42000,ctx);
var detail = book.Current!;
Check(detail.Periods.Select(x=>x.Phase).SequenceEqual(new[]{Phase.Waiting,Phase.Visible,Phase.Hidden,Phase.Helpers,Phase.Absent,Phase.Break,Phase.Hidden}), "waiting, visible, hidden, helper, absent, sleep and relaunch");
var hidden = detail.Periods[2];
Check(hidden.Label==Label.Close && hidden.BoundaryUp==80*MiB && hidden.Up==5 && hidden.PartialSamples==1 && !hidden.Complete, "transition and partial bytes distinguished");
Check(hidden.CpuSamples==3 && hidden.PeakMemory==900000 && hidden.PeakLocalTcp==2 && hidden.PhysicalUp==300, "resource, socket and physical totals");
var directional = hidden with { PartialSamples = 0, Up = 4096, Down = 3*MiB };
Check(StudyReport.TrafficDescription(directional) == "以接收为主" && StudyReport.TrafficDescription(directional with { Up=3*MiB, Down=100 }) == "以发送为主", "present download and send directions independently");
Check(StudyReport.TrafficDescription(directional with { Up=0,Down=0,Loop=MiB }) == "仅见本机通信" &&
    StudyReport.TrafficDescription(hidden) == "部分流量未核实", "local only and partial are never external-flow conclusions");
Check(StudyReport.TrafficDescription(directional with { Up=2048,Down=11000 })=="少量收发" &&
    StudyReport.TrafficDescription(directional with { Up=MiB })=="双向收发", "quiet and mixed directions");
Check(StudyReport.AfterClose(detail)?.Contains("未能核实")==true, "summary honors missing flow after hiding");
var marked = detail with { Periods = [directional with { Phase=Phase.Visible, Label=Label.Close }] };
Check(StudyReport.AfterClose(marked)==null, "manual close marker alone cannot prove background traffic");
var absent = detail.Periods.First(p => p.Phase == Phase.Absent);
var twoMarks = detail with { Periods = [directional, absent, absent with {From=24, To=50, Label=Label.Exit}] };
Check(StudyReport.UnseenFor(twoMarks)==32 && StudyReport.AfterClose(twoMarks)!.Contains("少量发送"), "a marker cannot shorten the observed absence");
Check(StudyReport.UnseenFor(twoMarks with {Periods=[absent, new(21,60,Phase.Break,Label.Automatic),absent with {From=60,To=70}]})==10,
    "absence duration never crosses a gap");
var localWaiting = directional with {Phase=Phase.Helpers, Label=Label.Exit, LastProcesses=1, Up=0, Down=0, Loop=0,
    PeakRemoteTcp=0, PeakLocalTcp=0, PeakUdp=0, ListenerSamples=directional.Samples, LastLocalListeners=1, LastOtherListeners=0, PeakLocalListeners=1, SoleHelper="PrivateAgent.exe"};
var localRecord = detail with { Periods=[localWaiting] };
Check(StudyReport.TrafficDescription(localWaiting).Contains("本机监听") && StudyReport.Summary(localRecord).Contains("1 个关联进程"), "a lone listening helper does not imply uploads");
Check(!StudyReport.TrafficDescription(localWaiting with {PeakOtherListeners=1}).Contains("仅见本机监听") &&
    !StudyReport.TrafficDescription(localWaiting with {PeakRemoteTcp=1}).Contains("仅见本机监听"), "external binding and non-local connections are distinct");
Check(StudyReport.TrafficDescription(localWaiting with {FlowSamples=0}).Contains("未核验") &&
    StudyReport.TrafficDescription(localWaiting with {PartialSamples=1}).Contains("未核实"), "listener is not proof of traffic coverage");
Check(!StudyReport.Json(localRecord).Contains("PrivateAgent") && !StudyReport.Markdown(localRecord).Contains("PrivateAgent"), "helper file remains local");
var tinyCpu = localRecord with { Periods = [localWaiting with { CpuSum=.009, CpuSamples=3, PeakCpu=.009 }] };
Check(StudyReport.Markdown(tinyCpu).Contains("低于 0.01%") &&
    StudyReport.CpuText(.003, compact:true)=="低于 0.01%" && StudyReport.CpuText(0)=="0%" &&
    StudyReport.CpuText(double.NaN)=="—", "a small nonzero reading is distinct from zero and unavailable");
var report = StudyReport.Json(detail);
var md = StudyReport.Markdown(detail);
Check(!new[]{app.Id, app.Name, proc.Path, proc.Name, detail.Key.ToString()}.Any(value=>report.Contains(value)||md.Contains(value)), "allowlisted exports omit personal identifiers");
using (var parsed = JsonDocument.Parse(report))
{
    var stages = parsed.RootElement.GetProperty("stages");
    Check(stages[0].GetProperty("sent").ValueKind == JsonValueKind.Null && stages[4].GetProperty("sent").ValueKind==JsonValueKind.Null,"unavailable and exited are not zero bytes");
    Check(stages[2].GetProperty("sent").GetInt64()==5 && stages[2].GetProperty("boundarySent").GetInt64()==80*MiB, "JSON stable and boundary values");
}
book.End(); book.Rate(Review.Missed);
Check(new StudyBook(db).Current is { Active:false, Review:Review.Missed }, "finished study and rating restored");
book.Start(app.Id,app.Name,0); book.Update(Step(45,app),1000,ctx);
Check(new StudyBook(db).Current is { Finish:Finish.Interrupted }, "interrupted session cannot silently resume");
book.Update(Step(48,app),7201000,ctx);
Check(book.Current!.Finish==Finish.Limit, "two hour cap");
Reset();
Check(db.Studies().Count==0, "clearing history includes studies");
for(int i=0;i<120;i++) Step(i*3,app,i==1 ? 70*MiB : 90);
Check(Alerts()==0,"one large burst followed by heartbeats stays quiet");
Reset();
for(int i=0;i<50;i++) Step(i*3,app,i is >=38 and <=43 ? 380000 : 5000);
Check(Alerts()==1, "detects sustained traffic straddling 120-second boundary once");
Reset();
for(int i=0;i<24;i++) Step(i*3,app,0,loop:MiB);
Check(Alerts()==0, "loopback alone is not an upload");
for(int i=24;i<48;i++) Step(i*3,app,MiB,relay:true);
Check(Alerts()==0 && db.History(Engine.Relay).Any(x=>x.Alert), "relay activity is not charged to target");
Reset();
for(int i=0;i<9;i++) Step(i*3,app,MiB,partial:i==4);
Check(Alerts()==0, "a coverage gap breaks the detection interval");
Reset();
for(int i=0;i<4;i++) Step(i*3,app,MiB);
Step(12,empty); for(int i=5;i<9;i++) Step(i*3,app,MiB);
Check(Alerts()==0, "no combined burst across exit and restart");
Reset();
for(int i=0;i<6;i++) Step(i*3,app,MiB);
Check(Alerts()==1, "positive control triggers one generic alert");
Step(18,empty);
var oldBirth = app with { Processes = [proc with { StartUtcTicks=proc.StartUtcTicks+1 }] };
Check(Step(21,oldBirth,MiB).Current[Engine.Unknown].Sent==MiB,"stale PID excluded");
Reset();
for (int i = 0; i < 9; i++) Step(i*3,app,10*MiB);
for (int i = 9; i < 27; i++) Step(i*3,app,i%2==0 ? 90 : 0);
Step(81,app,9444);
Check(Alerts()==1, "an isolated 9 KiB send after a 57 second quiet period cannot retrigger old bytes");
for (int i=28;i<37;i++) Step(i*3,app,10*MiB);
Check(Alerts()==2, "fresh sustained activity after quiet time still alerts");
Reset();
book = new StudyBook(db);
Check(book.Start(app.Id,app.Name,0), "study for residual tracking starts");
book.Update(Step(0,foreground),0,ctx);
book.Mark(Label.Exit);
book.Update(Step(3,app),3000,ctx);
book.Update(Step(6,app),6000,ctx);
Check(book.Current!.Residual is {Present:true, Samples:2, ProcessPeak:1, LastProcesses:1, SoleHelper:"private.exe"},
      "exit residual tracks surviving process count and local file name");
Check(StudyReport.ResidualLine(book.Current!)?.Contains("已持续")==true &&
      !StudyReport.Json(book.Current!).Contains("private.exe") &&
      !StudyReport.Markdown(book.Current!).Contains("private.exe"), "residual exports omit helper file name");
book.Mark(Label.Automatic);
book.Update(Step(9,empty),9000,ctx);
Check(book.Current!.Residual is {Present:false, Ended:9, LastProcesses:1}, "residual disappearance time recorded");
book.Update(Step(12,app),12000,ctx);
Check(book.Current!.Residual is {Present:true, Reappeared:true, LastSeen:12}, "residual remains tracked after the marker changes and distinguishes reappearance");
var limited = engine.Update(new MonitorFrame([],[]) { WindowSnapshotLimited=true }, new TrafficFrame("ok",true,false,[]), start.AddSeconds(15));
book.Update(limited,15000,ctx);
Check(book.Current!.Residual is {Present:true, Reappeared:true}, "limited snapshot cannot be mistaken for residual disappearance");
book.End();
Reset();
book = new StudyBook(db);
Check(!book.StartTrial(new Rule(1,2,3,true,"check"), Identity.Scope(app)), "trial needs an active study");
Check(book.Start(app.Id,app.Name,0), "study for rule trial starts");
book.Update(Step(0,foreground),0,ctx);
var trialRule = new Rule(1,2,3,true,"check");
Check(!book.StartTrial(trialRule,"") && book.StartTrial(trialRule,Identity.Scope(app)), "trial needs a verified scope");
book.Mark(Label.Close);
book.Update(Step(3,app,10*MiB),3000,ctx);
book.Update(Step(6,app,5*MiB),6000,ctx);
Check(book.Current!.Trial is {Active:true, Evaluated:1, Matched:1, Skipped:0, FirstMatch:6, LastMatch:6},
      "trial evaluates the same complete post-close window without emitting an alert");
book.Update(Step(9,app,5*MiB),9000,ctx);
Check(book.Current!.Trial is {Evaluated:2, Matched:2, FirstMatch:6, LastMatch:9}, "trial accumulates matches over live samples");
Check(Alerts()==0, "rule trial never emits or records a real alert");
Check(book.StopTrial() && book.Current!.Trial is {Active:false}, "trial can be stopped independently");
var trialReport = StudyReport.Json(book.Current!);
using (var trialDoc = JsonDocument.Parse(trialReport))
    Check(trialDoc.RootElement.GetProperty("trial").GetProperty("matched").GetInt32()==2 &&
          !trialReport.Contains(Identity.Scope(app)), "trial report counts matches but omits the identity scope");
Check(StudyReport.Markdown(book.Current!).Contains("已评估 2 次采样窗口，命中 2 次") &&
      !StudyReport.Markdown(book.Current!).Contains("private.exe"), "trial summary exports without personal identifiers");
book.End();
var oldStudy = JsonSerializer.Deserialize<StudyRecord>(
    """{"Key":"8a81d1af-1370-4b57-8c1e-f7b0f7df0552","AppId":"app.old","Name":"old","Started":"2026-12-23T10:00:00+08:00","Finish":4,"Review":0,"Periods":[]}""");
Check(oldStudy is {Residual:null, Trial:null}, "0.3.0 studies without new annotations still load");
Reset();
book = new StudyBook(db);
book.Start(app.Id,app.Name,0);
book.Mark(Label.Close);
book.Update(Step(0,app),0,ctx);
for(int i=1;i<=1201;i++)book.Update(Step(i*3,app,4500),i*3000L,ctx);
Check(book.Current!.Periods.Sum(p=>p.LowRateAlerts)==1 && book.Current.Periods.Sum(p=>p.UploadAlerts)==1,
      "a long low-rate alert is recorded separately in the field study");
Check(StudyReport.Markdown(book.Current!).Contains("长时间低速") &&
      JsonDocument.Parse(StudyReport.Json(book.Current!)).RootElement.GetProperty("stages").EnumerateArray()
        .Any(x=>x.GetProperty("lowRateAlerts").GetInt32()==1), "long low-rate evidence remains in both study exports");
book.End();
var before = new Dictionary<ulong,AdapterBytes>{{1,new(9,21)}};
Check(ContextSampler.Delta(before,new(){{1,new(19,31)}})==new AdapterBytes(10,10) &&
    ContextSampler.Delta(before,new(){{1,new(1,30)}})==null &&
    ContextSampler.Delta(before,new(){{2,new(19,31)}})==null,"adapter change and counter reset guarded");
var sampler = new ContextSampler();
using(var a = new TcpListener(IPAddress.Loopback,0))
using(var u = new UdpClient(new IPEndPoint(IPAddress.Loopback,0)))
{
    a.Start();
    using var b = new TcpClient();
    await b.ConnectAsync((IPEndPoint)a.LocalEndpoint);
    using var c = await a.AcceptTcpClientAsync();
    Check(sampler.Read(app).Sockets is { LoopbackTcp:>=2, UdpPorts:>=1, LoopbackListeners:>=1, OtherListeners:0 },"owned TCP loopback and UDP binding detected");
    Check(sampler.Read(oldBirth).Sockets == null, "socket PID creation time required");
}
using(var deadline=new CancellationTokenSource(12000))
{
    await TrialFeed.SendLocal(true,deadline.Token); await TrialFeed.SendLocal(false,deadline.Token);
    Check(TrialFeed.Pass(TrialFeed.TcpPayload,TrialFeed.TcpPayload) && !TrialFeed.Pass(0,TrialFeed.UdpPayload) && !TrialFeed.Pass(2*TrialFeed.TcpPayload,TrialFeed.TcpPayload),"real owned TCP and UDP loopback fixture, calibration bounds");
    var key = Guid.NewGuid();
    using var server = TrialFeed.OpenInput(key);
    using var sender = new NamedPipeClientStream(".", "Afterglow.Trial."+key.ToString("N"), PipeDirection.Out, PipeOptions.Asynchronous,TokenImpersonationLevel.Anonymous);
    var waiting = server.WaitForConnectionAsync(deadline.Token);
    await sender.ConnectAsync(2000,deadline.Token); await waiting;
    await sender.WriteAsync(TrafficWire.Encode(TrafficHealth.Ok,[new(proc.Pid,123,1,0,false,proc.StartUtcTicks)]),deadline.Token);
    var packet = await TrafficWire.ReadAsync(server,deadline.Token);
    Check(!server.CanWrite && !sender.CanRead && packet.Rows[0].Sent==123,"read-only IPC with local anonymous impersonation level");
}
var pin = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(proc.Path)));
using(var locked = TrialFeed.OpenVerifiedFile(proc.Path,pin)) Check(locked.CanRead,"pinned helper verification");
try { using var wrong = TrialFeed.OpenVerifiedFile(proc.Path,new string('0',64)); throw new Exception("bad pin accepted"); }
catch (InvalidDataException) { Check(true, "incorrect helper rejected before launch"); }
using(var f = new TrialFeed())
{
    Check(!f.Drain().Available, "unprivileged default");
    f.Start();
    for(int i=0;i<100&&f.Health.Busy;i++) await Task.Delay(30);
    Check(!f.Drain().Available && f.Health.Message.Contains("不匹配"), "no UAC on missing probe");
}
Console.WriteLine($"{n} field checks passed. No external traffic, ETW or elevation.");
