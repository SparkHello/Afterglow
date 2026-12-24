using Afterglow.Rules;
using Afterglow.Core;
using Afterglow.Shared;
using System.Text.Json;

// Synthetic frames only. No ETW session, monitor, external model or target application is started.
const string App = "app.demo";
const long MiB = 1048576;
var date = DateTime.Today.AddDays(-1).AddHours(8);
var birth = date.ToUniversalTime().AddHours(-1).Ticks;
var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"))).FullName;
var file = Path.Combine(dir, "sample.bin");
File.WriteAllText(file, "test app identity");
var process = new ProcessItem(110, "demo.exe", file, birth) { IsPrimary = true };
AppSnapshot app = new(App,"Demo","运行中",false,0,0,[process],[]) { WasVisible=true };
var inView = app with { HasWindow=true };
var noWindow = app with { WasVisible=false };
var known = Identity.Scope(app);
var visible = new MonitorFrame([inView],[]);
var closed = new MonitorFrame([app],[]);
var background = new MonitorFrame([noWindow],[]);
var empty = new MonitorFrame([],[]);
TrafficRow Row(long sent=MiB) => new(110,sent,40,90,false,birth);
TrafficFrame Frame(params TrafficRow[] rows) => new("ok",true,false,rows);
var offline = new TrafficFrame("offline",false,true,[]);
var missing = Frame() with { Incomplete=true };
var sample = new WindowSample(date,App,app.Name,known,50*MiB,30,false,true,false);
int passed = 0;
void Check(bool condition, string what)
{
    if (!condition) throw new InvalidOperationException(what);
    Console.WriteLine($"OK {++passed}: {what}");
}
void Reject(Action fn,string what)
{
    try { fn(); }
    catch(Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or ArgumentException)
    {
        Check(true,what);
        return;
    }
    throw new InvalidOperationException("Not rejected: " + what);
}
Snapshot At(Engine engine, int sec, MonitorFrame apps, TrafficFrame packet)
    => engine.Update(apps,packet,date.AddSeconds(sec));

