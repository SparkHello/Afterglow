using Marker = Afterglow.Rules.Label;
using Report = Afterglow.Rules.StudyReport;

namespace Afterglow.Desktop;

internal sealed partial class Shell
{
    void BeginStudy(AppSnapshot target)
    {
        if (studies.Current?.Active != true)
        {
            if (!studies.Start(target.Id, target.Name)) { Tip("暂时无法识别这款应用"); return; }
        }
        Go(6);
    }
    void StopStudy()
    {
        studies.End();
        if (trial != null) _ = trial.StopAsync();
        Draw();
    }
    void StudyPage()
    {
        var record = studies.Current;
        var active = record?.Active == true;
        Heading("单应用实测", active ? "" : "观察关窗、退出和后台重启，结果只保存在本机。",
            active ? Btn("结束实测", StopStudy) : Btn("选择应用", () => Go(1), "Blue"));
        if (record == null)
        {
            Add(Panel(V(T("关掉窗口之后，它还在做什么？", 21, "Ink", true),
                Gap(T("选一款应用开始记录，照常使用、关窗，再从托盘退出。", 14, "Dim"), 10),
                Gap(T("余迹会把每次变化整理成时间线。需要核实收发量时，可单独开启临时助手。", 13, "Dim"), 7)), "Tint", 23, 15, false), 0);
            var choices = Sorted().Where(x => x.HasWindow || x.WasVisible).Take(5).ToArray();
            if (choices.Length > 0)
            {
                Section("最近使用", Link("全部应用  ›", () => Go(1)));
                var panel = V();
                foreach (var a in choices)
                {
                    if (panel.Children.Count > 0) panel.Children.Add(Divider());
                    panel.Children.Add(OpenRow(Row(V(T(a.Name, 14, "Ink", true), Gap(T(a.State, 12, "Dim"), 4)),
                        T("开始实测  ›", 13, "Blue"), AppLogo(a)), () => BeginStudy(a)));
                }
                Add(Panel(panel, "Paper", 8));
            }
            else Add(Note("还没有可选的窗口", "先打开要观察的应用，或从「应用活动」选择后台程序。"));
            refreshOptions = () => { if (choices.Length == 0 && All.Any(a => a.HasWindow)) Draw(); };
            return;
        }
        var headline = new Border();
        var network = new Border();
        var timelineRows = new Border();
        var technical = new Border();
        var folded = Disclosure("采样明细", technical);
        Add(headline, 0);
        if (trial != null && !active) Add(network, 0);
        if (active)
        {
            Add(network);
            var marks = Choices();
            foreach (var m in new[] { Marker.Idle, Marker.Transfer, Marker.Close, Marker.Exit, Marker.Automatic })
            {
                var chosen = studies.Marker == m;
                var b = Btn(Report.Mark(m), () => { studies.Mark(m); Draw(); Tip("已标记，将在下一轮采样生效"); },
                    chosen ? "Tint" : "Paper", chosen ? "Blue" : "Ink");
                b.Margin = new(0, 0, 7, 5);
                marks.Children.Add(b);
            }
            Section("手动标记", T("可选，只用于对照", 12, "Dim"));
            Add(marks, 10);
        }
        Section("状态时间线", T("最近在上", 12, "Dim"));
        Add(timelineRows, 9);
        Add(Panel(V(folded, Divider(), Disclosure("如何理解这些结果", Lines([
            "关窗和退出按实际观测区分。最小化到托盘也会让窗口消失。手动标记只说明你做了什么。",
            "切换时的首轮收发单列。无进程、未授权或自检失败时无法核实应用上传。",
            "少量收发指本段非回环收发总计不足 256 KiB。收发相差至少四倍时标明主要方向，仅作摘要。",
            "非回环包括局域网。代理、其他来源和整机网卡仅作对照，不能相加或据此推断 P2P。",
            "本机监听表示程序正在等待本机连接。监听和已建立的连接分别统计，均无法说明传输了多少数据。",
            "每轮间隔约 3 秒。短命进程和受保护组件可能无法识别。实测最长两小时，最多 512 段。"
        ]))), "Paper", 13));
        if (!active)
        {
            Section("提醒体验", T("仅本机保存", 12, "Dim"));
            Add(Choices(new[] { Review.Useful, Review.FalseAlarm, Review.Missed, Review.Unsure }.Select(value =>
                Btn(Report.Rating(value), () => { studies.Rate(value); Draw(); }, value == record.Review ? "Tint" : "Paper",
                    value == record.Review ? "Blue" : "Ink")).ToArray()));
        }
        Add(Exports(() => studies.Current ?? record));
        Add(T("导出内容已去除应用名、进程编号、路径和地址。", 12, "Dim"), 2);
        var history = db.Studies(9).Where(x => x.Key != record.Key).ToArray();
        if (history.Length > 0)
        {
            var list = V();
            foreach (var previous in history)
                list.Children.Add(OpenRow(Row(V(T(previous.Name, 14, "Ink", true), Gap(T($"{previous.Started:MM-dd HH:mm}   ·   {Report.Summary(previous)}", 12, "Dim"), 4)),
                    T("查看  ›", 13, "Blue")), () =>
                {
                    var dlg = Popup("实测记录", 730, 620);
                    DialogContent(dlg, V(T(previous.Name, 19, "Ink", true), Gap(T(Report.Summary(previous), 15), 10),
                        Gap(StudyRows(previous), 14), Gap(Disclosure("采样明细", StudyEvidence(previous)), 12), Gap(Exports(() => previous), 20)));
                }));
            Add(Panel(Disclosure("往期实测", list), "Paper", 13));
        }
        refreshOptions = () =>
        {
            if (IsMouseCaptureWithin) return;
            if (studies.Current is not { } r || r.Key != record.Key || r.Active != active) { Draw(); return; }
            var p = r.Periods.LastOrDefault();
            string caption = issue != "" && active ? "采样暂停，上次状态仅供参考" :
                p == null ? "正在观察进程与窗口" : p.Running ? $"{Report.Activity(p)}   ·   {Report.TrafficDescription(p)}" :
                p.Phase == Phase.Absent ? p.LoginEntries > 0 ? "有登录启动项，下次登录时可能再次启动" :
                p.RegisteredServices > 0 ? "仍有服务登记，当前未见运行" : "仅限可识别的关联进程" : Report.Activity(p);
            var tone = p is { Alerts: > 0 } or { Sustained:true } || issue != "" && active ? "Gold" : active ? "Blue" : "Sea";
            var line = Row(T(r.Name, 15, "Ink", true), Pill($"{Report.Status(r.Finish)}  ·  {Report.Clock(r.Elapsed)}", tone,
                tone == "Gold" ? "Sand" : active ? "Tint" : "Mint"), AppLogo(Find(r.AppId)));
            var result = V(line, Gap(T(Report.Summary(r), 21, "Ink", true), 14));
            if (p?.SoleHelper is { Length: > 0 })
            {
                var helper = Find(r.AppId);
                var title = T(p.SoleHelper, 14, "Ink", true);
                result.Children.Add(Gap(Row(title, helper != null && !helper.Exited && active ?
                    Link("进程详情  ›", () => OpenApp(r.AppId)) : null), 7));
            }
            if (p?.Phase == Phase.Absent && Report.AfterClose(r) is { } lastClose)
                result.Children.Add(Gap(T(lastClose, 14, "Ink"), 8));
            result.Children.Add(Gap(T(caption, 13, "Dim"), 7));
            if (p is { Running:true, Label:Marker.Exit, Duration:>= 30 } && p.Phase != Phase.Visible)
                result.Children.Add(Gap(T($"已观察 {Report.Duration(p.Duration)}" + (p.LoginEntries > 0 ? "   ·   仍有登录启动项" : ""), 12, "Dim"), 7));
            headline.Child = Panel(result, "Paper", 20);
            if (!active && trial != null)
            {
                var last = trial.Health;
                var warning = last.ExitCode == 22 || last.Message.Contains("待核实");
                string? note = warning ? "临时助手停止状态待核实，请查看任务管理器。" :
                    last.Busy ? "正在结束临时助手…" : last.ExitCode == 0 ? "临时助手已停止" : null;
                network.Child = note == null ? null : Gap(T(note, 12, warning ? "Gold" : "Dim"), 8);
            }
            if (active)
            {
                var health = trial?.Health;
                var on = health?.Busy == true;
                var action = Btn(on ? "停止助手" : "核验流量", () =>
                {
                    if (trial == null) return;
                    if (trial.Health.Busy) { _ = trial.StopAsync(); return; }
                    if (Confirm("临时核验流量", "将请求一次管理员授权，按进程统计全机收发量，在本机进行回环自检。不会保存通信内容或安装服务。结束实测或完全退出余迹时停止。"))
                    {
                        if (studies.Current?.Active == true) trial.Start();
                    }
                    Draw();
                });
                action.IsEnabled = trial != null && !(trial.StopRequested && on);
                var description = health?.Verified == true && current?.Traffic.Incomplete == true ? "部分样本缺失" :
                    health?.Verified == true ? "正在核验应用流量" : health?.Message ?? "未开启应用流量";
                network.Child = Panel(Row(V(T(description, 14, "Ink", true), Gap(T(on ? "随本轮实测结束，代理转发单列" : "可选，需要一次系统授权", 12, "Dim"), 5)), action), "Soft", 14, 12, false);
            }
            timelineRows.Child = StudyRows(r);
            if (folded.IsExpanded) technical.Child = StudyEvidence(r);
        };
        folded.Expanded += (_, _) => technical.Child = StudyEvidence(studies.Current ?? record);
        refreshOptions();
    }

