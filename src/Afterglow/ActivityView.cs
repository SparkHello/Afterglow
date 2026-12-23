using System.Globalization;
using System.Windows.Automation;
namespace Afterglow.Desktop;

internal sealed partial class Shell
{
    Border Divider() => new() { Height = 1, Background = C("Line") };
    Border Inset(UIElement child, double h = 20, double v = 16) => new() { Child = child, Padding = new(h, v, h, v) };
    Grid Fact(string label, string value, string note = "", string tone = "Ink")
    {
        var k = T(label, 13, "Dim"); k.Width = 110;
        var info = new WrapPanel();
        info.Children.Add(T(value, 14, tone, true));
        if (note.Length > 0) info.Children.Add(Gap(T(note, 12, "Dim"), 1, 12));
        var line = Row(info, null, k);
        line.Margin = new(1, 9, 1, 9);
        return line;
    }
    void FactTo(StackPanel list, string label, string value, string note = "", string tone = "Ink")
    {
        if (list.Children.Count > 0) list.Children.Add(Divider());
        list.Children.Add(Fact(label, value, note, tone));
    }
    Button Link(string label, Action action, string icon = "")
    {
        var b = Btn(label, action, "Clear", "Blue");
        b.Padding = new(5, 6, 5, 6); b.HorizontalAlignment = HorizontalAlignment.Left;
        if (icon != "") b.Content = H(Glyph(icon, "Blue", 14), Gap(T(label, 13, "Blue"), 0, 7));
        AutomationProperties.SetName(b, label);
        return b;
    }
    Border Note(string title, string note, string icon = "\uE946", bool caution = false)
    {
        var color = caution ? "Gold" : "Blue";
        return Panel(Row(V(T(title, 14, "Ink", true), Gap(T(note, 13, "Dim"), 4)), null, Glyph(icon, color, 18)),
            caution ? "Sand" : "Tint", 16, 12, false);
    }
    static string Duration(int seconds) => seconds < 60 ? $"{seconds} 秒" :
        seconds < 3600 ? $"{seconds / 60} 分钟" + (seconds % 60 > 0 ? $" {seconds % 60} 秒" : "") : $"{seconds / 3600} 小时 {seconds % 3600 / 60} 分钟";
    static string HighLabel(int seconds) => seconds <= 0 ? "刚刚升高" : seconds < ActivityTrace.Sustained ? "偏高 " + Duration(seconds) : "持续偏高 " + Duration(seconds);
    static string CpuText(AppSnapshot a) => !a.Trace.HasSample ? "正在采样" : a.Trace.CpuSeconds >= 0 ?
        HighLabel(a.Trace.CpuSeconds) : a.CpuPercent < 1 ? "几乎空闲" : a.CpuPercent < 5 ? "占用较低" : "有活动";
    static string MemoryText(MemoryTrend t) => t switch
    {
        MemoryTrend.Rising => "工作集增大",
        MemoryTrend.Falling => "工作集回落",
        MemoryTrend.Stable => "占用稳定",
        MemoryTrend.Variable => "占用有波动",
        _ => "正在观察"
    };
    static string ComponentLabel(ComponentKind k) => k switch
    {
        ComponentKind.Driver => "驱动",
        ComponentKind.Service => "服务",
        ComponentKind.Task => "计划任务",
        ComponentKind.Startup => "登录启动项",
        _ => "防火墙规则"
    };
    static string? Resident(AppSnapshot a)
    {
        if (a.Components.Any(x => x.Kind == ComponentKind.Driver && x.Active))
            return a.Components.Any(x => x.Kind == ComponentKind.Driver && x.Active && x.Name.StartsWith("heyboxfilter", StringComparison.OrdinalIgnoreCase)) ? "过滤驱动" : "驱动";
        return a.Components.Any(x => x.Kind == ComponentKind.Service && x.Active) ? "服务" : null;
    }
    static string SummaryText(AppSnapshot a)
    {
        if (a.Exited) return (a.SeenRunning ? "应用已退出" : "未见应用进程") + (Resident(a) is string part ? $"，{part}仍在运行" : "");
        if (a.MainEnded) return "主程序已退出，仍有相关进程";
        if (a.HasWindow) return "应用窗口仍然可见";
        return a.WasVisible ? "窗口已收起，应用仍在后台运行" : "应用正在后台运行";
    }
    static string? Heavy(AppSnapshot a) => a.HasWindow || a.Exited ? null : a.Trace.SustainedResource;
    static string? CpuLeader(AppSnapshot a)
    {
        var candidate = a.Processes.MaxBy(p => p.CpuPercent ?? 0);
        return candidate?.CpuPercent >= 1 && candidate.CpuPercent >= a.CpuPercent * .5 ? candidate.Name : null;
    }

