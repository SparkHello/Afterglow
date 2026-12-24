using Afterglow.Core;
using Afterglow.Rules;
using Afterglow.Shared;
using Afterglow.Desktop;
using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;

class DesktopTest
{
    static void Smoke()
    {
        var temp = Path.GetFullPath("work/monitor-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp); new Settings { Notify = false }.Write(temp);
        var app = new Program(temp);
        var p = Process.GetCurrentProcess(); var time = Stopwatch.StartNew(); var start = TimeSpan.Zero;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        int tick = 0, valid = 0, traces = 0;
        timer.Tick += (_, _) =>
        {
            tick++; p.Refresh();
            if (app.Latest is { } shot && shot.Frame.Apps.Count > 0) valid++;
            if (app.Latest?.Frame.Apps.Any(a => a.Trace.Points.Count >= 12) == true) traces++;
            if (tick == 3) { Console.WriteLine($"Apps {app.Latest?.Frame.Apps.Count}, traffic {app.Latest?.Traffic.Status}. Closing main window."); app.MainWindow.Close(); }
            if (tick == 6) { start = p.TotalProcessorTime; time.Restart(); }
            if (tick >= 6 && tick % 5 == 0) Console.WriteLine($"Tray working set {p.WorkingSet64 / 1048576d:F1} MiB, private commit {p.PrivateMemorySize64 / 1048576d:F1} MiB");
            if (tick >= 36)
            {
                Console.WriteLine($"Tray CPU {(p.TotalProcessorTime - start).TotalSeconds / time.Elapsed.TotalSeconds * 100 / Environment.ProcessorCount:F3} %, {time.Elapsed.TotalSeconds:F1}s. Snapshot checks {valid}.");
                timer.Stop(); app.Quit();
            }
        };
        timer.Start(); app.Run();
        if (valid < 25 || app.Windows.Count != 0) throw new Exception("Lifecycle incomplete");
        Console.WriteLine($"Live checks with at least 12 consecutive data points: {traces}");
        if (traces < 3) throw new Exception("Insufficient live trend samples");
        using var verify = new Ledger(temp);
        if (verify.History().Count == 0) throw new Exception("History missing");
        Console.WriteLine("PASS tray monitoring, SQLite and shutdown");
    }
    static IEnumerable<DependencyObject> Desc(DependencyObject o)
    {
        yield return o; for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) foreach (var c in Desc(VisualTreeHelper.GetChild(o, i))) yield return c;
    }
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--expect-lab") && (!Program.Lab || typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute),false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().All(x => x.Key != "ProbeHash" || x.Value?.Length != 64))) throw new Exception("Expected pinned lab");
        int hashIndex = Array.IndexOf(args, "--expected-probe-hash");
        if (hashIndex >= 0)
        {
            string expected = args[hashIndex + 1];
            if (!Program.Lab || expected.Length != 64 ||
                !typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
                    .Cast<System.Reflection.AssemblyMetadataAttribute>().Any(x => x.Key == "ProbeHash" &&
                        string.Equals(x.Value, expected, StringComparison.OrdinalIgnoreCase)))
                throw new Exception("Shipped probe differs from the desktop pin");
        }
        if (args.Contains("--expect-preview") && !Program.ObservationOnly) throw new Exception("Expected the read-only preview");
        if (args.Contains("--expect-installer") && Program.ObservationOnly) throw new Exception("Incorrect installer flavor");
        if (args.Contains("--smoke")) { Smoke(); return; }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var state = Path.GetFullPath("work/desktop-test-" + Guid.NewGuid().ToString("N"));
        var dest = Path.GetFullPath("work/previews"); Directory.CreateDirectory(dest);
        var options = new Settings();
        using var ledger = new Ledger(state);
        var engine = new Engine(ledger, options);
        var studies = new StudyBook(ledger);
        using var trial = new TrialFeed();
        var shell = new Shell(ledger, options, engine, () => { }, state, new(), studies: studies, feed: trial) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = -12000, ShowInTaskbar = false, ShowActivated = false, Width = 1040, Height = 720 };
        void Capture(string file, Window? other = null)
        {
            Window win = other ?? shell;
            win.UpdateLayout();
            win.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
            var surface = (FrameworkElement)win.Content;
            int width = (int)surface.ActualWidth, height = (int)surface.ActualHeight;
            Console.WriteLine($"{file}: {width} x {height}");
            if (width < 100 || height < 150) throw new Exception("Blank view");
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(surface);
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bitmap));
            using var fs = File.Create(Path.Combine(dest, file + ".png")); enc.Save(fs);
        }
        shell.Show();
        var now = DateTime.Now;
        var proc = Process.GetCurrentProcess();
        var inst = new ProcessItem(proc.Id, "Sample.exe", Environment.ProcessPath!, proc.StartTime.ToUniversalTime().Ticks) { IsPrimary = true };
        var sample = new AppSnapshot("example", "示例网盘", "窗口已收起，后台运行", false, 0.3, 57345678, [inst], ["已核对进程启动时间。"]) { WasVisible = true };
        var second = new AppSnapshot("app.heybox.accelerator", "小黑盒加速器", "已退出", false, 0, 0, [], ["TAP 已断开。"])
        {
            SeenRunning = true,
            Components = [new(ComponentKind.Driver, "heyboxfilter2", "运行中", true), new(ComponentKind.Startup, "HeyboxAccelerator", "已登记", true), new(ComponentKind.Firewall, "已启用的规则", "4 条")]
        };
        var frame = new MonitorFrame([sample, second], []);
        var first = engine.Update(frame, new TrafficFrame("未安装流量监测服务", false, true, []), now.AddMinutes(-1));
        shell.Accept(first, ""); Capture("offline");
        Snapshot live = first;
        for (int i = 0; i < 10; i++) live = engine.Update(frame, new TrafficFrame("已连接", true, false, [new TrafficRow(inst.Pid, 10 * 1024 * 1024, 2222222, 0, false, inst.StartUtcTicks)]), now.AddSeconds(-30 + 3 * i));
        shell.Accept(live, ""); shell.Go(0); Capture("home");
        for (int i = 1; i < 6; i++) { shell.Go(i); Capture("page" + i); }
        shell.Go(2);
        Desc(shell).OfType<Button>().First(x => x.Content?.ToString() == "流量账单").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Desc(shell).OfType<Expander>().First().IsExpanded = true;
        Capture("bill");
        shell.Go(1); shell.ShowNotice(live.Notices.First(x => x.AppId == "example")); Capture("detail");
        var button = Desc(shell).OfType<Button>().First(x => x.Content?.ToString() == "分析与专属规则");
        shell.Dispatcher.InvokeAsync(() => { var pop = app.Windows.Cast<Window>().First(win => win != shell); Capture("editor", pop); pop.Close(); }, DispatcherPriority.ApplicationIdle);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        shell.Dispatcher.InvokeAsync(() => { var pop = app.Windows.Cast<Window>().First(win => win != shell); Capture("diagnosis", pop); pop.Close(); }, DispatcherPriority.ApplicationIdle);
        shell.InspectEvent(live.Notices.First(x => x.AppId == "example"));
        void PressLink(string name) => Desc(shell).OfType<Button>().First(x => System.Windows.Automation.AutomationProperties.GetName(x) == name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var quiet = first with { Notices = [], NewAlerts = [] };
        shell.Go(5); shell.Accept(quiet, ""); Capture("options-offline");
        shell.Go(1); shell.Accept(quiet, "");
        shell.ShowNotice(new Notice(now, second.Id, second.Name, "已退出", "", false)); Capture("exit");
        if (!Shows("过滤驱动仍在运行") || Shows("heyboxfilter2") || Shows("系统代理")) throw new Exception("Detail hierarchy");
        PressLink("技术明细"); Capture("technical");
        if (!Shows("heyboxfilter2")) throw new Exception("Driver evidence missing");
        PressLink("如何理解这些结果"); Capture("explanation");
        if (Shows("heyboxfilter2") || !Shows("驱动可在主程序结束后继续运行")) throw new Exception("Help and raw data mixed");
        shell.Go(0); Capture("quiet");
        shell.AllHistory(); Desc(shell).OfType<Button>().First(x => x.Content?.ToString() == "只看提醒").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Capture("alerts");
        var points = Enumerable.Range(0, 41).Select(i => new ActivityPoint(i * 3000, i < 10 ? 4 + i % 5 : i == 40 ? 18 : 16 + i * 7 % 6, 92382412)).ToArray();
        var cpuApp = sample with
        {
            Name = "示例游戏启动器",
            CpuPercent = 18,
            Trace = new ActivityTrace(points, 30000, 90, -1, -1, MemoryTrend.Stable),
            Processes = [inst with { Name = "UpdateHelper.exe", CpuPercent = 17.2 }]
        };
        var cpuFrame = quiet with { Frame = new MonitorFrame([cpuApp, second], []) };
        shell.Go(1); shell.Accept(cpuFrame, ""); Capture("apps");
        shell.ShowNotice(new Notice(now, cpuApp.Id, cpuApp.Name, "高占用", "", true)); Capture("cpu");
        if (!Shows("持续偏高 1 分钟 30 秒") || Shows("18.0%")) throw new Exception("Sustained CPU presentation");
        var transient = cpuApp with { Trace = cpuApp.Trace with { CpuSeconds = 6, Points = points.Select((p, i) => i >= 10 && i < 38 ? p with { Cpu = 1 } : p).ToArray() } };
        shell.Accept(quiet with { Frame = new MonitorFrame([transient, second], []) }, ""); Capture("brief");
        if (!Shows("继续观察") || Shows("建议核查")) throw new Exception("Transient CPU state");
        PressLink("技术明细"); shell.Accept(cpuFrame, ""); Capture("cpu-details");
        if (!Shows("18.0%") || !Shows("建议核查")) throw new Exception("Details lost across refresh");
        shell.Go(6); Capture("lab-start");
        studies.Start(sample.Id, sample.Name, 0);
        for(int j = 0; j<40; j++)
        {
            if (j==14) studies.Mark(Afterglow.Rules.Label.Idle);
            if (j==21) studies.Mark(Afterglow.Rules.Label.Close);
            var demo = sample with { HasWindow = j<21, Processes = [inst with { CpuPercent = .3 }] };
            studies.Update(live with {Frame = new MonitorFrame([demo],[]), NewAlerts=[], Current = new Dictionary<string,Usage>
                { [sample.Id]=new(now,sample.Id,sample.Name,1240,555,0,0,0,false) }}, j*3000,new NetworkContext(new(16340,63722),new(4,1,2)));
        }
        shell.Accept(live with { Frame=new MonitorFrame([sample with {Processes=[inst with {CpuPercent=.3}]}],[]) }, "");
        shell.Go(6); Capture("lab-active");
        // The live button must be available, but no elevation should occur on entering this page.
        if (!Desc(shell).OfType<Button>().Any(x => x.Content?.ToString() == "核验流量" && x.IsEnabled)
            || trial.Health.Busy || trial.Health.Verified) throw new Exception("Unexpected trial start state");
        if (!Shows("窗口收起，进程仍在") || Shows("平均 / 峰值 CPU")) throw new Exception("Study hierarchy");
        shell.Width = 740; shell.Height = 570; Capture("lab-narrow");
        if (!studies.StartTrial(new Rule(1,1,6,false,"check"), Identity.Scope(sample))) throw new Exception("Unable to start study trial");
        var trialSample = new WindowSample(now.AddSeconds(119), sample.Id, sample.Name, Identity.Scope(sample), 4*1048576L, 12, false, true, false);
        var trialSnapshot = live with { Frame = new MonitorFrame([sample with { Processes=[inst with { CpuPercent=.3 }] }],[]),
            RuleSamples = new Dictionary<string, WindowSample> { [sample.Id] = trialSample }, NewAlerts=[], Notices=[] };
        studies.Update(trialSnapshot, 40*3000L, new NetworkContext(new(16340,63722),new(4,1,2)));
        shell.Accept(trialSnapshot, ""); shell.Go(6); Capture("lab-trial");
        if (!Shows("专属规则试运行 · 进行中") || !Shows("已评估 1 次采样窗口，命中 1 次")) throw new Exception("Study trial summary");
        studies.Mark(Afterglow.Rules.Label.Exit);
        var gone = sample with { SeenRunning=true, Processes=[], WorkingSet=0, Components=[new(ComponentKind.Startup, "Demo", "已登记", true)] };
        var oneHelper = sample with { Processes=[inst with { IsPrimary=false, Name="ExampleHelper.exe", Path="", HasWindow=false, CpuPercent=.01 }],
            MainEnded=true, WorkingSet=21069824, CpuPercent=.01, Components=gone.Components };
        var helperFrame = live with {Frame=new MonitorFrame([oneHelper],[]), Current=new Dictionary<string,Usage>(), NewAlerts=[], Notices=[]};
        for(int j=40; j<65; j++) studies.Update(helperFrame,j*3000,new NetworkContext(new(840,370),new(0,0,0,1,0)));
        shell.Accept(helperFrame,""); shell.Go(6);
        Desc(shell).OfType<Button>().First(x=>x.Content?.ToString()=="结束实测").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        shell.Width=1040; shell.Height=720; Capture("lab-helper");
        if (!Shows("ExampleHelper.exe") || !Shows("仅见本机监听") || !Shows("仍有 1 个关联进程"))
            throw new Exception("Missing local-only helper evidence");
        studies.Start(sample.Id,sample.Name,0);
        for(int j=0;j<40;j++)
        {
            if(j==14)studies.Mark(Afterglow.Rules.Label.Transfer);
            if(j==21)studies.Mark(Afterglow.Rules.Label.Close);
            var demo=sample with { HasWindow=j<21, Processes=[inst with {CpuPercent=.3,Path=""}] };
            studies.Update(live with {Frame=new MonitorFrame([demo],[]),NewAlerts=[], Current=new Dictionary<string,Usage>
                { [sample.Id]=new(now,sample.Id,sample.Name,1044,j==16?10485760:550,0,0,0,false) }},j*3000,new NetworkContext());
        }
        studies.Mark(Afterglow.Rules.Label.Exit);
        for(int j=40;j<250;j++) studies.Update(live with { Frame = new MonitorFrame([gone],[]),NewAlerts=[] },j*3000,new NetworkContext());
        shell.Accept(live with {Frame=new MonitorFrame([gone],[])},""); shell.Go(6);
        Desc(shell).OfType<Button>().First(x=>x.Content?.ToString()=="结束实测").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        shell.Width=1040; shell.Height=720; Capture("lab-finished");
        if (!Shows("以接收为主") || studies.Current?.Active == true || !Shows("未见关联进程") || !Shows("仅见少量发送") || !Shows("登录启动项")) throw new Exception("Study did not end");
        Desc(shell).OfType<Button>().First(x=>x.Content?.ToString()=="有误报").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (studies.Current?.Review!=Review.FalseAlarm) throw new Exception("Study feedback");
        shell.Accept(cpuFrame,""); shell.Go(1); shell.ShowNotice(new Notice(now,cpuApp.Id,cpuApp.Name,"高占用","",true)); PressLink("技术明细");
        shell.Width = 740; shell.Height = 570; PressLink("技术明细"); Capture("narrow-cpu"); shell.Go(0); Capture("narrow");
        shell.Close();
        shell = new Shell(ledger, options, engine, () => { }, state, new(), true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = -12000, ShowInTaskbar = false, ShowActivated = false, Width = 1040, Height = 720 };
        shell.Show();
        bool Shows(string text) => Desc(shell).OfType<TextBlock>().Any(x => x.Text.Contains(text));
        var calm = live with { Notices = [], NewAlerts = [] };
        shell.Accept(calm, ""); Capture("dark");
        if (!Shows("暂无需要处理的异常")) throw new Exception("Missing normal state");
        var stopped = engine.Update(frame, new TrafficFrame("辅助服务暂时不可用", false, true, []), now.AddSeconds(3));
        shell.Accept(stopped, ""); Capture("interruption");
        if (!Shows("流量统计已中断")) throw new Exception("Missing interrupted state");
        var restored = engine.Update(frame, new TrafficFrame("已连接", true, false, [new TrafficRow(0, 1024, 20, 0, false, 0)]), now.AddSeconds(6));
        shell.Accept(restored with { Notices = restored.Notices.Where(x => x.AppId == Engine.Coverage).ToArray() }, ""); Capture("unknown");
        if (!Shows("有部分流量无法确认") || !Shows("暂无需要处理的异常")) throw new Exception("Incorrect recovery or unknown-source hint");
        shell.Accept(cpuFrame, ""); shell.ShowNotice(new Notice(now, cpuApp.Id, cpuApp.Name, "高占用", "", true)); Capture("dark-cpu");
        shell.Close(); app.Shutdown();
        Console.WriteLine("PASS Desktop views");
    }
}
