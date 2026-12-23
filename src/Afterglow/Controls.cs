using Microsoft.Win32;
using System.Diagnostics;
using System.Text;
namespace Afterglow.Desktop;

internal sealed partial class Shell
{
    Window Popup(string name, int width, int height) => new()
    {
        Title = name + "  ·  余迹",
        Width = Math.Min(width, SystemParameters.WorkArea.Width * .95),
        Height = Math.Min(height, SystemParameters.WorkArea.Height * .9),
        Owner = this,
        Background = C("Bg"),
        Foreground = C("Ink"),
        FontSize = 13,
        FontFamily = FontFamily,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ShowInTaskbar = false,
        MinWidth = 380,
        MinHeight = 260
    };
    void DialogContent(Window dlg, FrameworkElement child)
    {
        dlg.Resources = Resources; child.Margin = new(23);
        dlg.Content = new ScrollViewer { Background = C("Bg"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = child };
        dlg.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) dlg.Close(); }; dlg.ShowDialog();
    }
    void Receipt(string app, string name, string title, ActionResult result)
    {
        engine.Record(new(DateTime.Now, app, name, title + (result.Success ? " · 已完成" : " · 未完成"), result.Message, false));
        if (IsVisible) { Draw(); MessageBox.Show(this, result.Message, title, MessageBoxButton.OK, result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning); }
    }
    void ProcessDialog(AppSnapshot a, ProcessItem p)
    {
        var dlg = Popup("进程与操作", 540, 510); var target = new ActionTarget(p.Pid, p.StartUtcTicks, p.Path);
        if (Program.ObservationOnly)
        {
            var selected = Find(a.Id)?.Processes.FirstOrDefault(x => x.Pid == p.Pid && x.StartUtcTicks == p.StartUtcTicks);
            var info = V(T(p.Name, 19, "Ink", true), Gap(T(a.Name, 13, "Dim"), 5));
            var rows = V();
            FactTo(rows, "当前状态", selected == null ? "已不在列表中" : selected.HasWindow ? "窗口可见" : selected.IsPrimary ? "主程序" : "后台组件");
            FactTo(rows, "启动时间", target.StartTimeUtc.ToLocalTime().ToString("g"));
            var details = V(); FactTo(details, "进程编号", p.Pid.ToString());
            FactTo(details, "CPU 占用", selected?.CpuPercent is double cpu ? StudyReport.CpuText(cpu, compact: true) : "暂无数据");
            details.Children.Add(Gap(T("程序位置", 13, "Dim"), 8));
            details.Children.Add(Gap(new TextBox { Text = p.Path, IsReadOnly = true, TextWrapping = TextWrapping.Wrap }, 5));
            info.Children.Add(Gap(Panel(V(rows, Divider(), Disclosure("技术明细", details))), 18));
            info.Children.Add(Gap(Btn("返回", dlg.Close, "Blue"), 17));
            dlg.Title = "进程详情  ·  余迹"; DialogContent(dlg, info); return;
        }
        var check = ManualActions.Check(target);
        var panel = V(T(p.Name, 19, "Ink", true), Gap(T($"PID {p.Pid}    ·    启动于 {target.StartTimeUtc.ToLocalTime():g}", 13, "Dim"), 8),
          Gap(T(p.Path, 13, "Dim"), 12), Gap(Panel(T(check.Message, 13, check.Success ? "Sea" : "Gold")), 14));
        bool relay = a.Id == "app.clash.verge" || p.Name.Contains("mihomo", StringComparison.OrdinalIgnoreCase);
        if (check.Success && !relay)
        {
            var buttons = Choices();
            var minutes = new TextBox { Text = "10", Width = 68, MaxLength = 2 };
            var selection = H(minutes, Gap(T(" 分钟后恢复（1–60 分钟）", 12, "Dim"), 0, 7));
            void Enable(bool active) { buttons.IsEnabled = active; minutes.IsEnabled = active; }
            async void CloseOne(bool force)
            {
                if (!Confirm(force ? "强制结束" : "请求退出", force ?
                 $"强制结束 {p.Name}（PID {p.Pid}）？未保存内容可能丢失，此操作不可撤销。" :
                 $"向 {p.Name}（PID {p.Pid}）请求关闭窗口？应用可能保留在托盘。")) return;
                Enable(false); var r = await ManualActions.CloseAsync(target, force); dlg.Close(); Receipt(a.Id, a.Name, force ? "强制结束" : "请求退出", r);
            }
            async void Limit()
            {
                if (!int.TryParse(minutes.Text, out var duration) || duration < 1 || duration > 60) { MessageBox.Show(dlg, "请填写 1 至 60 分钟。"); return; }
                if (!Confirm("临时限制联网", $"限制当前用户运行的 {p.Name} 同一路径下全部实例联网 {duration} 分钟？\n\n下载、同步和登录可能中断。需要管理员授权。可在首页提前恢复，完全退出余迹也会解除限制。")) return;
                Enable(false); var (result, lease) = await ManualActions.LimitAsync(target, duration);
                if (lease != null) { if (closing.IsCancellationRequested && Application.Current?.Windows.Count == 0) await lease.RestoreAsync(); else leases.Add(lease); }
                dlg.Close(); Receipt(a.Id, a.Name, "临时限制联网", result);
            }
            var c = Btn("请求退出", () => CloseOne(false)); c.IsEnabled = p.HasWindow;
            buttons.Children.Add(c); buttons.Children.Add(Gap(Btn("临时断网", Limit), 0, 6)); buttons.Children.Add(Gap(Btn("强制结束", () => CloseOne(true), "Paper", "Red"), 0, 6));
            panel.Children.Add(Gap(T("临时断网时长", 13, "Ink", true), 17)); panel.Children.Add(Gap(selection, 7));
            panel.Children.Add(Gap(T("仅处理明确选择的程序。临时规则影响同一路径下的所有实例，不保证立即中断经代理建立的连接。", 13, "Dim"), 12));
            panel.Children.Add(Gap(buttons, 18));
        }
        else if (relay) panel.Children.Add(Gap(T("这是共享代理。请回到原应用处理，避免其他程序掉线。", 13, "Gold"), 14));
        panel.Children.Add(Gap(Btn("返回", () => dlg.Close(), "Clear", "Blue"), 12)); DialogContent(dlg, panel);
    }
    void ActiveLeases()
    {
        foreach (var lease in leases.Where(l => l.Active).ToArray())
        {
            var label = Path.GetFileName(lease.Target.ExePath);
            var r = Btn("恢复联网", async () =>
            {
                if (!Confirm("解除限制", "现在解除 " + label + " 的临时联网限制？")) return;
                var result = await lease.RestoreAsync();
                Receipt("@limit", label, "恢复联网", result);
            });
            Add(Panel(Row(V(T(label + " · 已添加限网规则", 14, "Gold", true), Gap(T($"计划在 {lease.ExpiresAt:HH:mm} 恢复。请核对应用是否仍在发送。", 12, "Dim"), 4)), r), "Sand", 14, 12, false));
        }
    }
    string? historyId;
    string historyName = "";
    int days = 1;
    bool timeline = true, alertsOnly;
    void History()
    {
        Heading(historyId == null ? "历史账单" : historyName, timeline ? "按时间查看应用退出、异常和系统变化。" : "仅统计实际观测到的传输。", Link("刷新", Draw, "\uE72C"));
        var tabs = Choices(Btn("事件记录", () => { timeline = true; Draw(); }, timeline ? "Blue" : "Paper"), Btn("流量账单", () => { timeline = false; Draw(); }, !timeline ? "Blue" : "Paper"));
        if (historyId != null) tabs.Children.Add(Btn("全部应用", () => { historyId = null; Draw(); }, "Clear", "Blue"));
        Add(tabs, 0);
        if (timeline)
        {
            var notes = db.History(historyId, 150, alertsOnly);
            Section(alertsOnly ? "最近提醒" : "最近事件", Choices(Btn(alertsOnly ? "显示全部" : "只看提醒", () => { alertsOnly = !alertsOnly; Draw(); }, "Clear", "Blue"), Btn("导出本地日志", () =>
            {
                if (!Confirm("保存本地日志", "日志可能含应用名、路径等本机信息。仅供本机排查，如需交给 AI，请点开一条记录并导出脱敏报告。")) return;
                SaveText(this, "余迹记录.txt", string.Join(Environment.NewLine, notes.Select(x => $"{x.At:s}  {x.Name}  {x.Title}  {x.Detail}")));
            })));
            if (notes.Count > 0) Add(NoticeList(notes, true), 5);
            else Add(Note(alertsOnly ? "暂无提醒" : "还没有记录", alertsOnly ? "可显示全部事件，查看普通的状态变化。" : "应用退出或重启时，变化将出现在这里。"));
            return;
        }
        if (Program.Preview && current?.Traffic.Available != true)
        {
            Add(Note("观察版未监测流量", "无法查看上传和下载量。应用退出、资源占用和启动变化可在事件记录中查看。"));
            return;
        }
        var filter = Choices();
        foreach (var d in new[] { 1, 7, 30 }) filter.Children.Add(Btn(d == 1 ? "今天" : "近 " + d + " 天", () => { days = d; Draw(); }, d == days ? "Tint" : "Clear", "Blue"));
        Add(filter);
        engine.Flush();
        var from = DateTime.Today.AddDays(1 - days);
        var to = DateTime.Now.AddSeconds(1);
        var hourly = days == 1;
        var data = db.Bill(from, to);
        var coverage = data.FirstOrDefault(x => x.Id == Engine.Coverage);
        if (coverage == null || coverage.Partial)
            Add(Panel(T("选定日期存在未监测或不完整时段。账单只统计余迹运行期间观测到的数据。", 13, "Gold"), "Sand", 14, 12, false));
        var bill = data.Where(x => x.Id != Engine.Coverage && (historyId == null || x.Id == historyId)).ToList();
        if (bill.Count == 0) { Add(Panel(T("此时段没有可用的流量记录。请在设置中查看监测状态。", 13, "Dim"))); return; }
        var p = V();
        foreach (var x in bill)
        {
            var title = x.Name + (x.Partial ? " · 部分记录" : "");
            var exp = Disclosure(title, Lines(new[]{$"发送 {Bytes(x.Sent)}     接收 {Bytes(x.Received)}",
                x.Id.StartsWith('@')?"仅作单列参考，无法可靠分摊到应用。":$"后台发送 {Bytes(x.Background)}，其中关窗后 {Bytes(x.AfterClose)}。",
                $"本机回环发送 {Bytes(x.Local)}，不算入外部发送。"}));
            var timelineBox = V();
            ((StackPanel)exp.Content).Children.Add(Gap(timelineBox, 9));
            exp.Expanded += (_, _) =>
            {
                if (timelineBox.Children.Count != 0) return;
                timelineBox.Children.Add(T(hourly ? "分时记录 · 仅列有数据的小时" : "每日记录 · 仅列有数据的日期", 12, "Dim", true));
                foreach (var period in db.Breakdown(x.Id, from, to, hourly))
                {
                    var time = period.At.ToString(hourly ? "HH' 时'" : "MM-dd");
                    string label = $"{time}    ↑ {Bytes(period.Sent)}    ↓ {Bytes(period.Received)}";
                    if (period.AfterClose > 0) label += "    关窗后 ↑ " + Bytes(period.AfterClose);
                    if (period.Partial) label += "    部分记录";
                    timelineBox.Children.Add(Gap(T(label, 12, period.Partial ? "Gold" : "Dim"), 7));
                }
            };
            var state = x.Id.StartsWith('@') ? "单独统计" : x.AfterClose > 0 ? "关窗后仍有发送" : x.Background > 0 ? "有后台发送" : x.Sent > 0 ? "有发送记录" : x.Received > 0 ? "有接收记录" : "仅本机通信";
            exp.Header = Row(T(title, 14, "Ink", true), T(state, 12, "Dim"));
            if (p.Children.Count > 0) p.Children.Add(Divider());
            p.Children.Add(exp);
        }
        Add(Panel(p));
        Add(Disclosure("如何理解账单", Lines(["代理转发、未归属和本机回环分别记录。各栏可能对应同一次传输，不宜相加作为宽带计费量。", "缺失时段不会按零流量计算。"])));
    }
    void Startups()
    {
        Heading("自启动", Program.ObservationOnly ? "查看下次登录时可能启动的应用。" : "核对登录启动项，可在这里恢复之前的更改。", Link("刷新", Draw, "\uE72C"));
        var items = ManualActions.Startups();
        var list = V();
        if (items.Any(s => s.Conflict || s.Reactivated))
            Add(Note("有启动项需要核对", "原先禁用的项目重新出现或内容发生变化。", "\uE7BA", true), 0);
        foreach (var e in items.OrderByDescending(s => s.Conflict || s.Reactivated).ThenByDescending(s => s.Disabled).ThenBy(s => s.Name))
        {
            bool enable = e.Disabled;
            var b = Btn(enable ? "恢复" : "禁用", () =>
            {
                string action = enable ? "恢复自启动" : "禁用自启动";
                if (!Confirm(action, $"确定{(enable ? "恢复" : "禁用")} {e.Name} 的登录启动项？\n\n{e.Command}\n\n只影响下次登录，不结束当前进程。")) return;
                Receipt("@startup", e.Name, action, ManualActions.SetStartup(e, enable));
            });
            b.IsEnabled = !e.Conflict && !Program.ObservationOnly;
            if (Program.ObservationOnly) b.Visibility = Visibility.Collapsed;
            string info = e.Conflict ? "条目已变化，请在系统中核对" : e.Reactivated ? "发现重新启用" : e.Disabled ? "已由余迹禁用" : "已登记";
            var command = V(Gap(T("登录时运行", 12, "Dim"), 6), Gap(new TextBox { Text = e.Command, IsReadOnly = true, TextWrapping = TextWrapping.Wrap }, 7));
            var entry = Disclosure(e.Name, command);
            entry.Header = Row(T(e.Name, 14, "Ink", true), T(info, 12, e.Conflict || e.Reactivated ? "Gold" : "Dim"));
            if (list.Children.Count > 0) list.Children.Add(Divider());
            list.Children.Add(Program.ObservationOnly ? entry : Row(entry, b));
        }
        if (items.Count == 0) list.Children.Add(T("未发现当前用户可管理的登录启动项。", 13, "Dim"));
        Add(Panel(list), 0);
        Add(Disclosure("如何理解自启动", Lines(["仅列当前用户可识别的 Run 登录项。Windows 启动设置、计划任务或应用本身都可能改变实际启动行为。", "已登记只表示存在登录启动项，无法证明应用此刻在运行。"])));
    }
    bool SaveText(Window owner, string filename, string text)
    {
        var dlg = new SaveFileDialog { FileName = filename, Filter = filename.EndsWith(".json") ? "JSON 文件|*.json" : filename.EndsWith(".md") ? "Markdown 文件|*.md" : "文本文件|*.txt", AddExtension = true };
        if (dlg.ShowDialog(owner) != true) return false;
        try { File.WriteAllText(dlg.FileName, text, new UTF8Encoding(false)); return true; } catch (Exception e) { MessageBox.Show(owner, e.Message); return false; }
    }
}
