using Afterglow.Core;
using System.Diagnostics;

static void Check(bool ok, string test)
{
    if (!ok) throw new Exception("FAILED: "+test);
    Console.WriteLine("[pass] "+test);
}

var p = new Product("demo","实例",@"C:\Demo","测试");
var state = new Lifecycle();
var inventory = new Inventory();
var events = new List<Observation>();

AppSnapshot? Advance(long now, bool running, bool window, bool primary=false, double cpu=0)
{
    events.Clear();
    Dictionary<string, Reading> groups = [];
    if (running)
    {
        var group = groups[p.Id] = new Reading(p) { Cpu=cpu, Memory=2048, HasDelta=true };
        group.Items.Add(new(101,"App.exe",@"C:\Demo\App.exe",1) {HasWindow=window,IsPrimary=primary||window});
        if (window) group.Items.Add(new(102,"Helper.exe",@"C:\Demo\Helper.exe",1) {ParentPid=101});
    }
    return state.Update(groups,inventory,now,events).SingleOrDefault();
}

var pinnedLife = new Lifecycle();
var pinnedGroup = new Reading(p);
pinnedGroup.Items.Add(new(301,"Agent.exe",@"C:\Demo\Agent.exe",2));
var pinnedInventory = new Inventory();
pinnedInventory.Describe(p.Id, new(ComponentKind.Startup, "AutoRun", "已登记", true));
pinnedLife.Update(new(){[p.Id]=pinnedGroup}, pinnedInventory,1_000,[],p.Id);
var remains = pinnedLife.Update([],pinnedInventory,1_301_000,[],p.Id);
Check(remains.Single() is { Exited:true, Components.Count:1 }, "active study keeps component evidence past pruning");
Check(pinnedLife.Update([],pinnedInventory,1_304_000,[]).Count==0, "ended study releases focused app");
Check(Advance(1_000,true,true) is { HasWindow:true,WasVisible:true,Processes.Count:2 } && events.Count==0,"foreground baseline");
Check(Advance(4_000,true,false,true) is { HasWindow:false,Exited:false } && events is [{Alert:false}],"windowless retains process");
Check(Advance(7_000,true,false)?.State.Contains("仍有相关进程")==true && events is [{Alert:false}],"main gone, helper remains");
Check(Advance(10_000,false,false)?.Exited==true && events is [{Alert:false}],"last process gone");
for (int i=0;i<3;i++)
{
    Advance(12_000+i*5_000,true,false);
    Check(events.Single().Alert==(i==2),"background restart "+(i+1));
    Advance(14_000+i*5_000,false,false);
}
Advance(30_000,true,true);
for (int i=0;i<25;i++)
{
    Advance(33_000+i*3_000,true,false,true,24);
    if (events.Any(x=>x.Alert)!=(i==20)) throw new Exception("duplicate/missed CPU alert");
}
Console.WriteLine("[pass] no duplicated CPU event");
Check(Advance(130_000,true,true,true,31)?.HasWindow==true && events.Count==0,"foreground again");
Check(Advance(133_000,false,false)?.Exited==true,"second exit");
Check(Advance(1_400_000,false,false)==null,"exit cache expires");
var recorder=new ActivityRecorder();
var start=new Reading(p){Memory=100*1024*1024,HasDelta=true,Cpu=18};
var seq=recorder.Track(0,start,true);
for(int i=1;i<=30;i++)seq=recorder.Track(i*3000,start,true);
Check(seq.CpuSeconds==90,"foreground time recorded without an alert");
seq=recorder.Track(93000,start,false);
Check(seq.CpuSeconds==0&&seq.WindowHiddenAt==93000,"closing resets the background high timer");
for(int i=32;i<=33;i++)seq=recorder.Track(i*3000,start,false);
Check(seq.CpuSeconds==6&&seq.SustainedResource==null,"short burst stays below duration threshold");
for(int i=34;i<=81;i++)seq=recorder.Track(i*3000,start,false);
Check(seq.Points.Count==41&&seq.CpuSeconds==150&&seq.SustainedResource=="CPU","bounded two minute trace and independent long duration");
Check(seq.Memory==MemoryTrend.Stable,"stable memory trend");
start.Cpu=.5;start.Memory=260*1024*1024L;
for(int i=82;i<=99;i++)seq=recorder.Track(i*3000,start,false);
Check(seq.Memory==MemoryTrend.Rising&&seq.CpuSeconds==-1&&seq.SustainedResource==null,"memory rise and CPU recovery");
Check(!recorder.Track(470000,start,false).HasSample,"suspend breaks trace");
start.Cpu=18;
Check(recorder.Track(473000,start,false).CpuSeconds==0,"resume cannot extend previous high use");
start.HasDelta=false;
Check(!recorder.Track(476000,start,false).HasSample,"no shared process identity means no sample");
start.HasDelta=true;start.Cpu=0;start.Gpu=65;
for(int i=0;i<=20;i++)seq=recorder.Track(479000+i*3000,start,false);
Check(seq.SustainedResource=="GPU 引擎","independent GPU timer");
start.Gpu=null;start.Read=28*1024*1024;
Check(recorder.Track(542000,start,false).SustainedResource==null,"different resources do not share a timer");
Check(!recorder.Track(545000,null,false).HasSample,"exit clears samples");
var identity = new AppIdentity(false);
Check(identity.Resolve(@"C:\Alpha\app.exe").Id != identity.Resolve(@"C:\Beta\app.exe").Id, "equal names do not merge different paths");
Check(identity.Resolve(@"C:\Alpha\app.exe").Id == identity.Resolve(@"c:\alpha\APP.Exe").Id, "canonical path case");
Check(AppIdentity.ExtractExe("\"C:\\App Dir\\app.exe\" --secret foo")==@"C:\App Dir\app.exe","exclude startup parameters");
Check(AppIdentity.ExtractExe(@"\\server\share\x.exe")=="","ignore UNC");
Check(identity.Resolve(@"C:\Unrelated\heyboxbrowser.exe").Id!=AppIdentity.HeyboxId, "no special-case name shortcut");

