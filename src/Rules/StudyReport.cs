using System.Text;
using System.Text.Json;

namespace Afterglow.Rules;

public static class StudyReport
{
    public static string Clock(int seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"mm\:ss");
    public static string Size(long bytes)
    {
        double value = bytes;
        int i = 0;
        while (value >= 1024 && i < 4) { i++; value /= 1024; }
        return $"{value:0.##} {new[] { "B", "KiB", "MiB", "GiB", "TiB" }[i]}";
    }
    // Preserve the distinction between measured zero and activity below display precision.
    public static string CpuText(double value, bool compact = false)
    {
        if (!double.IsFinite(value) || value < 0) return "—";
        if (value == 0) return "0%";
        if (value < 0.01) return "低于 0.01%";
        return compact && value >= 0.1 ? $"{value:F1}%" : $"{value:F2}%";
    }
    public static string Duration(int seconds) => seconds < 60 ? $"{seconds} 秒" :
        seconds % 60 == 0 ? $"{seconds / 60} 分钟" : $"{seconds / 60} 分 {seconds % 60} 秒";
    public static string Title(Phase phase) => phase switch
    {
        Phase.Waiting => "等待应用出现", Phase.Absent => "未见关联进程", Phase.Background => "后台运行",
        Phase.Helpers => "窗口进程退出，仍有关联进程", Phase.Hidden => "窗口收起，进程仍在",
        Phase.Visible => "窗口可见", Phase.Break => "采样中断", _ => "进程或窗口状态待核实"
    };
    public static string Mark(Label label) => label switch
    {
        Label.Idle => "空闲", Label.Transfer => "正常传输", Label.Close => "已点关窗", Label.Exit => "已选退出", _ => "自动观察"
    };
    public static string Rating(Review review) => review switch
    {
        Review.Useful => "提醒有用", Review.FalseAlarm => "有误报", Review.Missed => "有漏报",
        Review.Unsure => "无法判断", _ => "未评价"
    };
    public static string Status(Finish value) => value switch
    {
        Finish.Running => "实测中", Finish.Interrupted => "上次意外中断", Finish.AppExit => "随余迹退出",
        Finish.Limit => "已达记录上限", _ => "已结束"
    };
    public static string Activity(Period p)
    {
        if (p.Phase == Phase.Break) return "这段时间缺少观测";
        if (p.Phase == Phase.Limited) return "本轮无法完整核对";
        if (!p.Running) return p.ActiveComponents > 0 ? "仍发现运行中的服务或驱动" :
            p.Phase == Phase.Waiting ? "开始记录基线" : "本段未见关联进程";
        return p.Sustained ? "出现持续高占用" : p.CpuSamples < 2 ? "资源样本较少" :
            p.CpuSum / p.CpuSamples >= 5 ? "处理器较活跃" : p.PeakCpu >= 12 ? "处理器有短时波动" :
            p.CpuSum / p.CpuSamples < 1 ? "处理器占用轻微" : "处理器有一定活动";
    }
    // A short description of observed direction only. It never infers the user's intent
    // or the transport protocol, and does not change alert thresholds.
    public static string TrafficDescription(Period p)
    {
        if (!p.Running) return "无可归属的应用样本";
        bool localListen = p.LastLocalListeners > 0 && p.LastOtherListeners == 0 && p.PeakOtherListeners == 0 &&
            p.PeakRemoteTcp == 0 && p.PeakLocalTcp == 0 && p.PeakUdp == 0 && p.ListenerSamples == p.Samples;
        if (p.FlowSamples == 0) return localListen ? "本机监听，流量未核验" : "流量未核验";
        if (p.AppSamples == 0) return "等待稳定样本";
        if (p.LowRateAlerts > 0) return "长时间低速发送达到提醒条件";
        if (p.UploadAlerts > 0) return "发送达到提醒条件";
        if (!p.Complete) return "部分流量未核实";
        if (p.Up == 0 && p.Down == 0 && localListen && p.Loop == 0) return "仅见本机监听，未见非回环收发";
        if (p.Up == 0 && p.Down == 0) return p.Loop > 0 ? "仅见本机通信" : "未见收发";
        if (p.Up + p.Down < 256 * 1024) return "少量收发";
        if (p.Down >= p.Up * 4.0) return "以接收为主";
        if (p.Up >= p.Down * 4.0) return "以发送为主";
        return "双向收发";
    }
    public static string Network(Period p)
    {
        if (p.FlowSamples == 0) return "应用流量未核实";
        if (!p.Running) return "无可归属的应用样本";
        if (p.AppSamples == 0) return "等待稳定样本";
        if (p.Up > 0) return (p.Complete ? "发送 " : "已观测发送 ") + Size(p.Up);
        if (!p.Complete) return "统计有缺口";
        return p.Loop > 0 ? "仅见本机发送" : "未见非回环发送";
    }
    public static int UnseenFor(StudyRecord record)
    {
        int start = record.Elapsed;
        for (int i = record.Periods.Length - 1; i >= 0 && record.Periods[i].Phase == Phase.Absent; i--)
            start = record.Periods[i].From;
        return Math.Max(0, record.Elapsed - start);
    }
    public static int ResidualSeconds(ResidualWatch value) => Math.Max(0, (value.Ended ?? value.LastSeen) - value.Started);
    // The local view may show the surviving file name. Exports keep it generic.
    public static string? ResidualLine(StudyRecord record, bool local = false)
    {
        if (record.Residual is not { } r) return null;
        string who = local && r.SoleHelper.Length > 0 ? r.SoleHelper : $"{Math.Max(1, r.LastProcesses)} 个关联进程";
        string state = r.Reappeared
            ? (r.Present ? $"消失后再次出现，最近一次在 {Clock(r.LastSeen)} 仍可见" : "曾消失后再次出现，随后又消失")
            : r.Present
                ? (record.Active ? $"已持续 {Duration(ResidualSeconds(r))}" : $"结束时仍可见，已观察 {Duration(ResidualSeconds(r))}")
                : $"持续 {Duration(ResidualSeconds(r))} 后消失";
        return $"退出后残留：{who}，{state}";
    }
    public static string TrialLine(StudyRecord record)
    {
        if (record.Trial is not { } t) return "";
        string status = t.Active ? "进行中" : "已停止";
        string result = t.Evaluated == 0 ? "尚无可评估的完整采样窗口" : $"已评估 {t.Evaluated} 次采样窗口，命中 {t.Matched} 次";
        string when = t.FirstMatch >= 0 ? $"，首次命中 {Clock(t.FirstMatch)}，最近命中 {Clock(t.LastMatch)}" : "";
        return $"专属规则试运行：{status}，{result}{when}，身份不符跳过 {t.Skipped} 次。";
    }
    // Use the sampled lifecycle for this comparison. Manual labels cannot turn a
    // foreground transfer into evidence of activity after the window disappeared.
    public static string? AfterClose(StudyRecord record)
    {
        var hidden = record.Periods.Where(p => p.Phase is Phase.Hidden or Phase.Helpers && p.Label != Label.Exit).ToArray();
        if (hidden.Length == 0) return null;
        if (hidden.Any(p => p.UploadAlerts > 0)) return "关窗后发送达到提醒条件，建议核对任务";
        if (hidden.Sum(p => p.FlowSamples) == 0) return "关窗后仍有进程，未核验应用流量";
        if (hidden.Sum(p => p.AppSamples) == 0) return "关窗后仍有进程，稳定样本不足";
        if (hidden.Any(p => !p.Complete) || record.Periods.Any(p => p.From >= hidden[0].From && p.To <= hidden[^1].To && p.Phase is Phase.Limited or Phase.Break))
            return "关窗后仍有进程，部分流量未能核实";
        var sent = hidden.Sum(p => p.Up);
        var received = hidden.Sum(p => p.Down);
        if (sent == 0)
            return hidden.Any(p => p.Loop > 0) ? "关窗后只见本机发送" : "关窗后未见非回环发送";
        if (sent < 256 * 1024) return "关窗后仍有进程，仅见少量发送";
        if (received >= 4.0 * sent) return "关窗后仍有收发，以接收为主";
        return "关窗后仍有发送，可核对传输任务";
    }

