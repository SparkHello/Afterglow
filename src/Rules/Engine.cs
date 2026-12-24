using Afterglow.Core;
using Afterglow.Shared;
namespace Afterglow.Rules;

public sealed record Snapshot(MonitorFrame Frame, TrafficFrame Traffic, IReadOnlyDictionary<string, Usage> Current,
    IReadOnlyList<Notice> Notices, IReadOnlyList<Notice> NewAlerts, DateTime Time)
{
    // The same live window used by the upload alert path. A field-study rule trial
    // evaluates this rather than recomputing bytes from a different data source.
    public IReadOnlyDictionary<string, WindowSample> RuleSamples { get; init; } = new Dictionary<string, WindowSample>();
}
public sealed class Engine(Ledger db, Settings config)
{
    public const string Relay = "@relay", Unknown = "@unknown", Coverage = "@coverage";
    sealed class SpanState(DateTime start, string name, string scope, bool closed)
    {
        public DateTime Start = start;
        public string Name = name, Scope = scope;
        public bool Closed = closed, Partial, Warned;
        public long Up;
        public int Active;
        public WindowSample Sample(string id) => new(Start, id, Name, Scope, Up, Active, Partial, Closed, Warned);
    }
    readonly Dictionary<string, SpanState> spans = new();
    readonly Dictionary<(string, long), Usage> pending = new();
    readonly List<WindowSample> completed = [];
    readonly Dictionary<string, DateTime> lastActive = new();
    readonly HashSet<string> ringing = new();
    readonly HashSet<string> mismatches = new();
    readonly List<Notice> notices = db.History(null, 120);
    Dictionary<string, SavedRule> rules = db.Versions().DistinctBy(x => x.Id).Where(x => x.Enabled).ToDictionary(x => x.Id);
    sealed class FlowWindow
    {
        readonly Queue<(DateTime at, long up, int seconds)> fast = new(), slow = new(), longWindow = new();
        public long FastBytes, SlowBytes, LongBytes;
        public int ActiveSeconds;
        public HashSet<(int,long)> Processes = [];
        public bool AfterClose;
        public bool Empty => slow.Count == 0;
        public bool Extended(DateTime at) => slow.Count >= 20 && (at - slow.Peek().at).TotalMinutes >= 5;
        public void Add(DateTime at, long up, int seconds)
        {
            fast.Enqueue((at,up,seconds)); slow.Enqueue((at,up,seconds)); longWindow.Enqueue((at,up,seconds));
            FastBytes += up; SlowBytes += up; LongBytes += up; ActiveSeconds += seconds;
        }
        public void Trim(DateTime now)
        {
            while (fast.TryPeek(out var first) && (now - first.at).TotalSeconds >= 120)
            { var old = fast.Dequeue(); FastBytes -= old.up; ActiveSeconds -= old.seconds; }
            while (slow.TryPeek(out var earlier) && (now - earlier.at).TotalMinutes >= 20) SlowBytes -= slow.Dequeue().up;
            while (longWindow.TryPeek(out var oldest) && (now - oldest.at).TotalMinutes >= 120) LongBytes -= longWindow.Dequeue().up;
        }
        // FlowWindow only receives meaningful samples (>= 1 KiB/s). Requiring both
        // a long span and many active minutes rejects a short burst carried by
        // heartbeats while still catching a sustained low-rate background transfer.
        public bool LongDrip(DateTime at, long threshold)
        {
            if (LongBytes < threshold || longWindow.Count < 20 || (at - longWindow.Peek().at).TotalMinutes < 60) return false;
            var minutes = new HashSet<long>();
            foreach (var entry in longWindow) minutes.Add(entry.at.Ticks / TimeSpan.TicksPerMinute);
            return minutes.Count >= 30;
        }
        public int LongSpanMinutes(DateTime at) => longWindow.Count == 0 ? 0 : (int)Math.Floor((at - longWindow.Peek().at).TotalMinutes);
        public int LongActiveMinutes()
        {
            var minutes = new HashSet<long>();
            foreach (var entry in longWindow) minutes.Add(entry.at.Ticks / TimeSpan.TicksPerMinute);
            return minutes.Count;
        }
    }
    readonly Dictionary<string, FlowWindow> tails = new();
    HashSet<string> foreground = [];
    DateTime lastWrite, lastPoll;
    bool? hadTraffic;
    bool hadGap;
    public void Reload() { lock (this) { rules = db.Versions().DistinctBy(x => x.Id).Where(x => x.Enabled).ToDictionary(x => x.Id); mismatches.Clear(); } }
    public void Clear() { lock (this) { pending.Clear(); completed.Clear(); notices.Clear(); tails.Clear(); spans.Clear(); ringing.Clear(); lastActive.Clear(); mismatches.Clear(); foreground.Clear(); hadGap = false; hadTraffic = null; db.Clear(); } }
    public void Record(Notice n)
    {
        lock (this) { db.Add(n); notices.Insert(0, n); if (notices.Count > 150) notices.RemoveAt(notices.Count - 1); }
    }
    void End(string id)
    {
        if (spans.Remove(id, out var span) && span.Up > 0) completed.Add(span.Sample(id));
    }
    public void Flush(bool ending = false)
    {
        lock (this)
        {
            if (ending) foreach (var id in spans.Keys.ToArray()) End(id);
            db.Save(pending.Values, completed); pending.Clear(); completed.Clear();
        }
    }
    public List<WindowSample> Recent(string id)
    {
        lock (this)
        {
            var list = db.Samples(id);
            list.InsertRange(0, completed.Where(s => s.Id == id).Reverse());
            if (spans.TryGetValue(id, out var current) && current.Up > 0) list.Insert(0, current.Sample(id));
            return list;
        }
    }
    public Snapshot Update(MonitorFrame frame, TrafficFrame traffic, DateTime now, bool expectedStop = false)
    {
        lock (this)
        {
            var map = frame.Apps.ToDictionary(a => a.Id);
            var fresh = new List<Notice>();
            var ruleSamples = new Dictionary<string, WindowSample>();
            void Add(string id, string name, string title, string info, bool alert, NoticeKind kind = NoticeKind.General)
            {
                var n = new Notice(now, id, name, title, info, alert) { Kind = kind };
                Record(n); if (alert) fresh.Add(n);
            }
            var elapsed = (now - lastPoll).TotalSeconds;
            var gap = (elapsed > 12 || elapsed <= 0) && lastPoll != default;
            var seconds = lastPoll == default ? 1 : (int)Math.Clamp(Math.Round(elapsed), 1, 6);
            lastPoll = now;
            if (gap) traffic = traffic with { Incomplete = true };
            if (hadTraffic != traffic.Available)
            {
                var lost = hadTraffic == true;
                Add(Coverage, "流量监测", lost ? (expectedStop ? "已结束流量统计" : "流量统计已中断") : traffic.Available ? "流量统计已连接" : "尚未开启流量统计", traffic.Status, lost && !expectedStop);
                hadTraffic = traffic.Available;
            }
            else if (traffic.Available && traffic.Incomplete != hadGap)
                Add(Coverage, "流量监测", traffic.Incomplete ? "部分统计缺失" : "流量统计恢复", traffic.Incomplete ? "这段时间的流量可能偏低。" : "此前缺口仍保留在历史中。", false);
            hadGap = traffic.Incomplete;
            foreach (var e in frame.Events)
                Add(e.AppId, map.GetValueOrDefault(e.AppId)?.Name ?? "系统变化", e.Title, e.Detail, e.Alert);
            var byPid = new Dictionary<(int, long), AppSnapshot>();
            foreach (var app in frame.Apps) foreach (var p in app.Processes) if (p.StartUtcTicks > 0) byPid[(p.Pid, p.StartUtcTicks)] = app;
            var current = new Dictionary<string, Usage>();
            bool partial = traffic.Incomplete || !traffic.Available || frame.ProcessSnapshotLimited || frame.WindowSnapshotLimited;
            void Accumulate(string id, string name, long up, long down, long local, bool bg, bool closed)
            {
                var v = current.GetValueOrDefault(id) ?? new Usage(now, id, name, 0, 0, 0, 0, 0, partial);
                current[id] = v with
                {
                    Sent = v.Sent + up,
                    Received = v.Received + down,
                    Local = v.Local + local,
                    Background = v.Background + (bg ? up : 0),
                    AfterClose = v.AfterClose + (closed ? up : 0)
                };
            }
            foreach (var row in traffic.Rows)
            {
                byPid.TryGetValue((row.Pid, row.StartUtcTicks), out var app);
                if (row.IsRelay || app?.Id == "app.clash.verge") Accumulate(Relay, "代理转发 · 单列", row.Sent, row.Received, row.LoopbackSent, false, false);
                else if (app == null) Accumulate(Unknown, "来源未确认", row.Sent, row.Received, row.LoopbackSent, false, false);
                else
                {
                    // A just-hidden window may still have pending traffic from its foreground interval.
                    bool background = !app.HasWindow && !foreground.Contains(app.Id) && !frame.WindowSnapshotLimited;
                    Accumulate(app.Id, app.Name, row.Sent, row.Received, row.LoopbackSent, background, background && app.WasVisible);
                }
            }
            foreground = frame.Apps.Where(x => x.HasWindow).Select(x => x.Id).ToHashSet();
            Accumulate(Coverage, "覆盖情况", 0, 0, 0, false, false);
            foreach (var x in current.Values)
            {
                var key = (x.Id, x.At.ToUniversalTime().Ticks / TimeSpan.TicksPerMinute);
                if (pending.TryGetValue(key, out var old))
                    pending[key] = x with { Sent = x.Sent + old.Sent, Received = x.Received + old.Received, Background = x.Background + old.Background, AfterClose = x.AfterClose + old.AfterClose, Local = x.Local + old.Local, Partial = x.Partial || old.Partial };
                else pending[key] = x;
            }
            foreach (var (id, flow) in tails.ToArray())
            {
                flow.Trim(now);
                var a = map.GetValueOrDefault(id);
                // End the alert and its counters together. Otherwise a small heartbeat
                // after the quiet interval can ring again on a previous burst.
                bool silent = lastActive.TryGetValue(id, out var at) && (now < at || (now - at).TotalSeconds > 45);
                bool reset = partial || silent || flow.Empty && !spans.ContainsKey(id) || (!id.StartsWith('@') &&
                    (a == null || a.Exited || a.HasWindow || a.WasVisible != flow.AfterClose ||
                    !a.Processes.Any(p => flow.Processes.Contains((p.Pid, p.StartUtcTicks)))));
                if (reset)
                {
                    if (partial && spans.TryGetValue(id, out var unfinished)) unfinished.Partial = true;
                    End(id); tails.Remove(id); ringing.Remove(id); lastActive.Remove(id);
                }
                else if (a != null) flow.Processes = a.Processes.Select(p => (p.Pid, p.StartUtcTicks)).ToHashSet();
            }
            foreach (var (id, s) in spans.ToArray())
                if ((now - s.Start).TotalSeconds >= 120 || now < s.Start) End(id);
            foreach (var x in current.Values)
            {
                bool special = x.Id == Unknown || x.Id == Relay;
                if (partial || (!special && x.Background == 0) || x.Sent == 0) continue;
                string id = x.Id;
                if (!tails.TryGetValue(id, out var tail))
                    tail = tails[id] = new() { AfterClose = x.AfterClose > 0,
                        Processes = special ? [] : map[id].Processes.Select(p => (p.Pid, p.StartUtcTicks)).ToHashSet() };
                if (!spans.TryGetValue(id, out var span))
                {
                    string tag = special ? "" : Identity.Scope(map[id]);
                    span = spans[id] = new(now, x.Name, tag, x.AfterClose > 0);
                }
                // Keep tiny sends in the bill. Do not extend a short burst with idle heartbeats.
                bool meaningful = x.Sent >= 1024L * seconds;
                span.Up += x.Sent;
                if (!meaningful) continue;
                lastActive[id] = now;
                span.Active = Math.Min(120, span.Active + seconds);
                var rule = new Rule(1, config.AlertMiB, 15, false, "check");
                bool custom = false;
                if (!special && rules.TryGetValue(id, out var saved))
                {
                    if (saved.Scope == span.Scope && span.Scope.Length > 0 && !partial && (!saved.Rule.OnlyAfterClose || span.Closed))
                    { custom = true; rule = saved.Rule; }
                    else if (saved.Scope != span.Scope && mismatches.Add(id))
                        Add(id, x.Name, "专属规则待复核", "应用版本或身份变化，已改用通用提醒。", false);
                }
                tail.Add(now, x.Sent, seconds);
                long threshold = config.AlertMiB * 1048576L;
                bool ruleHit = rule.Matches(span.Sample(id) with { Sent = tail.FastBytes, ActiveSeconds = Math.Min(120, tail.ActiveSeconds) });
                bool prolonged = !custom && tail.Extended(now) && tail.SlowBytes >= threshold;
                bool longSlow = !custom && tail.LongDrip(now, threshold);
                var hit = ruleHit || prolonged || longSlow;
                span.Warned |= hit;
                // Snapshot the exact data used above so a dry-run rule cannot see
                // different bytes, scope or completeness than the alert path.
                ruleSamples[id] = span.Sample(id) with
                {
                    At = now, Sent = tail.FastBytes, ActiveSeconds = Math.Min(120, tail.ActiveSeconds), Warned = hit
                };
                if (!hit || !ringing.Add(id)) continue;
                bool lowRateOnly = longSlow && !prolonged && !ruleHit;
                var title = special ? (lowRateOnly ? "有长时间发送，来源暂未确认" : "有大量上传，来源暂未确认") :
                    lowRateOnly ? (span.Closed ? "关窗后长时间低速发送" : "后台长时间低速发送") :
                    span.Closed ? "窗口收起后仍有持续发送" : "后台正在持续发送数据";
                var hint = special ? "请核对代理和正在使用的应用。不能确定具体发送方。" :
                   $"{(custom ? "专属规则" : "通用提醒")} · {rule.Label}。传输用途未知，仅凭发送量无法判断 P2P。";
                var detail = lowRateOnly
                    ? $" 过去 120 分钟累计发送 {tail.LongBytes / 1048576d:N1} MiB，跨度约 {tail.LongSpanMinutes(now)} 分钟，{tail.LongActiveMinutes()} 个活跃分钟。"
                    : prolonged ? " 最近持续发送。" : $" 近两分钟已发送 {tail.FastBytes / 1048576d:N1} MiB。";
                Add(id, x.Name, title, hint + detail, true, NoticeKind.Upload);
            }
            if (lastWrite.Date != now.Date) db.Purge(config.Retention);
            if ((now - lastWrite).TotalSeconds >= 30 || now < lastWrite) { Flush(); lastWrite = now; }
            return new(frame, traffic, current, notices.ToArray(), fresh, now) { RuleSamples = ruleSamples };
        }
    }
}
