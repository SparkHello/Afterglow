using System.Diagnostics;

namespace Afterglow.Core;

/// <summary>A single-consumer read-only sampler. Call from the background, roughly every 3 seconds.</summary>
public sealed class AppMonitor : IDisposable
{
    private readonly AppIdentity _products = new();
    private readonly GpuSampler _gpu = new();
    private readonly SystemInventory _inventory;
    private readonly Lifecycle _life = new();
    private readonly Dictionary<int, Cached> _cache = [];
    private readonly object _lock = new();
    private long _timestamp;
    private bool _disposed;
    private sealed record Cached(Sample Previous, string Path, Product? Product, bool Primary, bool Visible);
    public AppMonitor() => _inventory = new(_products);

    public MonitorFrame Poll() => Poll(null);
    public MonitorFrame Poll(string? focusedApp)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var rows = WindowsProcesses.Read(out bool partial);
            var time = Stopwatch.GetTimestamp();
            var seconds = _timestamp == 0 ? 0 : Stopwatch.GetElapsedTime(_timestamp,time).TotalSeconds;
            _timestamp = time;
            var windows = WindowsProcesses.VisibleWindows();
            var gpu = _gpu.Poll();
            var notices = new List<Observation>();
            var system = new List<string>();
            int restricted = 0;
            var groups = new Dictionary<string,Reading>(StringComparer.Ordinal);
            var removed = new HashSet<int>(_cache.Keys);
            foreach (Sample s in rows)
            {
                if (s.Session != WindowsProcesses.Session && s.Session != 0 || s.Pid == Environment.ProcessId) continue;
                removed.Remove(s.Pid);
                var old = _cache.GetValueOrDefault(s.Pid);
                bool same = old is not null && old.Previous.StartUtcTicks == s.StartUtcTicks;
                bool visible = windows?.Contains(s.Pid) ?? (same && old!.Visible);
                string path = same ? old!.Path : WindowsProcesses.ImagePath(s);
                if (path.Length == 0)
                {
                    if (s.Session == WindowsProcesses.Session) restricted++;
                    // Don't associate inaccessible or dead processes with the owner of a name alone.
                    _cache.Remove(s.Pid);
                    continue;
                }
                Product? product = same ? old!.Product : null;
                bool windowsHost = AppIdentity.IsWindows(path) || !AppIdentity.IsLocal(path);
                bool include = !windowsHost || visible || product != null;
                if (s.Session == 0 && windowsHost) include = false;
                if (s.Exe.Equals("Afterglow.Agent.exe", StringComparison.OrdinalIgnoreCase)) include = false;
                if (!include)
                {
                    _cache[s.Pid] = new(s, path, null, false, visible);
                    continue;
                }
                product ??= _products.Resolve(path);
                if (!groups.TryGetValue(product.Id, out var group)) groups[product.Id] = group = new(product);
                bool primary = visible || (same && old!.Primary);
                long t = same && seconds > 0.05 ? s.ProcessorTicks - old!.Previous.ProcessorTicks : 0;
                double? cpu = null;
                if (same && seconds is > 0.05 and <= 12)
                {
                    group.HasDelta = true;
                    cpu = Math.Max(0, t) / (seconds * TimeSpan.TicksPerSecond * Environment.ProcessorCount) * 100;
                    group.Cpu += cpu.Value;
                    group.Read += Math.Max(0, (long)((s.ReadBytes - old!.Previous.ReadBytes) / seconds));
                    group.Write += Math.Max(0, (long)((s.WrittenBytes - old!.Previous.WrittenBytes) / seconds));
                }
                if (s.StartUtcTicks <= _gpu.IntervalStart && gpu.TryGetValue(s.Pid, out var load))
                    group.Gpu = Math.Max(group.Gpu ?? 0, load);
                group.Memory += Math.Max(0,s.WorkingSet);
                group.Items.Add(new(s.Pid,s.Exe,path,s.StartUtcTicks)
                    { HasWindow = visible, IsPrimary = primary, ParentPid = s.ParentPid, CpuPercent = cpu });
                _cache[s.Pid] = new(s, path, product, primary, visible);
            }
            foreach (int pid in removed) _cache.Remove(pid);
            // Attach formerly visible parent roots to the visible UI family only if the same product,
            // the same snapshot and a compatible creation order agree.
            foreach (var group in groups.Values)
            {
                if (group.Items.Count < 2 || !group.Items.Exists(x=>x.HasWindow)) continue;
                var pids = group.Items.ToDictionary(x=>x.Pid);
                foreach (var item in group.Items)
                {
                    if (!item.HasWindow) continue;
                    var child = item;
                    for (int depth = 0; depth < 8 && pids.TryGetValue(child.ParentPid, out var parent); depth++)
                    {
                        if (parent.StartUtcTicks > child.StartUtcTicks || parent.Pid == child.Pid) break;
                        if (!parent.IsPrimary)
                            _cache[parent.Pid] = _cache[parent.Pid] with { Primary = true };
                        child = parent;
                    }
                }
                for (int i=0; i<group.Items.Count; i++)
                {
                    var p = group.Items[i];
                    if (_cache[p.Pid].Primary != p.IsPrimary) group.Items[i] = p with { IsPrimary = true };
                }
            }
            if (partial) system.Add("进程快照使用兼容模式，部分进程与父子关系可能缺失。");
            if (windows is null) system.Add("暂时无法核对窗口状态。");
            if (restricted > 0) system.Add($"本次有 {restricted} 个进程未能核对路径，未按名称推定归属。");
            long clock = Environment.TickCount64;
            var inv = _inventory.Refresh(clock, groups.Values, notices);
            system.AddRange(inv.System);
            var data = _life.Update(groups, inv, clock, notices, focusedApp);
            return new(data,notices){SystemEvidence=system, ProcessSnapshotLimited=partial, WindowSnapshotLimited=windows == null};
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _gpu.Dispose();
            _cache.Clear();
        }
    }
}

