namespace Afterglow.Desktop;

internal sealed partial class Shell
{
    internal void InspectEvent(Notice n)
    {
        var dlg = Popup("事件详情", 595, 550);
        using var cancel = new CancellationTokenSource();
        dlg.Closed += (_, _) => cancel.Cancel();
        var now = DateTime.Now;
        var report = Advisor.EventReport(n, now);
        var preview = new TextBox { Text = report, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 180, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var feedback = T("只分享本条记录的类别、来源类型、相对时间和提醒标记。不会发送上方原文。", 13, "Dim");
        var ask = Btn("分析这条记录", () => { }, "Blue");
        ask.Click += async (_, _) =>
        {
            if (settings.Endpoint == "" || settings.Model == "") { feedback.Text = "先在设置中填写模型和接口地址，或导出脱敏报告交给自己的 AI。"; return; }
            var cfg = settings with { };
            if (MessageBox.Show(dlg, $"仅发送下方脱敏报告至\n{cfg.Endpoint}\n模型 {cfg.Model}\n\n调用可能产生费用。返回的文字不会触发任何操作。", "确认发送", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            ask.IsEnabled = false; feedback.Text = "正在分析，关闭窗口可取消…";
            try
            {
                string advice = await Advisor.Diagnose(cfg, n, now, cancel.Token);
                feedback.Text = "AI 建议 · 请自行核实\n\n" + advice;
            }
            catch (Exception ex) { feedback.Text = ex is InvalidOperationException && ex.Message.StartsWith("模型接口") ? ex.Message : "请求未完成或返回格式不符。请检查模型配置与网络。"; }
            finally { ask.IsEnabled = true; }
        };
        var actions = Choices(ask, Btn("导出脱敏报告", () => SaveText(dlg, "余迹事件摘要.json", report)));
        var buttons = Choices(Btn("关闭", () => dlg.Close()));
        if (Find(n.AppId) != null) buttons.Children.Add(Btn("查看应用", () => { dlg.Close(); OpenApp(n.AppId); }, "Clear", "Blue"));
        else if (n.AppId is Engine.Coverage or "@startup") buttons.Children.Add(Btn(n.AppId == Engine.Coverage ? "检查监测状态" : "查看自启动", () => { dlg.Close(); Go(n.AppId == Engine.Coverage ? 5 : 3); }, "Clear", "Blue"));
        var content = V(Row(T(n.Name, 15, "Ink", true), Pill(n.Alert ? "当时的提醒" : "事件记录", n.Alert ? "Gold" : "Blue", n.Alert ? "Sand" : "Tint")),
            Gap(T(NoticeTitle(n), 21, "Ink", true), 18), Gap(T(n.At.ToString("g"), 13, "Dim"), 6));
        if (n.Alert) content.Children.Add(Gap(T(NextStep(n), 14, "Ink"), 12));
        content.Children.Add(Gap(Panel(Disclosure("查看当时的判断依据", Lines([n.Detail])), "Paper", 12), 18));
        content.Children.Add(Gap(Panel(Disclosure("AI 分析与导出", V(feedback, Gap(actions, 14), Gap(Disclosure("预览脱敏内容", preview), 7))), "Paper", 12), 10));
        content.Children.Add(Gap(buttons, 18));
        DialogContent(dlg, content);
    }
}