    public static string Summary(StudyRecord record)
    {
        var p = record.Periods.LastOrDefault();
        if (p == null) return record.Active ? "等待首轮采样" : "没有采到有效样本";
        if (p.Phase == Phase.Absent)
        {
            int duration = UnseenFor(record);
            return p.ActiveComponents > 0 ? "未见关联进程，仍有组件运行" :
                duration < 3 ? "本轮未见关联进程" : $"连续 {Duration(duration)} 未见关联进程";
        }
        if (p.LowRateAlerts > 0) return "本段长时间低速发送触发提醒，建议核对传输任务";
        if (p.UploadAlerts > 0) return "本段发送触发提醒，建议核对传输任务";
        if (p.Sustained && p.Running && p.Phase != Phase.Visible) return "后台出现持续高占用";
        if (p.Running && p.Label == Label.Exit && p.Phase != Phase.Visible)
            return $"已选退出，仍有 {p.LastProcesses} 个关联进程";
        if (p.Running && p.Phase != Phase.Visible && record.Periods.Length > 1 && record.Periods[^2].Phase == Phase.Absent)
            return "关联进程再次出现";
        return Title(p.Phase);
    }
    public static string Json(StudyRecord record)
    {
        // Positive allowlist. Never serialize the study object, inventory or free-text user data.
        var stages = record.Periods.Select(p => new
        {
            fromSeconds = p.From, toSeconds = p.To, phase = p.Phase.ToString(), marker = p.Label.ToString(), p.Samples,
            p.ProcessPeak, p.LastProcesses, p.ActiveComponents, p.RegisteredServices, p.LoginEntries, p.RegisteredTasks, p.CpuSamples,
            meanCpuPercent = p.CpuSamples > 0 ? Math.Round(p.CpuSum / p.CpuSamples, 3) : (double?)null,
            peakCpuPercent = p.CpuSamples > 0 ? Math.Round(p.PeakCpu, 3) : (double?)null,
            peakWorkingSet = p.ProcessPeak > 0 ? p.PeakMemory : (long?)null,
            lastWorkingSet = p.LastMemory > 0 ? p.LastMemory : (long?)null, p.Sustained, p.Alerts, p.UploadAlerts, p.LowRateAlerts,
            p.FlowSamples, p.PartialSamples, p.Complete, p.AppSamples,
            sent = p.AppSamples > 0 ? p.Up : (long?)null, received = p.AppSamples > 0 ? p.Down : (long?)null,
            boundarySent = p.FlowSamples > 0 && p.Running ? p.BoundaryUp : (long?)null,
            boundaryReceived = p.FlowSamples > 0 && p.Running ? p.BoundaryDown : (long?)null,
            loopbackSent = p.FlowSamples > 0 && p.Running ? p.Loop : (long?)null,
            relaySent = p.FlowSamples > 0 ? p.RelayUp : (long?)null,
            unattributedSent = p.FlowSamples > 0 ? p.UnknownUp : (long?)null,
            adapterSamples = p.PhysicalSamples, adapterSent = p.PhysicalSamples > 0 ? p.PhysicalUp : (long?)null,
            adapterReceived = p.PhysicalSamples > 0 ? p.PhysicalDown : (long?)null,
            p.SocketSamples, nonLoopbackTcpPeak = p.SocketSamples > 0 ? p.PeakRemoteTcp : (int?)null,
            loopbackTcpPeak = p.SocketSamples > 0 ? p.PeakLocalTcp : (int?)null, udpPortsPeak = p.SocketSamples > 0 ? p.PeakUdp : (int?)null,
            p.ListenerSamples, localListenPeak = p.ListenerSamples > 0 ? p.PeakLocalListeners : (int?)null,
            otherListenPeak = p.ListenerSamples > 0 ? p.PeakOtherListeners : (int?)null,
            p.LastLocalListeners, p.LastOtherListeners
        });
        var residual = record.Residual is { } r ? new
        {
            startedSeconds = r.Started, lastSeenSeconds = r.LastSeen,
            endedSeconds = r.Ended, observedSeconds = ResidualSeconds(r), r.Samples,
            processPeak = r.ProcessPeak, lastProcesses = r.LastProcesses,
            peakWorkingSet = r.PeakMemory, lastWorkingSet = r.LastMemory,
            soleHelperObserved = r.SoleHelper.Length > 0, stillPresentAtLastSample = r.Present, r.Reappeared
        } : null;
        var trial = record.Trial is { } t ? new
        {
            active = t.Active, startedSeconds = t.Started, t.Evaluated, t.Matched, t.Skipped,
            firstMatchSeconds = t.FirstMatch >= 0 ? t.FirstMatch : (int?)null,
            lastMatchSeconds = t.LastMatch >= 0 ? t.LastMatch : (int?)null,
            rule = new { t.Rule.Schema, t.Rule.UploadMiB, t.Rule.ActiveSeconds, t.Rule.OnlyAfterClose, t.Rule.Suggestion }
        } : null;
        return JsonSerializer.Serialize(new { schema = 2, build = "0.3.2", bytes = "observed, non-loopback, excludes boundaries",
            finish = record.Finish.ToString(), review = record.Review.ToString(), record.Alerts, residual, trial, stages },
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
    }
    public static string Markdown(StudyRecord record)
    {
        var b = new StringBuilder("# 余迹 · 单应用实测\n\n");
        b.AppendLine($"**{Summary(record)}**\n\n{Status(record.Finish)} · 经过 {Clock(record.Elapsed)} · 提醒 {record.Alerts} 次 · {Rating(record.Review)}\n");
        if (AfterClose(record) is string finding) b.AppendLine($"{finding}。切换时的数据单列。\n");
        if (ResidualLine(record) is string residual) b.AppendLine($"{residual}。残留只按「已选退出」后的进程样本追踪，服务、驱动和启动项另列。\n");
        int lowRateAlerts = record.Periods.Sum(p => p.LowRateAlerts);
        if (lowRateAlerts > 0)
            b.AppendLine($"本轮有 {lowRateAlerts} 次提醒来自长时间低速发送（至少持续 60 分钟、30 个活跃分钟）。\n");
        b.AppendLine("| 从开始计时 | 手动标记 | 实际状态 | 资源表现 | 流量概况 | 非回环发送 | 提醒 |");
        b.AppendLine("|---|---|---|---|---|---|---:|");
        foreach (var p in record.Periods)
            b.AppendLine($"| {Clock(p.From)}–{Clock(p.To)} | {Mark(p.Label)} | {Title(p.Phase)} | {Activity(p)} | {(p.Running ? TrafficDescription(p) : "—")} | {Network(p)} | {p.Alerts} |");
        b.AppendLine("\n## 采样依据\n");
        b.AppendLine("| 起点 | 进程峰值 | 平均 CPU | 工作集峰值 | 收到 | 切换时发送 | 切换时收到 | 回环发送 | 代理发送 | 来源不明发送 | 物理网卡发送 | 完整流量样本 |");
        b.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var p in record.Periods)
        {
            string net(long n) => p.FlowSamples > 0 ? Size(n) : "—";
            b.AppendLine($"| {Clock(p.From)} | {p.ProcessPeak} | {(p.CpuSamples == 0 ? "—" : CpuText(p.CpuSum / p.CpuSamples))} | {(p.Running ? Size(p.PeakMemory) : "—")} | {(p.AppSamples > 0 ? Size(p.Down) : "—")} | {(p.Running ? net(p.BoundaryUp) : "—")} | {(p.Running ? net(p.BoundaryDown) : "—")} | {(p.Running ? net(p.Loop) : "—")} | {net(p.RelayUp)} | {net(p.UnknownUp)} | {(p.PhysicalSamples > 0 ? Size(p.PhysicalUp) : "—")} | {p.FlowSamples - p.PartialSamples}/{p.Samples} |");
        }
        if (record.Periods.LastOrDefault() is { } last)
        {
            if (last.ListenerSamples > 0)
                b.AppendLine($"\n最后一段 TCP 监听的峰值为本机回环 {last.PeakLocalListeners} 个、其他绑定 {last.PeakOtherListeners} 个。监听本身不代表有连接或传输。");
            if (last.LoginEntries > 0) b.AppendLine("\n最后一轮可见已登记的登录启动项，下次登录时可能重新启动。");
            if (last.LastMemory > 0) b.AppendLine($"\n最后一轮可见 {last.LastProcesses} 个进程，工作集合计 {Size(last.LastMemory)}。共享内存可能重复计算。");
            if (last.RegisteredServices > 0 || last.RegisteredTasks > 0) b.AppendLine($"\n最后一轮可见 {last.RegisteredServices} 个服务和 {last.RegisteredTasks} 个计划任务，登记状态与运行状态分开判断。");
        }
        if (record.Trial is { } trial)
        {
            b.AppendLine("\n## 专属规则试运行\n");
            b.AppendLine($"规则：{trial.Rule.Describe()}\n");
            b.AppendLine(TrialLine(record) + "\n");
            b.AppendLine("试运行逐采样比较条件，不产生提醒、不改写规则，也不会执行建议操作。正式提醒还会合并同一事件。");
        }
        b.AppendLine("\n## 如何理解\n");
        b.AppendLine("- 时间取自各阶段首次和末次采样，通常相隔约 3 秒。手动标记仅供对照。窗口隐藏也可能是最小化到托盘。");
        b.AppendLine("- 应用收发按进程及创建时间归属。阶段切换首轮单列，避免将关窗前的流量归入关窗后。缺测显示为横线，不能视作零。");
        b.AppendLine("- 少量收发表示本段非回环收发总计不足 256 KiB。收发相差至少四倍时显示主要方向，无关协议或传输用途。");
        b.AppendLine("- 代理、未归属和整机物理网卡供对照，各列可能重叠。连接、监听端口或发送量均不足以证明 P2P 或传输用途。");
        b.AppendLine("- 未见关联进程仅限可识别范围。短命进程、受保护组件及经代理中转的流量可能无法核对。");
        return b.ToString();
    }
}