var changes = new InstallationChanges();
var demo = new Registration("test","Example","1.0",@"C:\Example\App.exe",@"C:\Example");
var installed = new Dictionary<string,Registration>{{demo.Key,demo}};
events.Clear();
changes.Observe(installed,true,[],events);
Check(events.Count==0,"registration baseline quiet");
changes.Observe([],true,[],events);
Check(events.Count==0 && changes.NeedsConfirmation,"first missing registration not evidence of removal");
changes.Observe([],false,[],events);
Check(events.Count==0 && !changes.NeedsConfirmation,"incomplete registry snapshot cancels pending removal");
changes.Observe(installed,true,[],events);
Check(events.Count==0,"no spurious changes after recovery");
changes.Observe([],true,[],events);
changes.Observe([],true,[(demo.Icon,"登录启动项"),(@"C:\Other\App.exe","服务")],events);
Check(events is [{Alert:false,AppId:"system"}] && events[0].Detail.Contains("登录启动项") &&
      !events[0].Detail.Contains("服务"),"registration change records only exact prior path matches");
events.Clear();
changes.Observe(installed,true,[],events);
Check(events is [{Alert:false,AppId:"system"}] && events[0].Title.Contains("新增"),"new registration is system-level");
events.Clear();
installed[demo.Key]=demo with{Version="1.1"};
changes.Observe(installed,true,[],events);
Check(events.Count==1 && events[0].Title.Contains("变化"),"version update");
events.Clear();
var replaced = new Dictionary<string,Registration>{{"next",demo with{Key="next",Version="2.0"}}};
changes.Observe(replaced,true,[],events);
changes.Observe(replaced,true,[(demo.Icon,"服务")],events);
Check(events.Count==1 && events[0].Title.Contains("新增"),"replaced installer key not flagged as uninstall");

