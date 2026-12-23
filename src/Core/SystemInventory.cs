using Microsoft.Win32;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Afterglow.Core;

internal sealed class Inventory
{
    internal Dictionary<string,List<string>> ByProduct { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string,List<ComponentState>> Components { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal void Describe(string id, ComponentState item)
    {
        if (!Components.TryGetValue(id, out var list)) Components[id] = list = [];
        if (!list.Contains(item)) list.Add(item);
    }
    internal List<string> System { get; } = [];
    internal List<Product> Profiles { get; } = [];
    internal void Add(string id, string text)
    {
        if (!ByProduct.TryGetValue(id, out var list)) ByProduct[id] = list = [];
        if (list.Count < 18 && !list.Contains(text)) list.Add(text);
    }
}

/// <summary>Slow, separately timed system checks. Never modify services, registry, tasks or networking.</summary>
internal sealed class SystemInventory(AppIdentity products)
{
    private const string SystemKey = "system";
    private const string Heybox = AppIdentity.HeyboxId;
    private const string Clash = AppIdentity.ClashId;
    private const string RunPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string Approval = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    private const string ProxyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string FirewallPath = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
    private readonly Dictionary<string,string> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _serviceFile = new(StringComparer.OrdinalIgnoreCase);
    private Inventory _current = new();
    private long _next, _longNext, _installNext;
    private readonly InstallationChanges _installChanges = new();
    private bool _installStarted, _installComplete;
    private readonly List<(string Path,string Kind)> _references = [];
    private Task<JobResult>? _task;
    private JobResult? _lastJobs;
    private Dictionary<string, int> _firewall = [];
    private HashSet<string> _seenProfiles = [];
    private readonly HashSet<string> _hadStartup = [];
    private readonly HashSet<string> _disabledStartup = [];
    private readonly HashSet<string> _removedStartup = [];
    private bool _startupBaseline;
    private HashSet<string> _knownServices = new(StringComparer.OrdinalIgnoreCase);

    internal Inventory Refresh(long now, IEnumerable<Reading> groups, List<Observation> events)
    {
        var ids = groups.Select(g=>g.Product.Id).Where(id=>id is Heybox or Clash).ToHashSet();
        bool specialChange = !_seenProfiles.SetEquals(ids);
        _seenProfiles = ids;
        bool longDue = now >= _longNext;
        bool taskDone = _task is { IsCompleted: true };
        bool installDue = now >= _installNext;
        if (now < _next && !specialChange && !taskDone && !installDue) return _current;
        _next = now + 20_000;
        _current = new Inventory();
        _references.Clear();
        AppIdentity? fresh = null;
        if (installDue)
        {
            fresh = _installStarted ? new AppIdentity() : products;
            _installStarted = true;
            _installComplete = fresh.Complete;
            if (_installChanges.NeedsConfirmation) _serviceFile.Clear();
            if (fresh.Complete) products.RefreshFrom(fresh);
        }
        if (taskDone)
        {
            if (_task!.IsCompletedSuccessfully)
            {
                var jobs = _task.Result;
                if (jobs.Complete && _lastJobs is {Complete:true} &&
                    !jobs.Signatures.SetEquals(_lastJobs.Signatures))
                    events.Add(new(SystemKey, "计划任务发生变化", "可见的第三方任务发生了增删或状态变化，请在任务计划程序核对。", false));
                _lastJobs = jobs;
            }
            else { _ = _task.Exception; _lastJobs = null; }
            _task = null;
        }
        if (longDue)
        {
            _longNext = now + 180_000;
            _task ??= Task.Run(TaskInventory.Read);
            _serviceFile.Clear();
        }
        var active = groups.SelectMany(g => g.Items.Select(i=>(g.Product,i))).ToDictionary(v=>v.i.Pid);
        ReadSafe("服务和驱动", () => Services(active,events));
        ReadSafe("登录启动项", () => Startup(events));
        ReadSafe("网卡和默认路由", () => Network(events));
        ReadSafe("系统代理", () => Proxy(active,events));
        if (longDue || specialChange || installDue && _installChanges.NeedsConfirmation)
            ReadSafe("防火墙", () => Firewall(events));
        foreach (var (id,count) in _firewall)
        {
            _current.Add(id,$"可见且已启用的应用防火墙规则：{count} 条。");
            _current.Describe(id,new(ComponentKind.Firewall,"已启用的规则",count+" 条"));
        }
        if (_lastJobs is { } jobs2)
        {
            foreach (var pair in jobs2.Exes)
                if (products.Known(pair.Value) is { } product)
                {
                    _current.Add(product.Id,$"计划任务：{pair.Key}");
                    _current.Describe(product.Id,new(ComponentKind.Task,pair.Key,"已登记"));
                }
            _current.System.Add($"第三方计划任务：已检查 {jobs2.Signatures.Count} 项" +
                (jobs2.Complete ? "（仅当前账户可读范围）。" : "，部分任务无法读取。"));
        }
        else _current.System.Add(_task == null ? "计划任务状态未知。" : "正在核对第三方计划任务。");
        if (fresh != null)
        {
            _references.AddRange(active.Values.Select(v=>(v.i.Path,"运行中的进程")));
            _installChanges.Observe(fresh.Registrations,fresh.Complete,_references,events);
            _installNext = now + (_installChanges.NeedsConfirmation ? 20_000 : 60_000);
        }
        _current.System.Add(_installComplete
            ? $"本次运行内观察 {products.Registrations.Count} 条软件安装记录，仅覆盖可读的桌面软件登记。"
            : "安装记录读取不完整，暂停判断软件增删。");
        if (_current.ByProduct.ContainsKey(Heybox))
            _current.Profiles.Add(new(Heybox,"小黑盒加速器","","系统组件记录"));
        return _current;
    }

    private void ReadSafe(string item, Action read)
    {
        try { read(); }
        catch(Exception e) when (AppIdentity.Missing(e) || e is InvalidOperationException or NetworkInformationException or
            DllNotFoundException or EntryPointNotFoundException or FormatException)
        {
            _current.System.Add($"{item}读取不完整。");
        }
    }

    private void Record(string key,string value,string title,string detail,List<Observation> events,string app=SystemKey)
    {
        if (_last.TryGetValue(key,out var old) && old!=value) events.Add(new(app,title,detail,false));
        _last[key] = value;
    }

    private void Services(Dictionary<int,(Product Product,ProcessItem i)> active, List<Observation> events)
    {
        var list = InventoryNative.Services();
        if (list == null) { _current.System.Add("服务与驱动状态未知。"); return; }
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int numDrivers = 0, numServices = 0;
        foreach (var s in list)
        {
            known.Add(s.Name);
            if (s.State == 4)
            {
                if (s.Driver) numDrivers++; else numServices++;
            }
            string? app = null;
            if (s.Name.Equals("heyboxfilter2",StringComparison.OrdinalIgnoreCase) ||
                s.Name.Equals("heyboxfilter",StringComparison.OrdinalIgnoreCase) ||
                s.Name.Equals("heyboxpf",StringComparison.OrdinalIgnoreCase) ||
                s.Name.Equals("heyboxdrv",StringComparison.OrdinalIgnoreCase))
                app = Heybox;
            else if (s.Name.Equals("clash_verge_service",StringComparison.OrdinalIgnoreCase)) app = Clash;
            else if (s.Name.Equals("tap0901",StringComparison.OrdinalIgnoreCase))
                _current.System.Add($"通用 TAP 驱动 {s.Name}：{s.Status}，驱动状态不代表正在联网。");
            if (app == null && active.TryGetValue((int)s.Pid, out var match))
                app = match.Product.Id;
            if (app == null && !s.Driver)
            {
                if (!_serviceFile.TryGetValue(s.Name, out var path))
                {
                    try
                    {
                        using var key=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\"+s.Name);
                        path=AppIdentity.ExtractExe(key?.GetValue("ImagePath") as string);
                    }
                    catch (Exception e) when (AppIdentity.Missing(e)) { path = null; }
                    _serviceFile[s.Name]=path;
                }
                if (!string.IsNullOrEmpty(path))
                {
                    _references.Add((path,"服务"));
                    app = products.Known(path)?.Id;
                }
            }
            if (app != null)
            {
                _current.Add(app,$"{(s.Driver?"驱动":"服务")} {s.Name}：{s.Status}。");
                _current.Describe(app,new(s.Driver ? ComponentKind.Driver : ComponentKind.Service,s.Name,s.Status,s.State==4));
                if (s.Driver && s.State==4) _current.Add(app, "驱动已加载，当前是否处理流量未知。");
                Record("service:"+s.Name,s.State.ToString(),$"{(s.Driver?"驱动":"服务")}状态变化",
                    $"{s.Name} 当前{s.Status}。", events, app);
            }
        }
        if (_knownServices.Count != 0 && !_knownServices.SetEquals(known))
        {
            int added=known.Except(_knownServices,StringComparer.OrdinalIgnoreCase).Count();
            int gone=_knownServices.Except(known,StringComparer.OrdinalIgnoreCase).Count();
            events.Add(new(SystemKey,"可见服务或驱动列表变化",$"本次多看到 {added} 项，少看到 {gone} 项。权限变化也可能造成差异。",false));
        }
        _knownServices=known;
        _current.System.Add($"运行中的服务 {numServices} 项，驱动 {numDrivers} 项。仅统计当前可见范围。");
    }

    private void Startup(List<Observation> events)
    {
        var current = new HashSet<string>();
        int found = 0;
        foreach (var hive in new[]{RegistryHive.CurrentUser,RegistryHive.LocalMachine})
        foreach (var view in new[]{RegistryView.Registry64,RegistryView.Registry32})
        {
            if (hive == RegistryHive.CurrentUser && view == RegistryView.Registry32) continue;
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var entries = root.OpenSubKey(RunPath);
            if (entries == null) continue;
            using var main=RegistryKey.OpenBaseKey(hive,RegistryView.Registry64);
            using var approved = main.OpenSubKey(Approval+(view == RegistryView.Registry64 ? "Run":"Run32"));
            foreach (var name in entries.GetValueNames())
            {
                string path = AppIdentity.ExtractExe(entries.GetValue(name) as string);
                if (path.Length == 0) continue;
                _references.Add((path,"登录启动项"));
                found++;
                Product? product = products.Known(path);
                string id = product?.Id ?? SystemKey;
                var key = AppIdentity.Key($"{hive}/{view}/{name}/{path}");
                current.Add(key);
                bool disabled = approved?.GetValue(name) is byte[] {Length:>=4} status && status[0] is 3 or 7;
                if (disabled) _disabledStartup.Add(key);
                bool reenabled = !disabled && (_disabledStartup.Remove(key) | _removedStartup.Remove(key));
                if (_startupBaseline && (reenabled || !_hadStartup.Contains(key)))
                {
                    // The desktop layer separately checks user-disabled entries against its persistent
                    // backup. Don't alert on a manual restore or duplicate a verified reactivation.
                    bool report = reenabled && (hive != RegistryHive.CurrentUser || approved?.GetValue(name) is byte[]);
                    events.Add(new(id,reenabled ? "登录启动项再次出现" : "检测到新的登录启动项",
                        $"{product?.Name ?? name} 的登录启动项{(reenabled?"已恢复":"有变化")}，请核对是否符合预期。",report));
                }
                if (product != null)
                {
                    _current.Add(id, $"登录启动项 {name}：{(disabled?"已禁用":"存在")}。");
                    _current.Describe(id,new(ComponentKind.Startup,name,disabled?"已禁用":"已登记",!disabled));
                }
            }
        }
        foreach (var old in _hadStartup)
            if (!current.Contains(old)) _removedStartup.Add(old);
        _hadStartup.Clear();
        _hadStartup.UnionWith(current);
        _startupBaseline=true;
        _current.System.Add($"识别到 {found} 个有明确程序路径的 Run 启动项。");
    }

    private void Proxy(Dictionary<int,(Product Product,ProcessItem i)> active,List<Observation> events)
    {
        using var key=Registry.CurrentUser.OpenSubKey(ProxyPath);
        if (key is null) { _current.System.Add("无法读取当前用户代理设置。");return; }
        bool enabled=key.GetValue("ProxyEnable") is 1;
        string server=key.GetValue("ProxyServer") as string??"";
        string auto=key.GetValue("AutoConfigURL") as string??"";
        string msg = enabled ? "系统手动代理已启用。" : "系统手动代理未启用。";
        if (enabled && Regex.Match(server,@"^(?:127\.0\.0\.1|localhost):([0-9]{1,5})$", RegexOptions.IgnoreCase) is {Success:true} m &&
            int.TryParse(m.Groups[1].Value,out int port) && port>0 && port<=65535 &&
            InventoryNative.ProxyListener(port) is { } owner)
        {
            string? exe = active.GetValueOrDefault(owner).i?.Name;
            if (exe == null)
            {
                try { using var p=System.Diagnostics.Process.GetProcessById(owner); exe=p.ProcessName+".exe"; }
                catch(Exception e) when (AppIdentity.Missing(e) || e is InvalidOperationException) { }
            }
            if (exe != null)
            {
                msg = $"本机代理端口 {port} 的监听进程为 {exe}。";
                if (active.TryGetValue(owner,out var linked)) _current.Add(linked.Product.Id,msg);
                if (exe.Equals("verge-mihomo.exe",StringComparison.OrdinalIgnoreCase))
                {
                    _current.Add(Clash,msg);
                    if (_current.ByProduct.ContainsKey(Heybox)) _current.Add(Heybox,msg+"不能将代理流量算作小黑盒上传。");
                }
            }
        }
        if (auto.Length>0) msg+=" 已配置自动代理脚本。";
        _current.System.Add(msg);
        Record("proxy",AppIdentity.Key(enabled+"|"+server+"|"+auto),"系统代理设置发生变化",msg,events);
    }

    private void Network(List<Observation> events)
    {
        var routes=InventoryNative.Routes();
        List<string> defaults=[], dns=[], routesKey=[];
        var tap = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                bool up = nic.OperationalStatus==OperationalStatus.Up;
                // NDIS also exposes packet filters with the adapter name as a prefix.
                bool virtualTap=Regex.IsMatch(nic.Description,@"^TAP-Windows Adapter V\d+(?: #\d+)?$",RegexOptions.IgnoreCase);
                if (!up && !virtualTap) continue;
                var ip=nic.GetIPProperties();
                int index4=nic.Supports(NetworkInterfaceComponent.IPv4)?ip.GetIPv4Properties()?.Index??-1:-1;
                int index6=nic.Supports(NetworkInterfaceComponent.IPv6)?ip.GetIPv6Properties()?.Index??-1:-1;
                bool defaultRoute=false;
                if (routes!=null)
                    foreach (var route in routes)
                    {
                        if (route.Index!=(route.Family=="IPv4"?index4:index6)) continue;
                        defaults.Add($"{nic.Name} ({route.Family})");
                        routesKey.Add($"{nic.Id}:{route.Family}:{route.Index}:{route.Metric}:{route.Hop}");
                        defaultRoute=true;
                    }
                if (up && nic.NetworkInterfaceType!=NetworkInterfaceType.Loopback)
                    dns.Add(nic.Id+":"+string.Join(",",ip.DnsAddresses));
                if (virtualTap)
                {
                    string status=up?"已连接":nic.OperationalStatus==OperationalStatus.Down?"已断开":nic.OperationalStatus.ToString();
                    string msg = $"TAP 虚拟网卡「{nic.Name}」{status}"+(defaultRoute?"，有默认路由。":"。");
                    tap.Add(msg);
                    _current.System.Add(msg);
                    if (_current.ByProduct.ContainsKey(Heybox)) _current.Add(Heybox, msg+"通用网卡，归属需另行确认。");
                }
            }
            catch (NetworkInformationException) { _current.System.Add("部分网卡信息不可用。"); }
        }
        defaults.Sort(StringComparer.Ordinal); dns.Sort(StringComparer.Ordinal);tap.Sort(StringComparer.Ordinal);
        if (routes != null)
        {
            string text=defaults.Count>0 ? "默认路由接口："+string.Join("、",defaults)+"。" : "未见能够匹配的默认路由接口。";
            _current.System.Add(text);
            if (_current.ByProduct.ContainsKey(Heybox)) _current.Add(Heybox,text);
            routesKey.Sort(StringComparer.Ordinal);
            Record("routes",string.Join(';',routesKey),"默认路由发生变化",text,events);
        }
        else _current.System.Add("默认路由暂时无法核对。");
        Record("dns",AppIdentity.Key(string.Join(";",dns)),"DNS 或活动网卡发生变化","当前活动网卡或 DNS 地址与上次不同。",events);
        Record("tap",string.Join(";",tap),"TAP 虚拟网卡状态变化",tap.Count>0?string.Join(" ",tap):"当前未见 TAP 网卡。",events);
    }

    private void Firewall(List<Observation> events)
    {
        using var key=Registry.LocalMachine.OpenSubKey(FirewallPath);
        if (key==null) { _current.System.Add("应用防火墙规则暂时无法读取。");return; }
        var counts = new Dictionary<string,int>();
        foreach (string name in key.GetValueNames())
        {
            if (key.GetValue(name) is not string entry || !entry.Contains("|Active=TRUE|",StringComparison.OrdinalIgnoreCase)) continue;
            int start = entry.IndexOf("|App=", StringComparison.OrdinalIgnoreCase);
            int end = start>=0 ? entry.IndexOf('|',start + 5) : -1;
            if (end < 0) continue;
            string path=AppIdentity.ExtractExe(entry[(start+5)..end]);
            if (path.Length>0) _references.Add((path,"防火墙规则"));
            if (products.Known(path) is not { } p) continue;
            counts[p.Id]=counts.GetValueOrDefault(p.Id)+1;
        }
        foreach (var id in _firewall.Keys.Union(counts.Keys))
        {
            int count=counts.GetValueOrDefault(id);
            Record("firewall:"+id,count.ToString(),"应用防火墙规则数变化",$"可见且已启用的规则为 {count} 条。",events,id);
        }
        _firewall=counts;
    }
}
