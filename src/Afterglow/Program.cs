global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;
global using System.Windows;
global using System.Windows.Controls;
global using System.Windows.Media;
global using System.Windows.Input;
global using Afterglow.Rules;
global using Afterglow.Core;
global using Afterglow.Actions;
global using Forms = System.Windows.Forms;
using System.Windows.Threading;
using Afterglow.Shared;
using System.Diagnostics;
using System.Security.Principal;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DesktopTests")]
namespace Afterglow.Desktop;

internal sealed class Program : Application
{
#if FIELD_LAB
    internal static readonly bool Lab = true;
#else
    internal static readonly bool Lab = false;
#endif
    static string Signal => Lab ? @"Local\Afterglow.Lab.Show" : @"Local\Afterglow.Show";
#if OBSERVATION_ONLY
    internal static readonly bool ObservationOnly = true;
#else
    internal static readonly bool ObservationOnly = false;
#endif
    internal static bool Preview => ObservationOnly && !Lab;
    [STAThread]
    public static void Main(string[] args)
    {
        using var mutex = new Mutex(true, (Lab ? @"Local\Afterglow.Lab." : @"Local\Afterglow.Shell.") + WindowsIdentity.GetCurrent().User!.Value, out bool owner);
        if (!owner) { try { using var e = EventWaitHandle.OpenExisting(Signal); e.Set(); } catch { } return; }
        try { new Program().Run(); }
        catch (Exception e) { MessageBox.Show("余迹无法启动。" + e.Message, "余迹", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { mutex.ReleaseMutex(); }
    }
    readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Lab ? "AfterglowLab" : ObservationOnly ? "AfterglowPreview" : "Afterglow");
    internal Program(string? rootOverride = null)
    {
        if (rootOverride != null) { root = rootOverride; testMode = true; }
    }
    readonly bool testMode;
    internal Snapshot? Latest => recent;
    Forms.NotifyIcon? tray;
    Shell? shell;
    readonly CancellationTokenSource stop = new();
    readonly TrafficClient client = new();
    readonly TrialFeed trial = new();
    StudyBook studies = null!;
    EventWaitHandle? signal;
    RegisteredWaitHandle? redirect;
    Settings settings = null!;
    Ledger db = null!;
    Engine engine = null!;
    Task? worker;
    Snapshot? recent;
    bool quitting;
    readonly HashSet<(DateTime, string, string)> dismissed = new();
    string fault = "";
    Notice? popup;
    internal string DataDir => root;
    internal HashSet<(DateTime, string, string)> Dismissed => dismissed;
    internal string Failure => fault;
    internal void Log(string summary)
    {
        try
        {
            string path = Path.Combine(root, "diagnostic.log");
            if (File.Exists(path) && new FileInfo(path).Length > 524288) File.Move(path, path + ".old", true);
            File.AppendAllText(path, DateTime.Now.ToString("s") + "  " + summary + Environment.NewLine);
        }
        catch { }
    }
    protected override void OnStartup(StartupEventArgs e)
    {
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        base.OnStartup(e); ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Directory.CreateDirectory(root);
        try { settings = Settings.Read(root); }
        catch { settings = new(); fault = "本地设置读取失败，正在使用默认值。"; }
        db = new(root); engine = new(db, settings); studies = new(db);
        signal = new EventWaitHandle(false, EventResetMode.AutoReset, testMode ? null : Signal);
        redirect = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => Dispatcher.InvokeAsync(() => Open()), null, -1, false);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开余迹", null, (_, _) => Open());
        menu.Items.Add("应用活动", null, (_, _) => Open(1));
        if (Lab) menu.Items.Add("单应用实测", null, (_, _) => Open(6));
        menu.Items.Add(Preview ? "事件记录" : "流量账单", null, (_, _) => Open(2));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("完全退出", null, (_, _) => Quit());
        tray = new Forms.NotifyIcon { Text = "余迹 · 正在启动", Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!), ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += (_, ev) => { if (ev.Button == Forms.MouseButtons.Left) Open(); };
        tray.BalloonTipClicked += (_, _) => { Open(); if (popup != null) shell?.ShowNotice(popup); };
        DispatcherUnhandledException += Handle;
        SessionEnding += (_, _) => Quit();
        Open();
        if (!ObservationOnly && !testMode) client.Start();
        worker = Task.Run(Poll);
    }
    void Handle(object o, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Log("界面操作失败 " + e.Exception.GetType().Name);
        MessageBox.Show("操作未完成。" + e.Exception.Message, "余迹", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    void Open(int page = -1)
    {
        if (quitting) return;
        if (shell == null)
        {
            shell = new Shell(db, settings, engine, Quit, root, dismissed, studies: studies, feed: trial);
            shell.Closed += (_, _) =>
            {
                shell = null;
                if (!quitting)
                    Dispatcher.InvokeAsync(() => { if (shell == null) GC.Collect(2, GCCollectionMode.Aggressive, true, true); }, DispatcherPriority.ApplicationIdle);
            };
            if (testMode) { shell.ShowActivated = false; shell.WindowStartupLocation = WindowStartupLocation.Manual; shell.Top = -12000; shell.Left = -12000; shell.ShowInTaskbar = false; }
            shell.Show();
            if (recent != null) shell.Accept(recent, fault);
        }
        if (page == 2) shell.AllHistory(Preview); else if (page >= 0) shell.Go(page);
        if (shell.WindowState == WindowState.Minimized) shell.WindowState = WindowState.Normal;
        if (!testMode) shell.Activate();
    }
    async Task Poll()
    {
        var token = stop.Token;
        AppMonitor? monitor = null;
        try
        {
            int round = 0; var startupNoted = new HashSet<string>();
            while (!token.IsCancellationRequested)
            {
                try
                {
                    monitor ??= new AppMonitor();
                    var m = monitor.Poll(Lab && studies.Current is { Active:true } selected ? selected.AppId : null);
                    if (round++ % 20 == 0)
                    {
                        var restored = ManualActions.Startups().Where(x => x.Reactivated).Select(x => x.Name).ToHashSet();
                        if (restored.Except(startupNoted).Any()) m = m with { Events = m.Events.Append(new Observation("@startup", "自启动项已恢复", string.Join("、", restored.Except(startupNoted)), true)).ToArray() };
                        startupNoted = restored;
                    }
                    var traffic = Lab ? trial.Drain() : ObservationOnly ? new TrafficFrame("免安装观察版 · 仅监测应用与系统变化", false, true, []) : client.Drain();
                    var data = engine.Update(m, traffic, DateTime.Now, Lab && (trial.StopRequested || studies.Current?.Active != true));
                    if (Lab)
                    {
                        studies.Update(data);
                        if (studies.Current?.Active != true && trial.Health.Busy) _ = trial.StopAsync();
                    }
                    if (!token.IsCancellationRequested) Dispatcher.InvokeAsync(() => Receive(data)).Task.Ignore();
                }
                catch (Exception ex)
                {
                    Log("采集失败 " + ex.GetType().Name + " " + ex.HResult);
                    if (!token.IsCancellationRequested) Dispatcher.InvokeAsync(() =>
                    {
                        if (fault.Length == 0 && settings.Notify) { popup = null; tray?.ShowBalloonTip(5000, "余迹", "应用监测暂时中断，正在重试。", Forms.ToolTipIcon.Warning); }
                        fault = "监测暂时中断。上次记录仅供参考，正在重试。"; shell?.ShowProblem(fault);
                    }).Task.Ignore();
                }
                try { await Task.Delay(3000, token); } catch (OperationCanceledException) { break; }
            }
        }
        finally { monitor?.Dispose(); }
    }
    void Receive(Snapshot data)
    {
        if (quitting) return;
        recent = data; fault = "";
        if (tray != null) tray.Text = data.Traffic.Available ? "余迹 · 正在监测" : "余迹 · 仅监测应用活动";
        dismissed.RemoveWhere(x => (DateTime.Now - x.Item1).TotalDays > 1);
        if (data.NewAlerts.Count > 0 && settings.Notify)
        {
            var e = popup = data.NewAlerts[0];
            tray?.ShowBalloonTip(5500, e.Name, e.Title + (data.NewAlerts.Count > 1 ? $" 等 {data.NewAlerts.Count} 项变化" : ""), Forms.ToolTipIcon.Warning);
        }
        shell?.Accept(data, fault);
    }
    internal void Quit()
    {
        if (quitting) return;
        quitting = true; stop.Cancel(); client.Dispose(); ManualActions.RestoreAll(); Shutdown();
    }
    protected override void OnExit(ExitEventArgs e)
    {
        quitting = true; stop.Cancel(); client.Dispose(); ManualActions.RestoreAll();
        if (tray != null) { tray.Visible = false; tray.ContextMenuStrip?.Dispose(); tray.Dispose(); }
        redirect?.Unregister(null); signal?.Dispose();
        var stopping = trial.StopAsync();
        try { if (worker == null || worker.Wait(4000)) { studies?.End(Finish.AppExit); engine?.Flush(true); db?.Dispose(); } else Log("采集端退出超时"); }
        catch (Exception ex) { Log("退出异常 " + ex.GetType().Name); }
        if (!stopping.Wait(5000)) Log("临时助手仍在停止");
        trial.Dispose();
        base.OnExit(e);
    }
}
internal static class Jobs { public static void Ignore(this Task t) { } }
