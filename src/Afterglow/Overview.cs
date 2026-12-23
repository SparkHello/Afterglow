using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Windows.Shapes;
using System.Diagnostics;
using IOPath = System.IO.Path;
namespace Afterglow.Desktop;

internal sealed partial class Shell
{
    readonly Dictionary<string, ImageSource> logos = new(StringComparer.OrdinalIgnoreCase);
    AppSnapshot? Find(string id) => current?.Frame.Apps.FirstOrDefault(a => a.Id == id);
    IReadOnlyList<AppSnapshot> All => current?.Frame.Apps ?? [];
    Notice? Important() => current?.Notices.FirstOrDefault(x => x.Alert && x.At >= DateTime.Now.AddMinutes(-20)
        && !dismissed.Contains((x.At, x.AppId, x.Title)) && !(x.AppId == Engine.Coverage && current.Traffic.Available)
        && !(Find(x.AppId) is { Exited: true } && (x.Title.Contains("上传") || x.Title.Contains("发送")))
        && (!x.Title.EndsWith("持续占用资源") || Find(x.AppId) is { } live && Heavy(live) != null));
    FrameworkElement AppLogo(AppSnapshot? app, string fallback = "\uE71D")
    {
        var path = app?.Processes.FirstOrDefault(x => x.IsPrimary)?.Path ?? app?.Processes.FirstOrDefault()?.Path;
        if (!string.IsNullOrEmpty(path) && path.Length > 3 && path[1] == ':' && File.Exists(path))
        {
            try
            {
                if (!logos.TryGetValue(path, out var image))
                {
                    using var ico = System.Drawing.Icon.ExtractAssociatedIcon(path) ?? throw new IOException();
                    image = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32, 32));
                    image.Freeze(); if (logos.Count > 120) logos.Clear(); logos[path] = image;
                }
                return new Image { Width = 30, Height = 30, Source = image, Stretch = Stretch.Uniform };
            }
            catch { }
        }
        return Panel(Glyph(fallback, "Blue", 16), "Soft", 8, 8, false);
    }
    void Home()
    {
        lastSummary = Summary();
        clock = T(current == null ? "正在采集…" : "更新于 " + current.Time.ToString("HH:mm:ss"), 12, "Dim");
        Heading("后台概览", DateTime.Now.ToString("M 月 d 日   dddd", System.Globalization.CultureInfo.GetCultureInfo("zh-CN")), clock);
        var n = Important(); bool waiting = current == null, outage = issue.Length != 0;
        var areas = V();
        string tone = n != null || outage ? "Gold" : current != null ? "Sea" : "Blue";
        bool online = current?.Traffic.Available == true;
        var label = outage ? "需要检查" : waiting ? "正在检查" : n != null ? "近期提醒  ·  " + n.Name : online ? "正在监测" : "应用监测中";
        string title = outage ? "应用监测中断" : waiting ? "正在识别运行中的应用" : (n != null ? NoticeTitle(n) : online ? "暂无需要处理的异常" : "应用活动暂未发现异常");
        string sub = outage ? issue : waiting ? "正在检查主窗口、关联进程和系统状态。" : n != null ? NextStep(n) : online ? "正在观察关窗后的传输与资源占用。" : Program.Lab ? "正在观察进程和资源占用。可在单应用实测中开启流量核验。" : Program.ObservationOnly ? "已检查后台进程和资源占用。观察版不统计网络流量。" : "当前无法判断后台上传。";
        if (n != null && !outage)
        {
            if (n.AppId == Engine.Unknown || n.AppId == Engine.Relay) sub = "目前无法确认原始发送方。请先核对上传任务与代理状态。";
            else if (n.Title.Contains("上传") || n.Title.Contains("发送")) sub = "可能占用上行带宽。如果是你安排的备份，可以忽略本次提醒。";
        }
        var desc = T(sub, 13, "Dim"); desc.LineHeight = 22; desc.MaxHeight = 68; desc.TextTrimming = TextTrimming.CharacterEllipsis;
        areas.Children.Add(T(label, 13, tone, true)); areas.Children.Add(Gap(T(title, 22, "Ink", true), 8)); areas.Children.Add(Gap(desc, 7));
        if (!waiting)
        {
            if (n != null && !outage) areas.Children.Add(Gap(Choices(Btn("查看详情", () => ShowNotice(n), "Blue"), Btn("本次静默", () => { dismissed.Add((n.At, n.AppId, n.Title)); Draw(); Tip("已收起本次提醒，后续独立事件仍会提示。"); })), 18));
            else areas.Children.Add(Gap(Choices(Btn("查看应用", () => Go(1), "Blue"), Program.Lab ? Btn(studies.Current?.Active == true ? "返回实测" : "单应用实测", () => Go(6)) : Btn("监测范围", () => Go(5))), 18));
        }
        var emblem = new Grid { Width = 104, Height = 104, Margin = new(12) };
        foreach (int size in new[] { 102, 80, 60 }) emblem.Children.Add(new Ellipse { Fill = C(tone), Width = size, Height = size, Opacity = size == 60 ? .12 : .065 });
        var mark = Glyph(waiting ? "\uE895" : n != null || outage ? "\uE7BA" : "\uE73E", tone, 30);
        mark.HorizontalAlignment = HorizontalAlignment.Center; emblem.Children.Add(mark);
        var surface = Panel(Row(areas, emblem), "Paper", 24, 18);
        surface.Background = new LinearGradientBrush(((SolidColorBrush)C("Paper")).Color, ((SolidColorBrush)C(tone == "Gold" ? "Sand" : tone == "Sea" ? "Mint" : "Tint")).Color, 12);
        Add(surface, 0);
        if (current == null) return;
        if ((!online || current.Traffic.Incomplete) && (!Program.ObservationOnly || online))
        {
            var msg = online ? "部分流量记录不完整" : current.Traffic.Status;
            var ctl = Btn("", () => Go(5), "Soft"); ctl.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            ctl.Content = Row(T(msg, 13, "Dim"), T("查看原因  ›", 13, "Blue"), Glyph("\uE946", "Dim")); Add(ctl, 10);
        }
        if (online && current.Current.Any(x => x.Key is Engine.Unknown or Engine.Relay && (x.Value.Sent > 0 || x.Value.Received > 0)))
            Add(Panel(T("有部分流量无法确认原始应用，已在账单中单列。", 13, "Dim"), "Soft", 12), 8);
        ActiveLeases();
        Section("最近动态", Link("全部历史  ›", () => AllHistory()));
        var entries = current.Notices.Where(x => x != n && (x.AppId != Engine.Coverage || x.Alert && !online)).Take(5).ToList();
        if (entries.Count > 0) Add(NoticeList(entries), 6);
        else
        {
            var panel = V();
            foreach (var a in Sorted().Where(a => a.WasVisible || a.Id == "app.heybox.accelerator" || a.Id == "app.clash.verge").Take(4)) panel.Children.Add(AppLine(a));
            if (panel.Children.Count == 0) panel.Children.Add(T("已开始观察。应用关闭或重新启动时，记录会出现在这里。", 13, "Dim"));
            Add(Panel(panel, "Paper", 9), 6);
        }
        Add(Link("系统与网络明细", () => { showSystem = true; Go(5); }, "\uE774"), 14);
    }
    Expander Disclosure(string header, UIElement inner)
    {
        return new Expander { Header = T(header, 13, "Ink", true), Content = inner, Foreground = C("Ink"), HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new(1, 9, 1, 1) };
    }
    StackPanel Lines(IEnumerable<string> lines)
    {
        var p = V(); foreach (string s in lines) p.Children.Add(Gap(T(s, 13, "Dim"), 8));
        if (p.Children.Count == 0) p.Children.Add(Gap(T("暂无可确认的记录。", 13, "Dim"), 8));
        return p;
    }
    static string NoticeTitle(Notice n)
    {
        string text = n.Title.StartsWith(n.Name + " ", StringComparison.OrdinalIgnoreCase) ? n.Title[(n.Name.Length + 1)..] : n.Title;
        return text switch { "持续占用资源" => "后台资源持续偏高", "在后台反复启动" => "反复自行启动", _ => text };
    }
    static string NextStep(Notice n)
    {
        if (n.AppId == Engine.Coverage) return "监测范围发生变化，请检查流量服务。";
        if (n.AppId is Engine.Relay or Engine.Unknown) return "尚未确认发送方，先核对代理与传输任务。";
        if (n.Title.Contains("启动项")) return "核对这项登录启动设置是否符合预期。";
        if (n.Title.Contains("启动")) return "请核对更新程序或计划任务。";
        if (n.Title.Contains("上传") || n.Title.Contains("发送")) return "先核对云同步、下载或备份任务。";
        if (n.Title.Contains("占用")) return "先检查更新或计算任务是否还在进行。";
        return "先查看当时的记录，再决定是否需要处理。";
    }
    Border NoticeList(IEnumerable<Notice> notes, bool inspect = false)
    {
        var p = V();
        foreach (var n in notes)
        {
            var label = T(NoticeTitle(n), 14, "Ink", true);
            var meta = T(n.Name, 12, n.Alert ? "Gold" : "Dim");
            var tail = H();
            if (n.Alert) tail.Children.Add(Pill("提醒", "Gold", "Sand"));
            tail.Children.Add(Gap(T(Stamp(n.At), 12, "Dim"), 0, 10));
            tail.Children.Add(Gap(Glyph("\uE76C", "Dim", 11), 0, 12));
            var icon = AppLogo(Find(n.AppId), n.Alert ? "\uE7BA" : "\uE823");
            p.Children.Add(OpenRow(Row(V(label, Gap(meta, 3)), tail, icon), () => { if (inspect) InspectEvent(n); else ShowNotice(n); }));
        }
        if (p.Children.Count == 0) p.Children.Add(Gap(T("还没有符合条件的记录。", 13, "Dim"), 10, 8));
        return Panel(p, "Paper", 8);
    }
    public void ShowNotice(Notice n)
    {
        if (n.AppId == "@startup") { Go(3); return; }
        if (n.AppId == Engine.Coverage) { Go(5); return; }
        if (Find(n.AppId) != null) { OpenApp(n.AppId); return; }
        InspectEvent(n);
    }
    IEnumerable<AppSnapshot> Sorted() => All.OrderByDescending(a => Heavy(a) != null)
        .ThenByDescending(a => !a.HasWindow && !a.Exited && a.WasVisible)
        .ThenByDescending(a => a.Id == "app.heybox.accelerator").ThenByDescending(a => a.HasWindow)
        .ThenByDescending(a => a.WasVisible).ThenBy(a => a.Exited).ThenBy(a => a.Name);
    Button AppLine(AppSnapshot a)
    {
        string? heavy = Heavy(a);
        string note = a.Exited ? Resident(a) is { } part ? part + "仍在运行" : "未见关联进程" :
            heavy != null ? heavy + " 持续偏高" : a.Trace.CpuSeconds >= 0 ? "CPU " + CpuText(a) :
            a.MainEnded ? "主程序已退出，仍有相关进程" : a.HasWindow ? "窗口可见" : a.WasVisible ? "关窗后仍在运行" : "未见主窗口";
        var tag = heavy != null ? Pill("建议核查", "Gold", "Sand") :
            a.Exited ? Pill(a.SeenRunning ? "已退出" : "未运行", "Dim", "Soft") : a.HasWindow ? Pill("使用中", "Dim", "Soft") : Pill("后台");
        var t = T(a.Name, 14, "Ink", true); t.TextTrimming = TextTrimming.CharacterEllipsis; t.TextWrapping = TextWrapping.NoWrap;
        t.ToolTip = a.Name;
        return OpenRow(Row(V(t, Gap(T(note, 12, heavy == null ? "Dim" : "Gold"), 4)), H(tag, Gap(Glyph("\uE76C", "Dim", 12), 0, 12)), AppLogo(a)), () => OpenApp(a.Id));
    }
    void Apps()
    {
        Heading("应用活动", "优先显示持续高占用和关窗后仍在运行的应用。", Link("刷新", Draw, "\uE72C"));
        var search = new TextBox { Text = appFilter, ToolTip = "按应用名或进程名搜索", MinWidth = 95 };
        var placeholder = T("搜索应用或进程", 13, "Dim"); placeholder.IsHitTestVisible = false; placeholder.Margin = new(12, 0, 0, 0);
        var filters = Choices();
        var list = V();
        int count = 0;
        void Render()
        {
            list.Children.Clear(); placeholder.Visibility = appFilter.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var matches = Sorted().Where(a => a.Name.Contains(appFilter, StringComparison.OrdinalIgnoreCase) || a.Processes.Any(p => p.Name.Contains(appFilter, StringComparison.OrdinalIgnoreCase)));
            if (savedFilter == "后台") matches = matches.Where(x => !x.HasWindow && !x.Exited);
            if (savedFilter == "关窗后") matches = matches.Where(x => x.WasVisible && !x.HasWindow && !x.Exited);
            if (savedFilter == "已退出") matches = matches.Where(x => x.Exited);
            count = 0;
            foreach (var a in matches) { list.Children.Add(AppLine(a)); count++; }
            if (count == 0) list.Children.Add(Gap(T("没有找到符合条件的应用。", 13, "Dim"), 10, 8));
        }
        search.TextChanged += (_, _) => { appFilter = search.Text; Render(); };
        foreach (var name in new[] { "全部", "后台", "关窗后", "已退出" }) filters.Children.Add(Gap(Btn(name, () => { savedFilter = name; Draw(); }, (savedFilter == name || savedFilter == "" && name == "全部") ? "Tint" : "Clear", "Blue"), 0, 4));
        var box = new Grid(); box.Children.Add(search); box.Children.Add(placeholder);
        Add(box, 0); Add(filters, 10); Add(Panel(list, "Paper", 8), 4); Render();
        focusSearch = search;
    }
    TextBox? focusSearch;
    void OpenApp(string id) { detail = id; Draw(); scroll.ScrollToTop(); }
    void ShowApp(string id)
    {
        var a = Find(id);
        clock = T(current == null ? "" : "更新于 " + Stamp(current.Time), 12, "Dim");
        Add(Row(Link("返回" + names[page], () => Go(page), "\uE72B"), clock), 0);
        if (a == null)
        {
            Add(Note("已不在当前观察列表中", "可以在历史记录中回看之前发生的变化。"));
            Add(NoticeList(db.History(id, 12), true)); return;
        }
        var title = T("", 22, "Ink", true);
        var subtitle = T("", 13, "Dim");
        var flag = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Right };
        var head = V(Row(T(a.Name, 16, "Ink", true), flag, AppLogo(a)), Gap(title, 16), Gap(subtitle, 6));
        var facts = V();
        var activity = new CpuChart(this) { Height = 78 };
        var state = T("", 13, "Blue", true);
        var graph = Panel(V(Row(T("CPU 活动 · 近 2 分钟", 13, "Ink", true), state), Gap(activity, 5),
            Gap(Row(T("2 分钟前", 11, "Dim"), T("现在", 11, "Dim")), 3)), "Soft", 13, 10, false);
        var values = V();
        var raw = new Border();
        int tab = 0;
        var data = Link("技术明细", () => { }, "\uE9D5");
        var help = Link("如何理解这些结果", () => { }, "\uE897");
        data.Click += (_, _) => Toggle(1); help.Click += (_, _) => Toggle(2);
        var footer = V(Row(data, help), raw);
        void Toggle(int choice)
        {
            tab = tab == choice ? 0 : choice;
            data.Background = C(tab == 1 ? "Tint" : "Clear");
            help.Background = C(tab == 2 ? "Tint" : "Clear");
            if (Find(id) is { } app) Extras(app);
        }
        void Extras(AppSnapshot app)
        {
            raw.Child = tab switch { 1 => Technical(app), 2 => Explain(app), _ => null };
        }
        values.Children.Add(head);
        values.Children.Add(Gap(graph, 18));
        values.Children.Add(Gap(facts, 10));
        var foot = Inset(footer, 16, 7); foot.Background = C("Soft"); foot.CornerRadius = new(0, 0, 14, 14);
        Add(Panel(V(Inset(values, 22, 18), Divider(), foot), "Paper", 0, 14), 8);
        var tools = Choices(Btn("查看历史", () => ViewHistory(a)), Btn("分析与专属规则", () => RuleEditor(Find(id) ?? a), "Clear", "Blue"));
        if (Program.Lab)
        {
            var studyButton = Btn(studies.Current?.Active == true ? "返回实测" : "开始实测", () => BeginStudy(a), "Blue");
            studyButton.Margin = new(0, 0, 8, 6); tools.Children.Insert(0, studyButton);
        }
        Add(tools, 12);
        ActiveLeases();
        var processBox = V();
        Add(processBox, 0);
        var recent = new Border();
        Add(recent, 0);
        var lastProcesses = "";
        Notice? lastEntry = null;
        bool first = true;
        refreshDetail = () =>
        {
            if (Find(id) is not { } app || current == null) { Draw(); return; }
            var latest = current.Notices.FirstOrDefault(n => n.AppId == id);
            if (first || latest != lastEntry)
            {
                lastEntry = latest; first = false;
                var notes = db.History(id, 5);
                recent.Child = notes.Count == 0 ? null : V(Gap(T("近期记录", 16, "Ink", true), 18), Gap(NoticeList(notes, true), 10));
            }
            var trace = app.Trace;
            var cpu = CpuText(app);
            string? cause = Heavy(app);
            var advisory = current.Notices.FirstOrDefault(n => n.AppId == id && n.Alert &&
                n.At >= DateTime.Now.AddMinutes(-20) && !dismissed.Contains((n.At, n.AppId, n.Title)) &&
                !n.Title.EndsWith("持续占用资源") && !app.Exited);
            bool gap = issue != "";
            bool attention = cause != null || advisory != null || gap;
            bool watch = !app.Exited && !app.HasWindow && (trace.CpuSeconds >= 0 || trace.GpuSeconds >= 0 || trace.IoSeconds >= 0);
            flag.Content = attention ? Pill(gap ? "监测中断" : "建议核查", "Gold", "Sand") : watch ? Pill("继续观察") :
                app.Exited && Resident(app) == null ? Pill("未见运行进程", "Sea", "Mint") : Pill(app.HasWindow ? "使用中" : "暂不处理");
            string statement = SummaryText(app);
            string advice = app.Exited ? Resident(app) != null ? "组件仍在运行，无法据此判断是否仍在传输数据。" : "当前没有看到关联进程。" :
                app.MainEnded ? "请检查下方仍在运行的组件。" : app.HasWindow ? "收起窗口后，可对比前后的资源变化。" :
                watch ? "先观察一会儿，短时升高可能是任务收尾。" : "暂未发现持续高占用。";
            if (app.Exited && Resident(app) == "过滤驱动") advice = "目前无法确认驱动是否仍在转发数据。";
            if (!app.Exited && !app.HasWindow && trace.CpuSeconds >= 0)
                statement = (app.WasVisible ? "关窗后，" : "后台 ") + "CPU 占用" + (trace.CpuSeconds < 12 ? "刚刚升高" : "偏高");
            if (cause != null)
            {
                statement = (app.WasVisible ? "关窗后，" : "后台 ") + cause + " 占用持续偏高";
                advice = "先检查更新、同步或计算任务是否还在进行。";
            }
            else if (advisory != null)
            {
                advice = "近期提醒 · " + NoticeTitle(advisory);
            }
            title.Text = gap ? "暂时无法更新应用状态" : statement;
            subtitle.Text = gap ? "以下为上次成功采样的结果。" : advice;
            state.Text = cpu;
            state.Foreground = C(trace.CpuSeconds >= ActivityTrace.Sustained && !app.HasWindow ? "Gold" : "Blue");
            graph.Visibility = app.Exited ? Visibility.Collapsed : Visibility.Visible;
            if (!app.Exited) activity.Set(trace, "近两分钟 CPU 活动，" + cpu, app.HasWindow);
            FillFacts(facts, app);
            if (tab != 0) Extras(app);
            var key = string.Join("|", app.Processes.Select(p => $"{p.Pid}.{p.StartUtcTicks}.{p.HasWindow}.{p.IsPrimary}"));
            if (key != lastProcesses)
            {
                lastProcesses = key; processBox.Children.Clear();
                if (!app.Exited)
                {
                    var list = V();
                    foreach (var proc in app.Processes.OrderByDescending(p => p.HasWindow).ThenByDescending(p => p.IsPrimary))
                    {
                        var item = Row(V(T(proc.Name, 14, "Ink", true), Gap(T(proc.HasWindow ? "窗口可见" : proc.IsPrimary ? "主程序" : "后台组件", 12, "Dim"), 3)),
                            T(Program.ObservationOnly ? "查看  ›" : "查看与处理  ›", 13, "Blue"));
                        list.Children.Add(OpenRow(item, () => ProcessDialog(app, proc)));
                    }
                    var linked = Disclosure("关联进程 · " + app.Processes.Count, list);
                    linked.IsExpanded = app.MainEnded || cause != null && app.Processes.Count <= 3;
                    processBox.Children.Add(Gap(Panel(linked, "Paper", 11), 5));
                }
            }
        };
        refreshDetail();
    }
    void ViewHistory(AppSnapshot a) { historyId = a.Id; historyName = a.Name; timeline = true; alertsOnly = false; Go(2); }
}