    WrapPanel Exports(Func<StudyRecord> record) => Choices(
        Btn("导出实测报告", () => SaveText(this, "余迹实测.md", Report.Markdown(record())), "Blue"),
        Btn("导出脱敏数据", () => SaveText(this, "余迹实测.json", Report.Json(record()))));

    FrameworkElement StudyRows(StudyRecord r)
    {
        if (r.Periods.Length == 0) return Note("等待首轮采样", "记录会自动更新。");
        var rows = V();
        foreach (var p in r.Periods.Reverse().Take(20))
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider());
            var tone = p.Alerts > 0 || p.Phase is Phase.Break or Phase.Limited ? "Gold" : p.Phase == Phase.Absent ? "Sea" : "Blue";
            var time = V(T(Report.Clock(p.From), 13, "Ink", true), Gap(T(Report.Clock(p.To), 12, "Dim"), 3)); time.MinWidth = 58;
            var top = V(T(Report.Title(p.Phase), 14, "Ink", true));
            if (p.Running) top.Children.Add(Gap(T($"{Report.Activity(p)}  ·  {Report.TrafficDescription(p)}", 12, "Dim"), 5));
            if (p.Alerts > 0) top.Children.Add(Gap(T($"触发 {p.Alerts} 次提醒", 12, "Gold"), 4));
            var row = Row(top, p.Label == Marker.Automatic ? null : Pill(Report.Mark(p.Label), "Dim", "Soft"),
                H(time, Glyph("\uE91F", tone, 12)));
            row.Margin = new(0, 9, 0, 9); rows.Children.Add(row);
        }
        if (r.Periods.Length > 20) rows.Children.Add(T("显示最近 20 段。完整记录可导出。", 12, "Dim"));
        return Panel(rows, "Paper", 14);
    }
    StackPanel StudyEvidence(StudyRecord record)
    {
        var rows = V();
        foreach (var p in record.Periods.Reverse().Take(20))
        {
            rows.Children.Add(Gap(T($"{Report.Clock(p.From)}–{Report.Clock(p.To)}    {Report.Title(p.Phase)}", 13, "Ink", true), 12));
            if (p.Phase == Phase.Break) continue;
            if (p.LoginEntries > 0) FactTo(rows, "登录启动项", "已登记", "下次登录可能启动");
            if (p.RegisteredServices > 0 || p.RegisteredTasks > 0) FactTo(rows, "关联登记", $"服务 {p.RegisteredServices} 项   ·   计划任务 {p.RegisteredTasks} 项");
            if (p.ActiveComponents > 0) FactTo(rows, "正在运行的服务或驱动", $"{p.ActiveComponents} 项");
            if (p.ProcessPeak > 0) FactTo(rows, "进程与工作集峰值", $"{p.ProcessPeak} 个   ·   {Bytes(p.PeakMemory)}");
            if (p.LastMemory > 0) FactTo(rows, "末次进程工作集合计", Bytes(p.LastMemory), "共享页可能重复计入");
            if (p.CpuSamples > 0) FactTo(rows, "平均 / 峰值 CPU", $"{Report.CpuText(p.CpuSum / p.CpuSamples)}   /   {Report.CpuText(p.PeakCpu)}");
            if (p.SocketSamples > 0) FactTo(rows, "连接峰值", $"非回环 TCP {p.PeakRemoteTcp}   ·   回环 {p.PeakLocalTcp}   ·   UDP 端口 {p.PeakUdp}");
            if (p.ListenerSamples > 0) FactTo(rows, "TCP 监听峰值", $"本机回环 {p.PeakLocalListeners}   ·   其他绑定 {p.PeakOtherListeners}");
            if (p.SoleHelper is { Length: >0 }) FactTo(rows, "末次关联进程", p.SoleHelper);
            FactTo(rows, "流量完整样本", $"{p.FlowSamples - p.PartialSamples} / {p.Samples}");
            if (p.AppSamples > 0) FactTo(rows, "应用非回环", $"↑ {Bytes(p.Up)}    ↓ {Bytes(p.Down)}");
            if (p.FlowSamples > 0 && p.Running)
            {
                FactTo(rows, "切换时收发", $"↑ {Bytes(p.BoundaryUp)}    ↓ {Bytes(p.BoundaryDown)}");
                FactTo(rows, "本机回环发送", Bytes(p.Loop));
            }
            if (p.FlowSamples > 0) FactTo(rows, "其他来源发送", $"代理 {Bytes(p.RelayUp)}   ·   未归属 {Bytes(p.UnknownUp)}");
            if (p.PhysicalSamples > 0) FactTo(rows, "整机物理网卡", $"↑ {Bytes(p.PhysicalUp)}    ↓ {Bytes(p.PhysicalDown)}");
        }
        return rows;
    }
}