    // Draw the real samples only. A short history leaves the earlier part blank.
    sealed class CpuChart(Shell shell) : FrameworkElement
    {
        ActivityTrace trace = ActivityTrace.Empty;
        bool foreground;
        public void Set(ActivityTrace next, string description, bool hasWindow)
        {
            trace = next; foreground = hasWindow;
            AutomationProperties.SetName(this, description);
            InvalidateVisual();
        }
        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var samples = trace.Points;
            var width = ActualWidth - 6;
            if (width < 75 || samples.Count == 0) return;
            var now = samples[^1].Tick;
            var top = 18d;
            var baseline = ActualHeight - 5;
            double max = Math.Max(25, Math.Ceiling(samples.Max(p => p.Cpu) / 25) * 25);
            double X(long time) => 3 + width * (1 - (now - time) / (double)ActivityTrace.Horizon);
            Point Pos(ActivityPoint p) => new(X(p.Tick), baseline - (baseline - top) * p.Cpu / max);
            var ink = shell.C(!foreground && trace.CpuSeconds >= ActivityTrace.Sustained ? "Gold" : "Blue");
            var grid = new Pen(shell.C("Line"), 1);
            for (int line = 0; line <= 2; line++)
            {
                var y = baseline - (baseline - top) * line / 2;
                dc.DrawLine(grid, new Point(3, y), new Point(width + 3, y));
            }
            var marker = trace.WindowHiddenAt;
            bool show = marker.HasValue && marker.Value >= samples[0].Tick && marker.Value <= now;
            double at = show ? X(marker!.Value) : 0;
            if (samples.Count > 1)
            {
                var shape = new StreamGeometry();
                using (var path = shape.Open())
                {
                    path.BeginFigure(new Point(Pos(samples[0]).X, baseline), true, true);
                    foreach (var p in samples) path.LineTo(Pos(p), true, false);
                    path.LineTo(new Point(width + 3, baseline), true, false);
                }
                var shade = ((SolidColorBrush)ink).Color;
                var fill = new LinearGradientBrush(shade, Color.FromArgb(0, shade.R, shade.G, shade.B), 90) { Opacity = .14 };
                dc.DrawGeometry(fill, null, shape);
                var strong = new Pen(ink, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                var muted = new Pen(shell.C("Dim"), 1.5);
                for (int i = 1; i < samples.Count; i++)
                    dc.DrawLine(show && samples[i].Tick <= marker ? muted : strong, Pos(samples[i - 1]), Pos(samples[i]));
            }
            if (show)
            {
                dc.DrawLine(new Pen(shell.C("Dim"), 1) { DashStyle = DashStyles.Dash }, new Point(at, top), new Point(at, baseline));
                var stamp = new FormattedText("关窗", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface(shell.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 11, shell.C("Dim"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(stamp, new Point(Math.Clamp(at - stamp.Width / 2, 0, width - stamp.Width), 0));
            }
            dc.DrawEllipse(ink, null, Pos(samples[^1]), 3, 3);
        }
    }
}