internal sealed class Reading(Product product)
{
    internal Product Product { get; } = product;
    internal List<ProcessItem> Items { get; } = [];
    internal bool HasDelta;
    internal double Cpu;
    internal double? Gpu;
    internal long Memory,Read,Write;
}

internal sealed class Lifecycle
{
    private sealed class History
    {
        internal bool WasVisible, Active, Visible, PrimaryEnded;
        internal bool HadWindowProcess;
        internal long LastActive;
        internal readonly ActivityRecorder Trace = new();
        internal bool HeavyAlert, RestartAlert;
        internal readonly Queue<long> Restarts = [];
        internal readonly List<string> Records = [];
        internal required Product Product;
        internal void Remember(string message)
        {
            Records.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
            if (Records.Count > 4) Records.RemoveAt(4);
        }
    }
    private readonly Dictionary<string,History> _history = [];

    internal IReadOnlyList<AppSnapshot> Update(Dictionary<string,Reading> groups, Inventory evidence, long now,
        List<Observation> notices, string? focusedApp = null)
    {
        var frames = new List<AppSnapshot>();
        foreach (var group in groups.Values)
            if (!_history.ContainsKey(group.Product.Id))
                _history.Add(group.Product.Id, new History { Product = group.Product });
        foreach (var p in evidence.Profiles)
            _history.TryAdd(p.Id, new History { Product = p });
        var prune = new List<string>();
        foreach (var (id,h) in _history)
        {
            var group = groups.GetValueOrDefault(id);
            bool active = group is { Items.Count: > 0 };
            bool visible = active && group!.Items.Any(p=>p.HasWindow);
            bool primary = active && group!.Items.Any(p=>p.IsPrimary);
            var p = h.Product;
            bool tracked = id == focusedApp || h.WasVisible || id is AppIdentity.ClashId or AppIdentity.HeyboxId;
            string name = p.Name;

            void Log(string title, string detail, bool notify = false)
            {
                h.Remember(detail);
                notices.Add(new(id,title,detail,notify));
            }

            if (!active && h.Active)
            {
                if (tracked || h.HeavyAlert || h.RestartAlert)
                    Log($"{name} 已退出", "上次观察到的关联进程均已结束或不再可见。服务、驱动和其他组件另行核对。");
                h.PrimaryEnded = false;
                h.HadWindowProcess = false;
            }
            if (active && !h.Active)
            {
                if (h.LastActive > 0 && tracked && !visible && now - h.LastActive <= 300_000)
                {
                    h.Restarts.Enqueue(now);
                    while (h.Restarts.TryPeek(out var first) && now - first > 300_000) h.Restarts.Dequeue();
                    if (h.Restarts.Count >= 3 && !h.RestartAlert)
                    {
                        Log($"{name} 在后台反复启动", "五分钟内多次观察到应用重新启动，未发现主窗口。请核对更新程序和计划任务。", true);
                        h.RestartAlert = true;
                    }
                    else if (tracked) Log($"{name} 再次启动", "退出后又观察到同一应用的进程，启动原因尚未确认。");
                }
            }
            if (active && h.HadWindowProcess && !primary && !h.PrimaryEnded)
            {
                h.PrimaryEnded = true;
                Log($"{name} 仍有相关进程", "之前承载窗口的进程已结束，仍可看到关联进程。");
            }
            else if (active && h.Visible && !visible)
                Log($"{name} 窗口已关闭", "主窗口已不再可见，应用进程仍在运行，可能已收起到托盘。");

            if (visible)
            {
                h.WasVisible = true;
                h.PrimaryEnded = false;
                h.Restarts.Clear();
                h.RestartAlert = false;
            }
            if (active)
            {
                h.LastActive = now;
                if (primary) h.HadWindowProcess = true;
                if (h.Restarts.TryPeek(out var _first) && now - _first > 300_000)
                {
                    while (h.Restarts.TryPeek(out var first) && now - first > 300_000) h.Restarts.Dequeue();
                    if (h.Restarts.Count == 0) h.RestartAlert = false;
                }
            }
            var trace = h.Trace.Track(now,active ? group : null,visible);
            if (!visible && trace.SustainedResource is string reason)
            {
                if (!h.HeavyAlert)
                    Log($"{name} 持续占用资源", $"后台 {reason} 活动偏高已持续至少一分钟。可先核对下载、更新或计算任务。",true);
                h.HeavyAlert = true;
            }
            else h.HeavyAlert = false;
            h.Active = active;
            h.Visible = visible;

            if (!active && id != focusedApp && !evidence.Profiles.Any(a=>a.Id==id) &&
                now - h.LastActive > (tracked ? 900_000 : 300_000))
            {
                prune.Add(id);
                continue;
            }
            if (!active && !tracked && !evidence.Profiles.Any(a=>a.Id==id)) continue;
            string state = visible ? "窗口可见" : h.PrimaryEnded ? "主窗口进程已退出，仍有相关进程" :
                active ? h.WasVisible ? "窗口已收起，后台运行" : "后台运行" :
                h.LastActive > 0 ? "已退出" : "未见应用进程";
            var facts = new List<string>(h.Records);
            if (evidence.ByProduct.TryGetValue(id, out var found)) facts.AddRange(found);
            if (active)
            {
                facts.Add($"关联依据：{p.Source}。进程 {group!.Items.Count} 个。");
                if (group.Read + group.Write > 0) facts.Add("I/O 包含文件、网络与设备读写。");
            }
            frames.Add(new(id,name,state,visible,Math.Clamp(group?.Cpu ?? 0,0,100),group?.Memory ?? 0,
                group?.Items ?? [],facts)
                {WasVisible=h.WasVisible,Trace=trace,SeenRunning=h.LastActive>0,MainEnded=h.PrimaryEnded,Association=p.Source,
                Components=evidence.Components.TryGetValue(id,out var parts) ? parts.ToArray() : [],
                IOReadBytesPerSecond=group?.Read ?? 0,IOWriteBytesPerSecond=group?.Write ?? 0,GpuPercent=group?.Gpu});
        }
        foreach (var id in prune) _history.Remove(id);
        return frames;
    }
}
