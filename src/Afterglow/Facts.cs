namespace Afterglow.Desktop;

internal sealed partial class Shell
{
    void FillFacts(StackPanel facts, AppSnapshot a)
    {
        facts.Children.Clear();
        if (a.Exited) FactTo(facts, "关联进程", "未发现");
        else
        {
            FactTo(facts, "窗口状态", a.HasWindow ? "可见" : a.WasVisible ? "已收起" : "未见主窗口",
                a.MainEnded ? "仍有相关进程" : a.HasWindow ? "" : "后台运行中");
            if (a.Trace.CpuSeconds >= 0 && CpuLeader(a) is { } name)
                FactTo(facts, "主要占用进程", name);
            string memory = MemoryText(a.Trace.Memory);
            string io = !a.Trace.HasSample ? "正在采样" : a.Trace.IoSeconds >= 0 ? HighLabel(a.Trace.IoSeconds) :
                a.IOReadBytesPerSecond + a.IOWriteBytesPerSecond < 1024 ? "几乎空闲" : "有读写";
            string gpu = a.GpuPercent == null ? "未获取" : a.Trace.GpuSeconds >= 0 ? HighLabel(a.Trace.GpuSeconds) :
                a.GpuPercent < 1 ? "几乎空闲" : "有活动";
            if (a.Trace.IoSeconds < 0 && a.Trace.GpuSeconds < 0)
            {
                var normal = "I/O " + io + (a.GpuPercent != null ? "   ·   GPU " + gpu : "");
                FactTo(facts, "其他资源", "内存" + (a.Trace.Memory == MemoryTrend.Pending ? "观察中" : memory.Replace("工作集", "")), normal);
            }
            else
            {
                FactTo(facts, "内存", memory);
                if (a.Trace.IoSeconds >= 0) FactTo(facts, "进程 I/O", io);
                if (a.Trace.GpuSeconds >= 0) FactTo(facts, "GPU 引擎", gpu);
            }
        }
        if (current?.Traffic.Available != true) FactTo(facts, "网络流量", "未监测", Program.Lab ? "可在实测中开启" : Program.ObservationOnly ? "免安装观察版" : "流量服务未连接");
        else if (a.Id == "app.clash.verge") FactTo(facts, "网络流量", "代理转发单列");
        else if (current.Traffic.Incomplete) FactTo(facts, "网络流量", "部分缺失", "", "Gold");
        else if (!a.Exited)
        {
            var u = current.Current.GetValueOrDefault(a.Id);
            var network = u?.Sent > 0 && u.Received > 0 ? "正在收发" : u?.Sent > 0 ? "正在发送" : u?.Received > 0 ? "正在接收" : "本轮未见传输";
            FactTo(facts, "网络流量", network);
        }
        var run = a.Components.Where(x => x.Kind == ComponentKind.Startup).ToList();
        if (run.Count != 0) FactTo(facts, "登录启动项", run.Any(x => x.Active) ? "已登记" : "已禁用", run.Any(x => x.Active) ? "下次登录可能启动" : "");
        foreach (var k in new[] { ComponentKind.Driver, ComponentKind.Service })
            if (a.Components.Any(x => x.Kind == k && x.Active) && (!a.Exited || k == ComponentKind.Service && Resident(a) != "服务"))
                FactTo(facts, ComponentLabel(k), "运行中");
    }
    StackPanel Technical(AppSnapshot a)
    {
        var list = V();
        if (!a.Exited)
        {
            FactTo(list, "CPU 占用", a.Trace.HasSample ? StudyReport.CpuText(a.CpuPercent, compact: true) : "等待采样", "整机占比");
            FactTo(list, "进程工作集", Bytes(a.WorkingSet));
            if (a.Trace.HasSample) FactTo(list, "进程 I/O", $"读 {Bytes(a.IOReadBytesPerSecond)}/秒   写 {Bytes(a.IOWriteBytesPerSecond)}/秒");
            FactTo(list, "最忙 GPU 引擎", a.GpuPercent is double load ? $"{load:F1}%" : "未获取");
            if (current?.Traffic.Available == true && a.Id != "app.clash.verge")
            {
                if (current.Current.GetValueOrDefault(a.Id) is { } u)
                {
                    FactTo(list, "本轮收发", $"发送 {Bytes(u.Sent)}   接收 {Bytes(u.Received)}", u.Partial ? "部分记录" : "");
                    FactTo(list, "回环发送", Bytes(u.Local));
                }
                else FactTo(list, "本轮收发", current.Traffic.Incomplete ? "缺少数据" : "未见归属流量");
            }
            if (a.Association != "") FactTo(list, "归属依据", a.Association);
        }
        foreach (var x in a.Components.OrderBy(x => x.Kind)) FactTo(list, ComponentLabel(x.Kind), x.Name, x.Status);
        if (list.Children.Count == 0) list.Children.Add(Gap(T("没有其他可核实的应用明细。", 13, "Dim"), 8));
        if (a.Id is "app.heybox.accelerator" or "app.clash.verge")
            list.Children.Add(Gap(Link("查看系统网络与代理", () => { showSystem = true; Go(5); }), 8));
        return list;
    }
    StackPanel Explain(AppSnapshot a)
    {
        var lines = new List<string>();
        if (a.Components.Any(x => x.Kind == ComponentKind.Driver))
            lines.Add("驱动可在主程序结束后继续运行。驱动已加载本身不能证明正在加速、转发或拖慢游戏。");
        if (a.Components.Any(x => x.Kind == ComponentKind.Startup))
            lines.Add("登录启动项影响下一次登录。已经登记的应用当前也可能处于退出状态。");
        if (!a.Exited)
        {
            lines.Add("CPU 按整机计算。后台连续达到 12% 满一分钟才触发持续占用提醒。竖线标记最后一次观察到主窗口消失的时间，空白处没有采样。");
            lines.Add("内存比较近两分钟内工作集的前后变化，至少观察 30 秒。共享页可能重复计入，增长不代表内存泄漏。");
            lines.Add("进程 I/O 包括文件、网络和设备。GPU 取可读取的最忙引擎。");
        }
        lines.Add(Program.Preview ? "免安装观察版不会采集流量。无法确定当前是否有上传。" : "代理转发单列。仅凭发送量无法确认传输用途。");
        if (a.Exited) lines.Add("未发现进程只代表在本次检查范围内没有找到。共享服务、驱动和其他用户的进程可能无法归属。");
        return Lines(lines);
    }
}
