using Microsoft.Win32;
using System.Diagnostics;
namespace Afterglow.Desktop;

internal sealed partial class Shell
{
    bool showSystem;
    void Options()
    {
        Heading("设置", "监测和记录保存在本机。");
        var flow = V();
        var enable = showSystem; showSystem = false;
        var inventory = V();
        var technical = Disclosure("系统网络与检查范围", inventory);
        technical.IsExpanded = enable;
        IReadOnlyList<string>? last = null;
        var flowSummary = new Border();
        refreshOptions = () =>
        {
            var available = current?.Traffic.Available == true;
            var label = available ? (current!.Traffic.Incomplete ? "部分缺失" : "已连接") : Program.Preview ? "未监测" : "未连接";
            flowSummary.Child = Row(T("监测范围", 15, "Ink", true), Pill(Program.Lab ? "免安装实测版" : Program.Preview ? "免安装观察版" : available ? "服务已连接" : "仅本机监测"));
            flow.Children.Clear();
            FactTo(flow, "应用与资源", issue != "" ? "采集中断" : current == null ? "正在检查" : "正在监测");
            FactTo(flow, "网络流量", label, available ? "" : Program.Preview ? "观察版不启动流量服务" : current?.Traffic.Status ?? "等待服务状态");
            var info = current?.Frame.SystemEvidence ?? [];
            if (last != null && last.SequenceEqual(info)) return;
            last = info; inventory.Children.Clear();
            var network = info.Where(s => new[] { "代理", "网卡", "路由", "TAP", "DNS" }.Any(s.Contains)).Distinct().ToList();
            inventory.Children.Add(T("系统网络", 13, "Ink", true));
            inventory.Children.Add(Lines(network));
            inventory.Children.Add(Gap(T("检查范围", 13, "Ink", true), 14));
            inventory.Children.Add(Lines(info.Except(network)));
        };
        refreshOptions();
        Add(Panel(V(flowSummary, Gap(flow, 8), Divider(), Gap(technical, 5),
            Disclosure("关窗与完全退出", Lines([Program.ObservationOnly ? "关掉窗口后仍在托盘观察。选择「完全退出」才会停止监测。" : "关闭窗口后转入托盘。完全退出将停止监测并解除临时联网限制。"])))), 0);
        var notify = new CheckBox { Content = "在托盘提醒有实际影响的异常", IsChecked = settings.Notify, Foreground = C("Ink"), VerticalContentAlignment = VerticalAlignment.Center };
        var daysBox = new TextBox { Text = settings.Retention.ToString(), Width = 84, MaxLength = 3 };
        var mbBox = new TextBox { Text = settings.AlertMiB.ToString(), Width = 84, MaxLength = 4 };
        var general = V(T("提醒与历史", 15, "Ink", true), Gap(notify, 15));
        if (!Program.Preview) general.Children.Add(Gap(Row(T("后台发送提醒阈值（MiB）"), mbBox), 14));
        general.Children.Add(Gap(Row(T("历史保留天数（1–365）"), daysBox), 14));
        Add(Panel(general));

        var url = new TextBox { Text = settings.Endpoint, MaxLength = 1500 };
        var model = new TextBox { Text = settings.Model, MaxLength = 128 };
        var pwd = new PasswordBox { MaxLength = 2048, Padding = new(9), Background = C("Paper"), Foreground = C("Ink"), BorderBrush = C("Line"), CaretBrush = C("Ink") };
        var forget = new CheckBox { Content = "移除已保存的密钥", Foreground = C("Dim"), VerticalContentAlignment = VerticalAlignment.Center };
        var ai = V(T("完整对话地址（兼容 Chat Completions）", 13, "Ink", true), Gap(url, 6), Gap(T("填入以 /chat/completions 结尾的 HTTPS 地址。本机模型可用 http://127.0.0.1。", 12, "Dim"), 5),
            Gap(T("模型名称", 13, "Ink", true), 14), Gap(model, 6), Gap(T("接口密钥" + (settings.EncryptedToken.Length > 0 ? " · 已保存，留空保持原值" : " · 可选"), 13, "Ink", true), 14),
            Gap(pwd, 6), Gap(forget, 10), Gap(T("密钥用当前 Windows 用户的凭据保护。发送前可检查脱敏报告和目标地址。", 12, "Dim"), 8));
        var aiHeader = settings.Endpoint.Length == 0 ? "AI 模型接口 · 未配置" : "AI 模型接口 · 已配置";
        Add(Panel(Disclosure(aiHeader, V(Gap(T("每次发送前均需确认。日常监测无需模型。", 13, "Dim"), 4), Gap(ai, 14))), "Paper", 14));
        Add(Choices(Btn("保存设置", () =>
        {
            if (!int.TryParse(daysBox.Text, out int days) || days < 1 || days > 365 || !int.TryParse(mbBox.Text, out int mb) || mb < 1 || mb > 4096) { Tip("保留期为 1–365 天，上传阈值为 1–4096 MiB。"); return; }
            try
            {
                string endpoint = url.Text.Trim();
                if (endpoint != "") Advisor.CheckEndpoint(endpoint);
                var next = settings with { Endpoint = endpoint, Model = model.Text.Trim(), Retention = days, AlertMiB = mb, Notify = notify.IsChecked == true };
                if (forget.IsChecked == true || endpoint != settings.Endpoint) next.SetKey("");
                if (pwd.Password != "" && forget.IsChecked != true) next.SetKey(pwd.Password.Trim());
                if (days < settings.Retention && !Confirm("缩短保留时间", "将清除超过 " + days + " 天的历史，无法恢复。继续吗？")) return;
                next.Write(dir);
                settings.Endpoint = next.Endpoint; settings.Model = next.Model; settings.EncryptedToken = next.EncryptedToken;
                settings.AlertMiB = mb; settings.Notify = next.Notify; settings.Retention = days; db.Purge(days);
                Draw(); Tip("设置已保存");
            }
            catch (Exception ex) { Tip(ex.Message); }
        }, "Blue"), Btn("本地数据目录", () => Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })),
          Btn("清空历史", () =>
          {
              if (!Confirm("清空历史", "永久清空事件记录、实测报告、统计账单和回放样本？保存的规则不受影响。")) return;
              studies.Reset(); if (trial != null) _ = trial.StopAsync();
              engine.Clear(); current = null; dismissed.Clear(); Tip("历史已清空");
          }, "Paper", "Red")));
        Add(T(Program.Lab ? "余迹  0.3.0     ·     Windows x64" : "余迹  0.2.0     ·     Windows x64", 12, "Dim"), 12);
    }
    void RulesPage()
    {
        Heading("规则库", "规则只给出建议，每次处理都需要你确认。", Btn("选择应用", () => Go(1), "Blue"));
        var summary = V(Row(T("通用监测", 16, "Ink", true), Pill("已启用", "Sea", "Mint")));
        var coverage = V();
        FactTo(coverage, "关窗与退出", "记录变化", "普通收尾不通知");
        FactTo(coverage, "资源占用", "持续偏高时提醒");
        FactTo(coverage, "反复启动", "短期内多次启动时提醒");
        FactTo(coverage, "后台上传", Program.Lab ? "实测时可开启" : Program.Preview ? "未监测" : "持续发送时提醒", Program.Preview ? "仅安装版可用" : "");
        summary.Children.Add(Gap(coverage, 10));
        summary.Children.Add(Divider());
        summary.Children.Add(Gap(Disclosure("判断条件", Lines([
            "后台 CPU 占整机至少 12%、GPU 最忙引擎至少 55% 或进程 I/O 达到 25 MiB/秒，其中一项持续满一分钟会触发提醒。",
            "同一应用在五分钟内至少三次重新启动且未见主窗口时提醒。",
            Program.Preview?"免安装版不采集网络流量。上传规则可以编辑和保存，无法在此版本触发。":$"通用后台上传阈值为 {settings.AlertMiB} MiB。会结合持续时间和监测完整性判断。"
        ])), 4)); Add(Panel(summary), 0);
        var sets = db.Versions().GroupBy(v => v.Id).ToList();
        Section("应用专属规则");
        if (sets.Count == 0) { Add(Panel(T("还没有专属规则。选择一个正在运行的应用即可编辑。", 13, "Dim"))); return; }
        foreach (var entries in sets)
        {
            var rule = entries.First(); var prev = entries.Skip(1).FirstOrDefault();
            var app = Find(rule.Id);
            string tag = app == null ? "" : Identity.Scope(app);
            bool match = tag != "" && tag == rule.Scope;
            var label = !rule.Enabled ? "已暂停" : Program.Preview ? "仅保存" : tag == "" ? "等待识别" : !match ? "待复核" : "已启用";
            var p = V(Row(T(rule.Name, 15, "Ink", true), Pill(label)), Gap(T(rule.Rule.Describe(), 13, "Dim"), 7));
            if (!match && !Program.Preview) p.Children.Add(Gap(T("当前未能核对适用版本。使用通用提醒。", 12, "Gold"), 6));
            var tools = Choices();
            if (app != null) tools.Children.Add(Btn("查看规则", () => RuleEditor(app)));
            void Set(SavedRule v, bool enable)
            {
                if (!Confirm("更改规则", rule.Name + " 将" + (enable ? "启用规则" : "使用通用提醒") + "。是否继续？")) return;
                db.Apply(v.Id, v.Name, v.Scope, v.Rule, enable); engine.Reload(); Draw();
            }
            var toggle = Btn(rule.Enabled ? "停用" : "启用", () => Set(rule, !rule.Enabled), "Clear", "Blue");
            toggle.IsEnabled = rule.Enabled || match;
            tools.Children.Add(toggle);
            if (prev != null && prev.Scope == tag) tools.Children.Add(Btn("恢复上一版", () => Set(prev, prev.Enabled), "Clear", "Blue"));
            tools.Children.Add(Btn("导出规则", () => SaveText(this, "余迹规则.json", rule.Rule.Serialize()), "Clear", "Blue"));
            p.Children.Add(Gap(Disclosure("版本与操作", tools), 9)); Add(Panel(p));
        }
    }
    void RuleEditor(AppSnapshot app)
    {
        var scope = Identity.Scope(app);
        var saved = db.Versions(app.Id).FirstOrDefault();
        var records = engine.Recent(app.Id);
        var report = Advisor.Report(records.Where(s => scope.Length != 0 && s.Scope == scope), DateTime.Now);
        var dlg = Popup("分析与专属规则", 660, 796);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        dlg.Closed += (_, _) => cancel.Cancel();
        var caption = T("本地试跑", 16, "Ink", true);
        var area = new TextBox
        {
            Text = saved?.Rule.Serialize() ?? Rule.Example,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            MinHeight = 72,
            MaxHeight = 150,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            MaxLength = 4096
        };
        var decision = T("", 13, "Blue", true); var result = T("", 13, "Dim");
        var replayInfo = V();
        var allow = Btn("验证并保存", () =>
        {
            try
            {
                var rule = Rule.Parse(area.Text);
                var actual = Find(app.Id);
                if (scope == "" || actual == null || Identity.Scope(actual) != scope) { MessageBox.Show(dlg, "应用已结束或文件发生变化，重新打开该应用后再绑定规则。"); return; }
                if (MessageBox.Show(dlg, app.Name + Environment.NewLine + rule.Describe() + Environment.NewLine + "只对当前应用版本生效，确认保存？", "保存本地规则", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                db.Apply(app.Id, app.Name, scope, rule); engine.Reload(); dlg.Close(); Go(4); Tip(Program.Preview ? "规则已保存。观察版不会触发上传提醒。" : "规则已保存，可离线使用");
            }
            catch (Exception e) { result.Text = e.Message; }
        }, "Blue");
        void Preview()
        {
            replayInfo.Children.Clear();
            try
            {
                var rule = Rule.Parse(area.Text);
                decision.Text = rule.Describe();
                result.Text = Rule.Compare(records, scope, rule) + (scope == "" ? " 当前无法绑定应用，请在程序运行时再试。" : "");
                allow.IsEnabled = scope != "";
                foreach (var s in records.Take(12))
                {
                    var outcome = s.Partial || s.Scope != scope || scope == "" ? "不可回放" : (s.Warned ? "原命中" : "原未命中") + " → " + (rule.Matches(s) ? "命中" : "未命中");
                    replayInfo.Children.Add(Gap(T($"{Stamp(s.At)}   {Bytes(s.Sent)}  ·  {s.ActiveSeconds} 秒     {outcome}", 12, "Dim"), 4));
                }
                if (records.Count == 0) replayInfo.Children.Add(T("暂无后台传输样本。", 12, "Dim"));
            }
            catch { allow.IsEnabled = false; decision.Text = "规则未通过校验"; result.Text = "请按下方格式填写。仅接受规定的五个字段和范围。"; }
        }
        var mib = new TextBox { Width = 74, MaxLength = 4 };
        var duration = new TextBox { Width = 68, MaxLength = 3 };
        var only = new CheckBox { Content = "只在关窗后使用专属条件", Foreground = C("Ink"), VerticalContentAlignment = VerticalAlignment.Center };
        var propose = new ComboBox { ItemsSource = new[] { "核对传输任务", "请求正常退出", "临时限制联网" }, MinWidth = 156, Padding = new(9, 6, 9, 6) };
        bool syncing = false;
        void SyncRule()
        {
            if (syncing) return;
            syncing = true;
            try
            {
                var r = Rule.Parse(area.Text); mib.Text = r.UploadMiB.ToString(); duration.Text = r.ActiveSeconds.ToString();
                only.IsChecked = r.OnlyAfterClose; propose.SelectedIndex = r.Suggestion == "close" ? 1 : r.Suggestion == "limit" ? 2 : 0;
            }
            catch { }
            finally { syncing = false; }
            Preview();
        }
        void SetFields()
        {
            if (syncing) return; syncing = true;
            int.TryParse(mib.Text, out var v); int.TryParse(duration.Text, out var s);
            area.Text = new Rule(1, v, s, only.IsChecked == true, propose.SelectedIndex switch { 1 => "close", 2 => "limit", _ => "check" }).Serialize();
            syncing = false; Preview();
        }
        mib.TextChanged += (_, _) => SetFields(); duration.TextChanged += (_, _) => SetFields(); only.Click += (_, _) => SetFields(); propose.SelectionChanged += (_, _) => SetFields();
        area.TextChanged += (_, _) => SyncRule(); SyncRule();
        var text = new TextBox { Text = report, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 165, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var api = Btn("调用内置 AI", () => { }, "Tint", "Blue");
        var apiFeedback = T("", 12, "Dim");
        api.Click += async (_, _) =>
        {
            if (settings.Endpoint == "" || settings.Model == "") { apiFeedback.Text = "请先在设置中配置模型和地址。也可以导出脱敏报告。"; return; }
            if (MessageBox.Show(dlg, $"将下方报告发送至\n{settings.Endpoint}\n模型 {settings.Model}\n\n仅含相对时间、发送量、活跃时长、状态标记和规则模板。调用可能产生费用。", "确认发送", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            api.IsEnabled = false; apiFeedback.Text = "正在分析…";
            try { var r = await Advisor.Analyze(settings, report, cancel.Token); area.Text = r.Serialize(); apiFeedback.Text = "已生成草稿。请复核试跑结果，尚未保存。"; }
            catch (Exception ex) { apiFeedback.Text = ex is InvalidOperationException && ex.Message.StartsWith("模型接口") ? ex.Message : "请求未完成或返回格式不符。原规则不受影响。"; }
            finally { api.IsEnabled = true; }
        };
        var tools = Choices(Btn("导出脱敏报告", () => SaveText(dlg, "余迹脱敏报告.json", report)), Btn("导入规则", () =>
        {
            var file = new OpenFileDialog { Filter = "JSON 规则|*.json|文本|*.txt" };
            if (file.ShowDialog(dlg) != true) return;
            try { if (new FileInfo(file.FileName).Length > 16384) throw new IOException("文件过大。"); area.Text = Rule.Parse(File.ReadAllText(file.FileName)).Serialize(); apiFeedback.Text = "文件校验通过。请复核条件与试跑结果。"; }
            catch (Exception) { apiFeedback.Text = "未导入。规则大小、字段或取值不符合模板，不能含脚本。"; }
        }), api);
        var contents = V(T(app.Name, 20, "Ink", true), Gap(T(Program.Preview ? "观察版可保存上传规则，当前未监测流量，规则不会触发。" : "仅调整上传提醒，所有操作仍需确认。", 13, Program.Preview ? "Gold" : "Dim"), 7),
          Gap(Disclosure("导入规则与 AI 分析", V(tools, apiFeedback, Gap(Disclosure("预览脱敏报告", text), 8))), 14),
          Gap(T("提醒条件", 15, "Ink", true), 18), Gap(Panel(V(Row(T("两分钟内累计发送"), H(mib, Gap(T("MiB", 12, "Dim"), 0, 8))), Gap(Row(T("其中发送活跃时间至少"), H(duration, Gap(T("秒", 12, "Dim"), 0, 8))), 9), Gap(Row(T("命中后建议"), propose), 9), Gap(only, 12)), "Paper", 14), 9), Gap(Disclosure("JSON 草稿与字段说明", V(area, Lines([Rule.Example, "发送量取 1–4096 MiB，活跃时间取 3–120 秒，onlyAfterClose 为 true 表示仅限关窗后。", "check 核对任务，close 请求退出，limit 临时断网。"]))), 10),
          Gap(Panel(V(caption, Gap(decision, 7), Gap(result, 8), Gap(Disclosure("查看回放样本", replayInfo), 9)), "Soft"), 17),
          Gap(Choices(allow, Btn("取消", () => dlg.Close())), 18));
        DialogContent(dlg, contents);
    }
}
