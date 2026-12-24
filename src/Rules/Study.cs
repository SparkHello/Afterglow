using Afterglow.Core;
using Afterglow.Shared;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Afterglow.Rules;

public enum Phase { Waiting, Visible, Background, Hidden, Helpers, Absent, Limited, Break }
public enum Label { Automatic, Idle, Transfer, Close, Exit }
public enum Review { Pending, Useful, FalseAlarm, Missed, Unsure }
public enum Finish { Running, Manual, AppExit, Interrupted, Limit }
public sealed record Period(int From, int To, Phase Phase, Label Label)
{
    public int Samples { get; init; }
    public int ProcessPeak { get; init; }
    public int LastProcesses { get; init; }
    public long PeakMemory { get; init; }
    public long LastMemory { get; init; }
    public double CpuSum { get; init; }
    public int CpuSamples { get; init; }
    public double PeakCpu { get; init; }
    public bool Sustained { get; init; }
    public int Alerts { get; init; }
    public int UploadAlerts { get; init; }
    public int LowRateAlerts { get; init; }
    public int FlowSamples { get; init; }
    public int PartialSamples { get; init; }
    public int AppSamples { get; init; }
    public long Up { get; init; }
    public long Down { get; init; }
    public long Loop { get; init; }
    public long BoundaryUp { get; init; }
    public long BoundaryDown { get; init; }
    public long RelayUp { get; init; }
    public long UnknownUp { get; init; }
    public long PhysicalUp { get; init; }
    public long PhysicalDown { get; init; }
    public int PhysicalSamples { get; init; }
    public int SocketSamples { get; init; }
    public int PeakRemoteTcp { get; init; }
    public int PeakLocalTcp { get; init; }
    public int PeakUdp { get; init; }
    public int ListenerSamples { get; init; }
    public int PeakLocalListeners { get; init; }
    public int PeakOtherListeners { get; init; }
    public int? LastLocalListeners { get; init; }
    public int? LastOtherListeners { get; init; }
    // Display name for the user's own local history. Excluded from both exports.
    public string SoleHelper { get; init; } = "";
    public int ActiveComponents { get; init; }
    public int RegisteredServices { get; init; }
    public int LoginEntries { get; init; }
    public int RegisteredTasks { get; init; }
    [JsonIgnore] public bool Running => Phase is Phase.Visible or Phase.Hidden or Phase.Helpers or Phase.Background;
    [JsonIgnore] public bool Complete => FlowSamples > 0 && FlowSamples == Samples && PartialSamples == 0;
    [JsonIgnore] public int Duration => To - From;
}
public sealed record StudyRecord(Guid Key, string AppId, string Name, DateTime Started, Finish Finish,
    Review Review, Period[] Periods)
{
    // Optional annotations keep 0.3.0 study JSON readable without a migration.
    public ResidualWatch? Residual { get; init; }
    public RuleTrial? Trial { get; init; }
    [JsonIgnore] public bool Active => Finish == Finish.Running;
    [JsonIgnore] public int Elapsed => Periods.LastOrDefault()?.To ?? 0;
    [JsonIgnore] public int Alerts => Periods.Sum(p => p.Alerts);
}

/// <summary>Observed association processes after the user marked Exit. This is evidence to read, never an alert or action.</summary>
public sealed record ResidualWatch(int Started, int LastSeen, int? Ended, int Samples, int ProcessPeak,
    int LastProcesses, long PeakMemory, long LastMemory, string SoleHelper, bool Present, bool Reappeared);

/// <summary>A candidate local rule evaluated against live study windows. It never emits a Notice.</summary>
public sealed record RuleTrial(Rule Rule, string Scope, int Started, int Evaluated, int Matched, int Skipped,
    int FirstMatch, int LastMatch, bool Active);