if (!args.Contains("--probe")) return;
Console.WriteLine("Local read-only sample:");
var processes=WindowsProcesses.Read(out bool fallback);
using var me=Process.GetCurrentProcess();
var self=processes.Single(x=>x.Pid==Environment.ProcessId);
Check(self.StartUtcTicks==me.StartTime.ToUniversalTime().Ticks && WindowsProcesses.ImagePath(self)==Environment.ProcessPath,"process creation ticks and executable path");
Check(WindowsProcesses.ImagePath(self with { StartUtcTicks=self.StartUtcTicks - 1 })=="","reused PID rejected");
Check(Math.Abs(me.WorkingSet64-self.WorkingSet)<20 * 1024*1024 && self.WorkingSet>0,"memory offset sanity");
Console.WriteLine($"fallback={fallback}, io={self.ReadBytes}/{self.WrittenBytes}, session={self.Session}, processor ms={self.ProcessorTicks/10000}");
Console.WriteLine($"Service count {InventoryNative.Services()?.Count}; default routes {InventoryNative.Routes()?.Count}");
var watch=Stopwatch.StartNew();
using var m=new AppMonitor();
Console.WriteLine($"init {watch.Elapsed.TotalMilliseconds:F1}ms");
int count = args.Contains("--perf") ? 22 : args.Contains("--long") ? 9 : 3;
TimeSpan cpu = TimeSpan.Zero;
var perf = new Stopwatch();
var latency = new List<double>();
for(int i=0;i<count;i++){
    if (i>0) Thread.Sleep(count>3 ? 3000 : 650);
    watch.Restart();
    var frame=m.Poll();
    var ms=watch.Elapsed.TotalMilliseconds;
    var apps=frame.Apps;
    Console.WriteLine($"sample {i}: {apps.Count} apps, {apps.Sum(x=>x.Processes.Count)} processes, {apps.Count(x=>x.HasWindow)} windows, {frame.Events.Count} events, {ms:F1}ms, gpu={apps.Count(x=>x.GpuPercent!=null)}");
    if (i==1)
    {
        foreach (var row in frame.SystemEvidence) Console.WriteLine(" > "+row);
        foreach (var app in apps.Where(a=>a.Id is AppIdentity.HeyboxId or AppIdentity.ClashId))
        {
            Console.WriteLine($"{app.Name} {app.State}, {app.Processes.Count} pids");
            foreach(var fact in app.Evidence) Console.WriteLine("  "+fact);
        }
        me.Refresh(); cpu=me.TotalProcessorTime; perf.Restart();
    }
    if (i>=2) latency.Add(ms);
    Check(apps.SelectMany(x=>x.Processes.Select(q=>q.Pid)).Distinct().Count()==apps.Sum(x=>x.Processes.Count),"PID attribution uniqueness");
    Check(!apps.Any(a=>a.Processes.Any(x=>x.Pid==Environment.ProcessId)),"skip own process");
}
if (count>3)
{
    me.Refresh(); perf.Stop();
    double cpuPercent = 100*(me.TotalProcessorTime-cpu).TotalSeconds/perf.Elapsed.TotalSeconds/Environment.ProcessorCount;
    Console.WriteLine($"Core probe only: {perf.Elapsed.TotalSeconds:F1}s total, {cpuPercent:F3}% machine CPU, working set {me.WorkingSet64/1048576d:F1} MiB, managed heap {GC.GetTotalMemory(false)/1048576d:F1} MiB, median/p95 poll {latency.Order().ElementAt(latency.Count/2):F1}/{latency.Order().ElementAt((int)Math.Ceiling(latency.Count*.95)-1):F1}ms");
}
m.Dispose();
try { m.Poll(); throw new Exception("Poll accepted after disposal"); } catch (ObjectDisposedException) {Console.WriteLine("[pass] disposal");}
