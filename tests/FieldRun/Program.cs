using System.Diagnostics;
using System.Text.Json;
using Afterglow.Core;
using Afterglow.Rules;
using Afterglow.Shared;
using System.Text.Encodings.Web;

// Run the same monitor, engine and study code without showing the user's app list.
// Only a fixed action vocabulary is accepted. Nothing in a control file reaches the probe.
if (args.Length < 2 || !File.Exists(args[0]) || !Path.IsPathFullyQualified(args[0]))
    throw new ArgumentException("Specify the full, verified executable path and a new result directory.");
var target = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
if (Directory.Exists(output)) throw new ArgumentException("Use a new output directory.");
Directory.CreateDirectory(output);
bool authorizeOnce = args.Contains("--collect-once");
bool smoke = args.Contains("--smoke");
var primary = new AppIdentity().Resolve(target);
var folder = Path.GetDirectoryName(target)!;
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
using var database = new Ledger(":memory:");
using var monitor = new AppMonitor();
using var trial = new TrialFeed();
var engine = new Engine(database, new Settings { Notify = false });
var study = new StudyBook(database);
var sampler = new ContextSampler();
study.Start(primary.Id, "Target");
using var me = Process.GetCurrentProcess();
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, ev) => { ev.Cancel = true; stop.Cancel(); };
var clock = Stopwatch.StartNew();
var previous = "";
int errors = 0;
var nextReport = TimeSpan.Zero;
void Store(string name, string value)
{
    var path = Path.Combine(output, name);
    File.WriteAllText(path + ".part", value);
    File.Move(path + ".part", path, true);
}
void Save()
{
    Store("study.json", StudyReport.Json(study.Current!));
    Store("study.md", StudyReport.Markdown(study.Current!));
}
if (authorizeOnce && !smoke) trial.Start();
try
{
    while (!stop.Token.IsCancellationRequested && study.Current?.Active == true)
    {
        var control = Path.Combine(output, "marker.txt");
        var action = File.Exists(control) ? File.ReadAllText(control).Trim() : "";
        if (action == "Finish" || (smoke && clock.Elapsed.TotalSeconds >= 10)) break;
        if (Enum.TryParse<Label>(action, out var flag) && Enum.IsDefined(flag)) study.Mark(flag);
        try
        {
            var frame = monitor.Poll(primary.Id);
            var snap = engine.Update(frame, trial.Drain(), DateTime.Now);
            var app = frame.Apps.FirstOrDefault(x => x.Id == primary.Id);
            var relatedOutside = frame.Apps.Where(x => x.Id != primary.Id)
                .SelectMany(x => x.Processes).Count(x => x.Path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase));
            var detail = sampler.Read(app);
            study.Update(snap, context: detail);
            var p = study.Current!.Periods.Last();
            var bytes = snap.Current.GetValueOrDefault(primary.Id);
            var phase = p.Phase.ToString();
            var status = new { seconds = (int)clock.Elapsed.TotalSeconds, phase, marker = p.Label.ToString(), stageSeconds = p.Duration,
                processes = p.LastProcesses, ungrouped = relatedOutside, p.ActiveComponents, p.RegisteredServices, p.RegisteredTasks, p.LoginEntries, p.FlowSamples, p.PartialSamples,
                p.AppSamples, p.Up, p.Down, p.Loop, p.BoundaryUp, p.PeakMemory, p.PhysicalSamples, p.PhysicalUp, p.PhysicalDown, p.SocketSamples, p.PeakRemoteTcp, p.PeakLocalTcp, p.PeakUdp,
                currentCpu = app == null ? (double?)null : Math.Round(app.CpuPercent, 3), p.Alerts, study.Current.Active,
                trial.Health, errors, registration = primary.Source };
            Store("progress.json", JsonSerializer.Serialize(status, json));
            var sample = new { status.seconds, phase, status.marker, status.processes, status.ungrouped, status.currentCpu,
                workingSet = app?.WorkingSet, app?.MainEnded, app?.WasVisible, snap.Traffic.Available, snap.Traffic.Incomplete,
                tx = bytes?.Sent, rx = bytes?.Received, loop = bytes?.Local, p.PeakRemoteTcp,
                p.ActiveComponents, p.RegisteredServices, p.LoginEntries, p.RegisteredTasks, detail.Sockets, detail.Physical,
                relay = snap.Current.GetValueOrDefault(Engine.Relay)?.Sent, unknown = snap.Current.GetValueOrDefault(Engine.Unknown)?.Sent,
                measuredCpu = app?.Processes.Any(x => x.CpuPercent.HasValue) ?? false,
                app?.GpuPercent, app?.IOReadBytesPerSecond, app?.IOWriteBytesPerSecond,
                alert = snap.NewAlerts.Any(x => x.AppId == primary.Id), notice = snap.NewAlerts.Any(x => x.AppId == primary.Id && x.Kind == NoticeKind.Upload) };
            File.AppendAllText(Path.Combine(output, "samples.jsonl"), JsonSerializer.Serialize(sample, json) + "\n");
            var change = phase + status.marker + trial.Health.Message + p.Alerts;
            if (change != previous || clock.Elapsed > nextReport)
            {
                Console.WriteLine($"{status.seconds}s {phase} {p.Label} processes={p.LastProcesses}, other={relatedOutside}, probe={trial.Health.Message}");
                Save(); previous = change; nextReport = clock.Elapsed.Add(TimeSpan.FromSeconds(30));
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Sample failed " + e.GetType().Name);
            if (++errors >= 5) throw;
        }
        await Task.Delay(3000, stop.Token);
    }
}
catch (OperationCanceledException) when (stop.Token.IsCancellationRequested) { }
finally
{
    study.End();
    await trial.StopAsync();
    engine.Flush(true);
    Save();
    Store("progress.json", JsonSerializer.Serialize(new { active = false, lastPhase = study.Current?.Periods.LastOrDefault()?.Phase.ToString(), errors, trial.Health }, json));
    Store("finished.json", JsonSerializer.Serialize(new { stopped = true, errors, trial.Health,
        duration = clock.Elapsed.TotalSeconds, cpu = me.TotalProcessorTime.TotalSeconds / clock.Elapsed.TotalSeconds / Environment.ProcessorCount * 100 }, json));
    Console.WriteLine("Finished " + trial.Health.Message);
}