try
{
    Check(known.Length>0 && Identity.Scope(app with { Processes=[] })=="", "local scope and no-identity fallback");
    var example = Rule.Parse(Rule.Example);
    Check(Rule.Parse(example.Serialize()) == example && example.Matches(sample), "rule import, export and exact threshold");
    Check(!example.Matches(sample with { ActiveSeconds=29 }) &&
          !example.Matches(sample with { AfterClose=false }) &&
          !example.Matches(sample with { Sent=50*MiB-1 }) &&
          !example.Matches(sample with { Partial=true }), "duration, scope, amount, partial-data guards");
    Reject(()=>Rule.Parse((example with { Schema=2 }).Serialize()),"unknown rule version");
    Reject(()=>Rule.Parse((example with { UploadMiB=0 }).Serialize()),"zero amount");
    Reject(()=>Rule.Parse((example with { UploadMiB=4097 }).Serialize()),"out-of-range amount");
    Reject(()=>Rule.Parse((example with { ActiveSeconds=121 }).Serialize()),"out-of-range duration");
    Reject(()=>Rule.Parse((example with { Suggestion="execute" }).Serialize()),"impermissible suggestion");
    Reject(()=>Rule.Parse(Rule.Example[..^1]+""","app":"other"}"""),"cross-application payload");
    Reject(()=>Rule.Parse(Rule.Example[..^1]+""","script":"abc"}"""),"script field");
    Reject(()=>Rule.Parse(Rule.Example[..^1]+""","schema":1}"""),"duplicate key");
    Reject(()=>Rule.Parse(new string(' ',4097)+Rule.Example),"oversized input");
    Reject(()=>Rule.Parse("[{}]"),"wrong root type");
    Reject(()=>Rule.Parse("not json"),"malformed JSON");
    var summary=Rule.Compare([sample,sample with { Partial=true },sample with { Scope="wrong" },sample with { Sent=1,Warned=true }],known,example);
    Check(summary.Contains("回放 2") && summary.Contains("跳过 2") && summary.Contains("多命中 1") && summary.Contains("少命中 1"),"replay compares eligible records only");
    Check(Rule.Compare([sample with { Partial=true }],known,example).Contains("没有"),"insufficient replay data");
    var report=Advisor.Report(Enumerable.Repeat(sample,45),date.AddMinutes(4));
    using(var doc=JsonDocument.Parse(report))
    {
        var rows=doc.RootElement.GetProperty("samples");
        Check(rows.GetArrayLength()==40 && rows[0].GetProperty("minutesAgo").GetInt32()==4,"bounded report with relative times");
        Check(!report.Contains(known) && !report.Contains(App) && !report.Contains(app.Name)
            && !report.Contains("demo.exe") && !report.Contains("sample.bin"),"report excludes app identity and file names");
    }
    Check(Advisor.CheckEndpoint("http://127.0.0.1:8765/chat").IsLoopback &&
          Advisor.CheckEndpoint("https://example.invalid/v1").Scheme=="https","local and HTTPS endpoint validation only");
    Check(Advisor.EventReport(new Notice(date,App,app.Name,"后台长时间低速发送","",true),date).Contains("长时间低速发送"),
          "long low-rate alerts have a stable event-report category");
    Reject(()=>Advisor.CheckEndpoint("http://example.invalid/v1"),"insecure external URL");
    Reject(()=>Advisor.CheckEndpoint("https://example.invalid/v1?token=secret"),"credential query");
    Reject(()=>Advisor.CheckEndpoint("https://u:p@example.invalid/v1"),"credential in URL");
    var settings=new Settings { AlertMiB = 2 };
    settings.SetKey("synthetic-test-credential");
    settings.Write(dir);
    Check(!File.ReadAllText(Path.Combine(dir,"settings.json")).Contains("synthetic-test-credential")
        && Settings.Read(dir).Token()=="synthetic-test-credential","local credential storage with dummy fixture");
    settings.SetKey("");
    settings.Write(dir);
    Check(Settings.Read(dir).Token()=="","clear local credential");

    using (var db=new Ledger(dir))
    {
        var engine=new Engine(db,settings);
        Check(!At(engine,0,visible,offline).NewAlerts.Any(),"no outage notification on first launch without service");
        Check(!At(engine,1,visible,Frame()).NewAlerts.Any(),"connection is not a warning");
        Check(At(engine,2,visible,offline).NewAlerts.Single().AppId==Engine.Coverage,"unexpected service stop notifies once");
        Check(!At(engine,3,visible,offline).NewAlerts.Any(),"ongoing outage deduplicated");
        Check(!At(engine,4,visible,Frame()).NewAlerts.Any(),"recovery recorded quietly");
        Check(!At(engine,5,visible,missing).NewAlerts.Any(),"partial statistics are not an outage");
        Check(At(engine,22,visible,Frame()).Traffic.Incomplete,"poll gap marked incomplete");
        var obs=new Observation(App,"只作记录","驱动仍在运行",false);
        var snapshot=At(engine,23,visible with { Events=[obs] },Frame());
        Check(!snapshot.NewAlerts.Any() && snapshot.Notices.Any(n=>n.Title==obs.Title),"quiet system observation recorded");
        var split=At(engine,24,visible,Frame(Row(), Row(), Row(100) with { Pid=0,StartUtcTicks=0 },
            Row(200) with { StartUtcTicks=birth+1 }, Row(400) with { IsRelay=true }));
        Check(split.Current[App].Sent==2*MiB && split.Current[App].Background==0 &&
              split.Current[App].AfterClose==0 && split.Current[App].Local==180 &&
              split.Current[App].Received==80,"foreground uploads, downloads and local traffic have separate columns");
        Check(split.Current[Engine.Relay].Sent==400 && split.Current[Engine.Unknown].Sent==300,
             "relay, unowned process and stale PID attribution");
        var closedSnapshot=At(engine,25,closed,Frame(Row(321)));
        Check(closedSnapshot.Current[App].Background==0 && closedSnapshot.Current[App].AfterClose==0,"transition is billed but excluded from background");
        Check(At(engine,26,closed,Frame(Row(420))).Current[App].AfterClose==420,"stable after-close subset");
        engine.Flush(true);
        var detail=db.Bill(date,date.AddMinutes(1));
        Check(detail.Single(x=>x.Id==App).Sent==2*MiB+321+420 && detail.Single(x=>x.Id==Engine.Coverage).Partial,
              "SQLite minute merge and partial coverage retention");
        Check(db.Bill(date.AddMinutes(1),date.AddMinutes(2)).Count==0,"exclusive time range");
        engine.Clear();
        Check(db.Samples(App).Count==0 && db.History().Count==0 && db.Bill(date,date.AddDays(1)).Count==0,"clear history and minute summaries");

        engine=new Engine(db,settings);
        At(engine,0,visible,Frame());
        int alerts=0;
        for(int i=1;i<=24;i++)
        {
            var f=At(engine,i,closed,Frame(Row()));
            if(i==2)Check(f.NewAlerts.Count==0,"short-lived burst quiet");
            alerts+=f.NewAlerts.Count;
        }
        Check(alerts==1 && db.History(App).Single().Alert,"single alert for sustained post-close event");
        Check(engine.Recent(App).Single().Warned && engine.Recent(App).Single().Sent==23*MiB,"live rule replay includes unfinished interval");
        At(engine,25,visible,Frame(Row()));
        alerts=0;
        for(int i=26;i<=46;i++)alerts+=At(engine,i,closed,Frame(Row())).NewAlerts.Count;
        Check(alerts==1,"reopen starts an independent event");
        At(engine,47,empty,Frame());
        engine.Flush();
        Check(db.Samples(App).Count==2 && db.Samples(App).All(x=>x.AfterClose),"exit finalizes intervals once");
        engine.Clear();
        engine=new Engine(db,settings);
        At(engine,0,background,Frame());
        for(int i=1;i<=16;i++) At(engine,i,background,Frame(Row()));
        Check(db.History(App).Single().Title.Contains("后台") && !engine.Recent(App).Single().AfterClose,"background activity without prior visible window");
        engine.Clear();

        engine=new Engine(db,settings);
        At(engine,0,empty,Frame());
        alerts=0;
        for(int i=1;i<=20;i++)alerts+=At(engine,i,empty,Frame(Row() with { Pid=0, StartUtcTicks=0 })).NewAlerts.Count;
        Check(alerts==1 && db.History(Engine.Unknown).Single().Alert && db.History(App).Count==0,"unattributed high traffic alerts without blaming app");
        engine.Clear();
        engine=new Engine(db,settings);
        At(engine,0,closed,Frame());
        int slow=0;
        for(int i=1;i<=335;i++)slow+=At(engine,i,closed,Frame(Row(7500))).NewAlerts.Count;
        Check(slow==1 && db.Samples(App).Count>=2,"long low-rate background upload and 120 s windows");
        engine.Clear();
        engine=new Engine(db,settings);
        At(engine,0,closed,Frame());
        var longSlow=new List<int>();
        for(int i=1;i<=1205;i++)
            if(At(engine,i*3,closed,Frame(Row(4500))).NewAlerts.Any(n=>n.Kind==NoticeKind.Upload)) longSlow.Add(i*3);
        Check(longSlow.Count==1 && longSlow[0]==3603 && db.History(App).Single().Title.Contains("长时间低速"),
              "sustained low-rate background upload alerts once after sixty minutes, not as a short burst");
        engine.Clear();
        engine=new Engine(db,settings);
        At(engine,0,closed,Frame());
        int oldBurst=0;
        for(int i=1;i<=1201;i++)oldBurst+=At(engine,i*3,closed,Frame(Row(i==1?70*MiB:90))).NewAlerts.Count;
        Check(oldBurst==0 && db.History(App).Count==0,"an old burst carried only by tiny heartbeats never becomes a long alert");
        engine.Clear();

        var next=new Rule(1,1,3,true,"limit");
        Reject(()=>db.Apply(Engine.Unknown,app.Name,known,next),"special target rejection");
        Reject(()=>db.Apply(App,app.Name,"",next),"missing identity rejection");
        db.Apply(App,app.Name,known,next);
        engine=new Engine(db,settings);
        At(engine,0,visible,Frame());
        for(int i=1;i<=4;i++) At(engine,i,background,Frame(Row()));
        Check(db.History(App).Count==0,"after-close-only rule skipped before first visible window");
        At(engine,5,visible,Frame());
        for(int i=6;i<=9;i++)At(engine,i,closed,Frame(Row()));
        Check(db.History(App).Single().Detail.Contains("专属") && db.History(App).Single().Detail.Contains("限制"),"verified local rule emits a suggestion");
        db.Apply(App,app.Name,"old-version",next);
        engine.Reload();
        At(engine,10,visible,Frame());
        for(int i=11;i<=27;i++)At(engine,i,closed,Frame(Row()));
        Check(db.History(App).Count(x=>x.Title.Contains("待复核"))==1 && db.History(App).First().Detail.Contains("通用"),
              "identity change falls back to generic notifications");
        db.Apply(App,app.Name,known,next,false);
        engine.Reload();
        At(engine,28,visible,Frame());
        for(int i=29;i<=33;i++)At(engine,i,closed,Frame(Row()));
        Check(db.History(App).Count(x=>x.Alert)==2,"latest disabled revision takes precedence");
        engine.Flush(true);
    }
    using (var db=new Ledger(dir))
    {
        Check(db.Versions(App).Count==3 && !db.Versions(App).First().Enabled && db.Versions(App).Last().Rule.Suggestion=="limit",
              "reopen SQLite, revision history in descending order");
        Check(db.History(App).Count>0 && db.Samples(App).Count>0 && db.Bill(date,date.AddDays(1)).Count>0,
              "reopen SQLite, notices and usage survive");
        db.Add(new Notice(date,"filters","test","earlier warning","",true));
        db.Add(new Notice(date.AddMinutes(1),"filters","test","normal","",false));
        Check(db.History("filters",1,true).Single().Title=="earlier warning" &&
              db.History("filters",1).Single().Title=="normal","alerts-only filter applies before row limit");
        var nearMidnight=date.Date.AddHours(23).AddMinutes(58);
        Usage Tick(int minute,int amount,bool missing=false)=>new(nearMidnight.AddMinutes(minute),"clock","test",amount,0,amount,amount,0,missing);
        db.Save([Tick(0,1),Tick(1,2,true),Tick(2,4),Tick(62,8)],[]);
        var hourly=db.Breakdown("clock",nearMidnight,nearMidnight.AddDays(1),true);
        var daily=db.Breakdown("clock",nearMidnight,nearMidnight.AddDays(1),false);
        Check(hourly.Count==3&&hourly[^1].Partial&&hourly[^1].Sent==3&&hourly[0].Sent==8,"hourly aggregation and incomplete flag");
        Check(daily.Count==2&&daily[0].AfterClose==12&&daily[1].Sent==3,"midnight split in local-time bill");
        var before=date.AddDays(-90);
        db.Add(new Notice(before,App,"test","expired","",false));
        db.Save([new Usage(before,App,"test",1,0,0,0,0,false)],[sample with { At=before }]);
        db.Purge(30);
        Check(db.History(App).All(x=>x.Title!="expired") && db.Samples(App).All(x=>x.At>before) &&
              db.Bill(before,before.AddHours(1)).Count==0,"retention purges stale evidence");
        db.Clear();
        Check(db.Versions(App).Count==3 && db.History().Count==0,"evidence clearing preserves saved rules");
    }
    Console.WriteLine($"{passed} checks passed.");
}
finally
{
    foreach(var name in new[]{"history.sqlite","history.sqlite-shm","history.sqlite-wal","history.sqlite-journal","settings.json","settings.json.tmp","sample.bin"})
        File.Delete(Path.Combine(dir,name));
    Directory.Delete(dir,false);
}
