using Afterglow.Core;
using Afterglow.Rules;
using Afterglow.Shared;
using System.Text.Json;

// Replay is an offline test harness, never included in the desktop app.
// It does not infer process ownership. Input is already aggregated by the unmodified
// monitor and only reproduces the downstream gates, labels and network decisions.
static class Replay
{
    sealed record Sample(int Seconds, string Phase, string Marker, int Processes, int Ungrouped, double? CurrentCpu,
        long? WorkingSet, bool? MainEnded, bool? WasVisible, bool Available, bool Incomplete, long? Tx, long? Rx,
        long? Loop, bool Alert, bool Notice, int ActiveComponents, int RegisteredServices, int LoginEntries,
        int RegisteredTasks, Endpoints? Sockets, AdapterBytes? Physical, long? Relay, long? Unknown, bool MeasuredCpu);
    enum Variation { Recorded, SustainedUpload, ShortBurst, SameReceive, LocalOnly, ViaRelay, StalePid, ForegroundSend, Interrupted }
    static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    const string Id = "app.example";
    const long Batch = 10L * 1024 * 1024;

    public static void Run(string source, string output)
    {
        if (!File.Exists(source) || new FileInfo(source).Length > 16000000) throw new InvalidDataException("Use field samples.jsonl");
        var samples = File.ReadLines(source).Take(3001).Select(line => JsonSerializer.Deserialize<Sample>(line, json)
            ?? throw new InvalidDataException()).ToArray();
        if (samples.Length is 0 or >3000 || samples.Any(x => x.Processes is <0 or >1024 || x.Seconds is <0 or >100000 ||
            x.Tx is <0 || x.Rx is <0 || x.Loop is <0 || x.ActiveComponents is <0 or >100 ||
            x.RegisteredServices is <0 or >100 || x.LoginEntries is <0 or >100 || x.RegisteredTasks is <0 or >1000))
            throw new InvalidDataException("Invalid sample bounds");
        if (samples.Zip(samples.Skip(1)).Any(pair => pair.First.Seconds >= pair.Second.Seconds))
            throw new InvalidDataException("Non-monotonic timestamps");
        int StartOf(Phase phase)
        {
            for (var i=0; i+8 < samples.Length; i++)
            {
                var range = samples.AsSpan(i,9).ToArray();
                if (range.All(x => x.Phase == phase.ToString() && x.Available && !x.Incomplete &&
                    x.Processes > 0 && x.Ungrouped == 0) &&
                    range.Zip(range.Skip(1)).All(x => x.Second.Seconds - x.First.Seconds is >=2 and <=4))
                    return i+1;
            }
            return -1;
        }
        int hidden = StartOf(Phase.Hidden), visible = StartOf(Phase.Visible);
        Directory.CreateDirectory(output);
        var scenarios = new List<object>();
        foreach (var scenario in Enum.GetValues<Variation>())
        {
            int start = scenario == Variation.ForegroundSend ? visible : hidden;
            if (scenario != Variation.Recorded && start < 0) continue;
            using var db = new Ledger(":memory:");
            var engine = new Engine(db, new Settings { Notify=false });
            var study = new StudyBook(db);
            var now = DateTime.Today.AddHours(10);
            study.Start(Id, "Anonymous", 0);
            int count = 0, differences = 0, wrongState = 0;
            List<int> alertsAt = [];
            var birth = now.AddMinutes(-10).ToUniversalTime().Ticks;
            for (var i=0; i<samples.Length; i++)
            {
                var s = samples[i];
                var phase = Enum.Parse<Phase>(s.Phase);
                study.Mark(Enum.Parse<Label>(s.Marker));
                bool shown = phase == Phase.Visible;
                if (s.Processes > 0 && i>0 && samples[i-1].Processes==0) birth = now.AddSeconds(s.Seconds - 1).ToUniversalTime().Ticks;
                var items = Enumerable.Range(0,s.Processes).Select(k => new ProcessItem(1100+k, "example.exe", "", birth)
                    { IsPrimary=k==0 && s.MainEnded!=true, HasWindow=shown && k==0, CpuPercent=s.MeasuredCpu ? s.CurrentCpu : null }).ToArray();
                var parts = new List<ComponentState>();
                for(int k=0;k<s.LoginEntries;k++) parts.Add(new(ComponentKind.Startup,"","",true));
                for(int k=0;k<s.RegisteredServices;k++) parts.Add(new(ComponentKind.Service,"","", k<s.ActiveComponents));
                for(int k=0;k<s.RegisteredTasks;k++) parts.Add(new(ComponentKind.Task,"",""));
                for(int k=s.RegisteredServices;k<s.ActiveComponents;k++) parts.Add(new(ComponentKind.Driver,"","",true));
                var app = new AppSnapshot(Id,"Anonymous","",shown,s.CurrentCpu??0,s.WorkingSet??0,items,[])
                    { WasVisible=s.WasVisible??false, MainEnded=s.MainEnded??false, Components=parts };
                var m = new MonitorFrame([app],[]) { WindowSnapshotLimited=phase==Phase.Limited };
                var rows = new List<TrafficRow>();
                if (s.Available && s.Processes>0 && (s.Tx.HasValue||s.Rx.HasValue||s.Loop.HasValue))
                    rows.Add(new(1100,s.Tx??0,s.Rx??0,s.Loop??0,false,birth));
                if (s.Relay>0) rows.Add(new(0,s.Relay.Value,0,0,true));
                if (s.Unknown>0) rows.Add(new(0,s.Unknown.Value,0,0,false));
                bool missing = s.Incomplete;
                int pos = i-start;
                if (scenario!=Variation.Recorded && pos is >=0 and <8)
                {
                    var modified = scenario switch
                    {
                        Variation.LocalOnly => new TrafficRow(1100,0,0,Batch,false,birth),
                        Variation.ViaRelay => new TrafficRow(1100,Batch,0,0,true,birth),
                        Variation.SameReceive => new TrafficRow(1100,0,Batch,0,false,birth),
                        Variation.StalePid => new TrafficRow(1100,Batch,0,0,false,birth-1),
                        Variation.ShortBurst => new TrafficRow(1100,pos==0 ? 80*1024*1024 : 50,0,0,false,birth),
                        _ => new TrafficRow(1100,Batch,0,0,false,birth)
                    };
                    if (scenario==Variation.Interrupted && pos==4) missing=true;
                    rows.Add(modified);
                }
                var t = new TrafficFrame("replay",s.Available,missing,rows);
                var snap = engine.Update(m,t,now.AddSeconds(s.Seconds));
                var warned = snap.NewAlerts.Any(n => n.AppId==Id && n.Kind==NoticeKind.Upload);
                if (warned) { count++; alertsAt.Add(s.Seconds); }
                if (scenario==Variation.Recorded)
                {
                    if (warned!=s.Notice) differences++;
                    study.Update(snap,s.Seconds*1000L,new NetworkContext(s.Physical,s.Sockets));
                    if (study.Current!.Periods.Last().Phase != phase) wrongState++;
                }
            }
            study.End();
            if (scenario==Variation.Recorded)
            {
                File.WriteAllText(Path.Combine(output,"review.md"),StudyReport.Markdown(study.Current!));
                File.WriteAllText(Path.Combine(output,"review.json"),StudyReport.Json(study.Current!));
            }
            int baseline = samples.Count(s=>s.Notice);
            int expected = baseline + (scenario==Variation.SustainedUpload ? 1 : 0);
            bool passed = count==expected && differences==0 && wrongState==0;
            scenarios.Add(new { variation=scenario.ToString(), expected, count, alertsAt, differences, wrongState, passed });
            Console.WriteLine($"{scenario}: {count} target alert(s) at [{string.Join(",",alertsAt)}] vs {expected}, {differences} differences, {wrongState} state changes");
            if (!passed) Environment.ExitCode=1;
        }
        File.WriteAllText(Path.Combine(output,"checks.json"),JsonSerializer.Serialize(new { samples=samples.Length,
            confirmedSamples=samples.Count(s=>s.Available && !s.Incomplete),
            ungroupedFrames=samples.Count(s=>s.Ungrouped>0), reportedAlerts=samples.Count(s=>s.Alert),
            scenarios },json));
    }
}