/// <summary>One active, bounded study owned by the application, independent of its windows.</summary>
public sealed class StudyBook
{
    readonly Ledger db;
    readonly object gate = new();
    ContextSampler sampler = new();
    StudyRecord? latest;
    Label label;
    long origin, last, saved;
    bool seen, visible;
    DateTime lastTrialSample;
    public StudyRecord? Current { get { lock (gate) return latest; } }
    public StudyBook(Ledger data)
    {
        db = data;
        latest = db.Studies(1).FirstOrDefault();
        if (latest?.Active == true)
        {
            latest = latest with
            {
                Finish = Finish.Interrupted,
                Trial = latest.Trial is { Active: true } trial ? trial with { Active = false } : latest.Trial
            };
            db.SaveStudy(latest);
        }
    }
    public bool Start(string id, string name, long? tick = null)
    {
        lock (gate)
        {
            if (latest?.Active == true || string.IsNullOrEmpty(id) || id.StartsWith('@')) return false;
            var next = new StudyRecord(Guid.NewGuid(), id, name, DateTime.Now, Finish.Running, Review.Pending, []);
            db.SaveStudy(next);
            latest = next;
            seen = visible = false; label = Label.Automatic;
            origin = last = saved = tick ?? Environment.TickCount64;
            sampler = new();
            return true;
        }
    }
    public void Mark(Label next) { lock (gate) { if (latest?.Active == true) label = next; } }
    public Label Marker { get { lock (gate) return label; } }
    public bool StartTrial(Rule rule, string scope)
    {
        lock (gate)
        {
            if (latest?.Active != true || latest.Trial is { Active: true } || string.IsNullOrWhiteSpace(scope)) return false;
            latest = latest with { Trial = new RuleTrial(rule, scope, latest.Elapsed, 0, 0, 0, -1, -1, true) };
            lastTrialSample = default;
            db.SaveStudy(latest);
            return true;
        }
    }
    public bool StopTrial()
    {
        lock (gate)
        {
            if (latest?.Trial is not { Active: true } trial) return false;
            latest = latest with { Trial = trial with { Active = false } };
            db.SaveStudy(latest);
            return true;
        }
    }
    public void Rate(Review value)
    {
        lock (gate)
        {
            if (latest is not { Active:false }) return;
            latest = latest with { Review = value };
            db.SaveStudy(latest);
        }
    }
    public void End(Finish why = Finish.Manual)
    {
        lock (gate)
        {
            if (latest?.Active != true) return;
            latest = latest with
            {
                Finish = why,
                Trial = latest.Trial is { } trial ? trial with { Active = false } : null
            };
            db.SaveStudy(latest);
        }
    }
    public void Reset() { lock (gate) { latest = null; } }
    public void Update(Snapshot s, long? tick = null, NetworkContext? context = null)
    {
        lock (gate)
        {
            if (latest is not { Active:true } previous) return;
            long now = tick ?? Environment.TickCount64;
            if (now < last) return;
            int second = (int)Math.Min(int.MaxValue, (now - origin) / 1000);
            bool missed = now - last > 12000;
            var id = previous.AppId;
            var app = s.Frame.Apps.FirstOrDefault(x => x.Id == id);
            bool running = app is { Exited:false };
            bool limited = s.Frame.ProcessSnapshotLimited || s.Frame.WindowSnapshotLimited;
            var phase = limited ? Phase.Limited : !running ? (seen ? Phase.Absent : Phase.Waiting) :
                app!.HasWindow ? Phase.Visible : app.MainEnded ? Phase.Helpers :
                visible || app.WasVisible ? Phase.Hidden : Phase.Background;
            seen |= running || app?.SeenRunning == true;
            visible |= app is { HasWindow:true } or { WasVisible:true };
            var ctx = context ?? sampler.Read(app);
            var list = previous.Periods.ToList();
            if (missed) list.Add(new((int)((last - origin) / 1000), second, Phase.Break, Label.Automatic));
            last = now;
            var prior = list.LastOrDefault();
            bool changed = prior == null || prior.Phase != phase || prior.Label != label;
            if (changed) list.Add(new(second, second, phase, label));
            var p = list[^1];
            bool measured = s.Traffic.Available && !missed;
            bool complete = measured && !s.Traffic.Incomplete && !limited;
            // ETW flush and UI state are asynchronous. Preserve the first sample separately.
            bool boundary = changed || second - p.From < 3;
            var appBytes = measured && running ? s.Current.GetValueOrDefault(id) : null;
            long tx = appBytes?.Sent ?? 0, rx = appBytes?.Received ?? 0;
            var cpu = running && app!.Processes.Any(x => x.CpuPercent.HasValue) ? app.CpuPercent : (double?)null;
            var socket = ctx.Sockets;
            string helper = running && app!.Processes.Count == 1 && !app.HasWindow && !limited
                ? Path.GetFileName(app.Processes[0].Name) : "";
            if (helper.Length > 120 || helper.Any(char.IsControl)) helper = "";
            var physical = missed ? null : ctx.Physical;
            var alerts = s.NewAlerts.Where(x => x.AppId == id).ToArray();
            list[^1] = p with
            {
                To = second,
                Samples = p.Samples + 1,
                ProcessPeak = Math.Max(p.ProcessPeak, app?.Processes.Count ?? 0),
                LastProcesses = app?.Processes.Count ?? 0,
                ActiveComponents = app?.Components.Count(x => x.Active && x.Kind is ComponentKind.Driver or ComponentKind.Service) ?? 0,
                RegisteredServices = app?.Components.Count(x => x.Kind == ComponentKind.Service) ?? 0,
                LoginEntries = app?.Components.Count(x => x.Kind == ComponentKind.Startup && x.Active) ?? 0,
                RegisteredTasks = app?.Components.Count(x => x.Kind == ComponentKind.Task) ?? 0,
                CpuSamples = p.CpuSamples + (cpu.HasValue ? 1 : 0),
                CpuSum = p.CpuSum + (cpu ?? 0),
                PeakCpu = Math.Max(p.PeakCpu, cpu ?? 0),
                PeakMemory = Math.Max(p.PeakMemory, app?.WorkingSet ?? 0),
                LastMemory = app?.WorkingSet ?? 0,
                Sustained = p.Sustained || app?.Trace.SustainedResource != null,
                Alerts = p.Alerts + alerts.Length,
                UploadAlerts = p.UploadAlerts + alerts.Count(x => x.Kind == NoticeKind.Upload),
                LowRateAlerts = p.LowRateAlerts + alerts.Count(x => x.Kind == NoticeKind.Upload && x.Title.Contains("长时间")),
                FlowSamples = p.FlowSamples + (measured ? 1 : 0),
                PartialSamples = p.PartialSamples + (measured && !complete ? 1 : 0),
                AppSamples = p.AppSamples + (measured && running && !boundary ? 1 : 0),
                Up = p.Up + (boundary ? 0 : tx),
                Down = p.Down + (boundary ? 0 : rx),
                BoundaryUp = p.BoundaryUp + (boundary ? tx : 0),
                BoundaryDown = p.BoundaryDown + (boundary ? rx : 0),
                Loop = p.Loop + (appBytes?.Local ?? 0),
                RelayUp = p.RelayUp + (measured ? s.Current.GetValueOrDefault(Engine.Relay)?.Sent ?? 0 : 0),
                UnknownUp = p.UnknownUp + (measured ? s.Current.GetValueOrDefault(Engine.Unknown)?.Sent ?? 0 : 0),
                PhysicalSamples = p.PhysicalSamples + (physical.HasValue ? 1 : 0),
                PhysicalUp = p.PhysicalUp + (physical?.Sent ?? 0),
                PhysicalDown = p.PhysicalDown + (physical?.Received ?? 0),
                SocketSamples = p.SocketSamples + (socket.HasValue ? 1 : 0),
                PeakRemoteTcp = Math.Max(p.PeakRemoteTcp, socket?.NonLoopbackTcp ?? 0),
                PeakLocalTcp = Math.Max(p.PeakLocalTcp, socket?.LoopbackTcp ?? 0),
                PeakUdp = Math.Max(p.PeakUdp, socket?.UdpPorts ?? 0),
                ListenerSamples = p.ListenerSamples + (socket is { LoopbackListeners: not null, OtherListeners: not null } ? 1 : 0),
                PeakLocalListeners = Math.Max(p.PeakLocalListeners, socket?.LoopbackListeners ?? 0),
                PeakOtherListeners = Math.Max(p.PeakOtherListeners, socket?.OtherListeners ?? 0),
                LastLocalListeners = socket?.LoopbackListeners, LastOtherListeners = socket?.OtherListeners,
                SoleHelper = helper
            };
            var trial = previous.Trial;
            if (trial is { Active: true } && s.RuleSamples.TryGetValue(id, out var trialSample) && trialSample.At > lastTrialSample)
            {
                lastTrialSample = trialSample.At;
                if (trialSample.Partial || trial.Scope.Length == 0 || trialSample.Scope != trial.Scope)
                    trial = trial with { Skipped = trial.Skipped + 1 };
                else
                {
                    bool trialHit = trial.Rule.Matches(trialSample);
                    trial = trial with
                    {
                        Evaluated = trial.Evaluated + 1,
                        Matched = trial.Matched + (trialHit ? 1 : 0),
                        FirstMatch = trialHit && trial.FirstMatch < 0 ? second : trial.FirstMatch,
                        LastMatch = trialHit ? second : trial.LastMatch
                    };
                }
            }
            var residual = previous.Residual;
            bool canObserveResidual = !limited && !missed;
            if (residual != null || (label == Label.Exit && canObserveResidual))
            {
                if (running && phase == Phase.Visible)
                {
                    if (residual is { Present: true })
                        residual = residual with { Present = false, Ended = second };
                }
                else if (running && canObserveResidual)
                {
                    int count = app!.Processes.Count;
                    residual = residual == null
                        ? new(second, second, null, 1, count, count, app.WorkingSet, app.WorkingSet, helper, true, false)
                        : residual with
                        {
                            LastSeen = second,
                            Ended = null,
                            Samples = residual.Samples + 1,
                            ProcessPeak = Math.Max(residual.ProcessPeak, count),
                            LastProcesses = count,
                            PeakMemory = Math.Max(residual.PeakMemory, app.WorkingSet),
                            LastMemory = app.WorkingSet,
                            SoleHelper = helper,
                            Present = true,
                            Reappeared = residual.Reappeared || !residual.Present
                        };
                }
                else if (!running && canObserveResidual && residual is { Present: true })
                    residual = residual with { Present = false, Ended = second };
            }
            latest = previous with { Periods = list.ToArray(), Residual = residual, Trial = trial };
            if (second >= 7200 || list.Count >= 512) End(Finish.Limit);
            else if (changed || now - saved >= 30000 || alerts.Length != 0) { db.SaveStudy(latest); saved = now; }
        }
    }
}

public sealed partial class Ledger
{
    internal void SaveStudy(StudyRecord value)
    {
        lock (db) Run(@"INSERT INTO studies(key,at,report) VALUES($p0,$p1,$p2)
          ON CONFLICT(key) DO UPDATE SET report=excluded.report", value.Key.ToString("N"),
            Stamp(value.Started), JsonSerializer.Serialize(value));
    }
    public List<StudyRecord> Studies(int limit = 8)
    {
        lock (db)
        {
            var results = new List<StudyRecord>();
            foreach (var payload in Query("SELECT report FROM studies ORDER BY at DESC,rowid DESC LIMIT $p0",
                row => row.GetString(0), Math.Clamp(limit, 1, 100)))
            {
                if (payload.Length > 2000000) continue;
                try
                {
                    if (JsonSerializer.Deserialize<StudyRecord>(payload) is { Periods.Length: <= 514, Name:not null, AppId:not null } item
                        && item.Periods.All(p => p != null)) results.Add(item);
                }
                catch (JsonException) { }
            }
            return results;
        }
    }
}
