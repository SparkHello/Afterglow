using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Net.Http.Headers;
using Afterglow.Core;
namespace Afterglow.Rules;

public sealed record Settings
{
    public int Retention { get; set; } = 30;
    public int AlertMiB { get; set; } = 50;
    public bool Notify { get; set; } = true;
    public string Endpoint { get; set; } = "";
    public string Model { get; set; } = "";
    public string EncryptedToken { get; set; } = "";
    public string Token() => EncryptedToken == "" ? "" : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(EncryptedToken), null, DataProtectionScope.CurrentUser));
    public void SetKey(string key) => EncryptedToken = key == "" ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
    public void Write(string root)
    {
        var path = Path.Combine(root, "settings.json"); File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this)); File.Move(path + ".tmp", path, true);
    }
    public static Settings Read(string root)
    {
        var path = Path.Combine(root, "settings.json");
        if (!File.Exists(path)) return new();
        var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new Settings();
        s.Retention = Math.Clamp(s.Retention, 1, 365); s.AlertMiB = Math.Clamp(s.AlertMiB, 1, 4096); return s;
    }
}
public sealed record Rule(int Schema, int UploadMiB, int ActiveSeconds, bool OnlyAfterClose, string Suggestion)
{
    public const string Example = """{"schema":1,"uploadMiB":50,"activeSeconds":30,"onlyAfterClose":true,"suggestion":"check"}""";
    [JsonIgnore] public string Label => Suggestion switch { "close" => "建议请求退出", "limit" => "建议临时限制联网", _ => "建议核对传输任务" };
    public string Describe() => $"{(OnlyAfterClose ? "关窗后" : "后台运行时")}，每 2 分钟内发送至少 {UploadMiB} MiB 且活跃至少 {ActiveSeconds} 秒，{Label}。";
    public bool Matches(WindowSample s) => !s.Partial && (!OnlyAfterClose || s.AfterClose) && s.Sent >= (long)UploadMiB * 1048576 && s.ActiveSeconds >= ActiveSeconds;
    public static Rule Parse(string input)
    {
        if (input.Length > 4096) throw new FormatException("规则太长，请只提供一条 JSON 规则。");
        using var j = JsonDocument.Parse(input, new() { MaxDepth = 3 }); var d = j.RootElement;
        if (d.ValueKind != JsonValueKind.Object || d.EnumerateObject().Count() != 5 || new[] { "schema", "uploadMiB", "activeSeconds", "onlyAfterClose", "suggestion" }.Any(x => !d.TryGetProperty(x, out _))) throw new FormatException("规则字段不符。请按模板填写五个字段，不能包含命令、程序名或额外操作。");
        var r = new Rule(d.GetProperty("schema").GetInt32(), d.GetProperty("uploadMiB").GetInt32(), d.GetProperty("activeSeconds").GetInt32(),
                  d.GetProperty("onlyAfterClose").GetBoolean(), d.GetProperty("suggestion").GetString() ?? "");
        if (r.Schema != 1 || r.UploadMiB is < 1 or > 4096 || r.ActiveSeconds is < 3 or > 120 || r.Suggestion is not ("check" or "close" or "limit"))
            throw new FormatException("仅支持版本 1，发送量 1 至 4096 MiB，活跃时长 3 至 120 秒，建议为 check、close 或 limit。");
        return r;
    }
    public string Serialize() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);
    public static string Compare(IEnumerable<WindowSample> samples, string scope, Rule next)
    {
        int unknown = 0, more = 0, less = 0, matched = 0, n = 0;
        foreach (var s in samples)
        {
            if (s.Partial || s.Scope != scope || scope.Length == 0) { unknown++; continue; }
            n++; var hit = next.Matches(s); if (hit) matched++;
            if (s.Warned != hit) { if (hit) more++; else less++; }
        }
        return n == 0 ? $"没有可回放的完整样本。跳过 {unknown} 段，保存后请先观察效果。" :
        $"回放 {n} 段，符合条件 {matched} 段。比原条件多命中 {more} 段，少命中 {less} 段，跳过 {unknown} 段。实际通知会合并。";
    }
}
public static class Identity
{
    static readonly Dictionary<string, (DateTime changed, string digest)> Cache = new(StringComparer.OrdinalIgnoreCase);
    public static string Scope(AppSnapshot app)
    {
        var proc = app.Processes.FirstOrDefault(x => x.IsPrimary && !string.IsNullOrEmpty(x.Path)) ?? app.Processes.FirstOrDefault(x => x.HasWindow && !string.IsNullOrEmpty(x.Path)) ?? app.Processes.FirstOrDefault();
        if (proc == null || string.IsNullOrEmpty(proc.Path) || !Path.IsPathFullyQualified(proc.Path)) return "";
        try
        {
            var f = new FileInfo(proc.Path);
            if (!f.Exists || f.FullName.StartsWith(@"\\") || new DriveInfo(Path.GetPathRoot(f.FullName)!).DriveType != DriveType.Fixed) return "";
            lock (Cache)
            {
                if (Cache.TryGetValue(f.FullName, out var old) && old.changed == f.LastWriteTimeUtc) return old.digest;
                // Version binding for advisory thresholds. Never use this key to authorize an action.
                var stamp = string.Join('|', f.FullName.ToUpperInvariant(), f.Length, f.LastWriteTimeUtc.Ticks,
                    FileVersionInfo.GetVersionInfo(f.FullName).FileVersion);
                var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));
                Cache[f.FullName] = (f.LastWriteTimeUtc, tag); return tag;
            }
        }
        catch { return ""; }
    }
}
public static class Advisor
{
    public const string Prompt = "你为 Windows 应用拟一条只提醒的本地规则。以下为匿名后台统计，不能凭流量推断 P2P。只返回一行 JSON，不加 Markdown，严格按此模板：" + Rule.Example +
      "。schema 必须为 1。uploadMiB 为 1-4096 的整数，activeSeconds 为 3-120 秒的整数，onlyAfterClose 为布尔值，suggestion 只能为 check（核查任务）、close（建议正常退出）或 limit（建议限时断网）。每段最多 120 秒。不得生成脚本、程序标识或额外字段。样本不足时采用模板。";
    public static string Report(IEnumerable<WindowSample> samples, DateTime now)
    {
        var rows = samples.Take(40).Select(s => new { minutesAgo = Math.Max(0, (int)(now - s.At).TotalMinutes), sentKiB = s.Sent / 1024, activeSeconds = s.ActiveSeconds, afterClose = s.AfterClose, incomplete = s.Partial, originalMatch = s.Warned });
        return JsonSerializer.Serialize(new { task = Prompt, samples = rows }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true });
    }
    public static string EventReport(Notice n, DateTime now)
    {
        // Titles can include untrusted process names. Export fixed categories only.
        var category = n.Title switch
        {
            "窗口已关闭，上传仍在继续" => "关窗后仍在发送",
            "后台正在持续发送数据" => "持续后台发送",
            "关窗后长时间低速发送" or "后台长时间低速发送" => "长时间低速发送",
            "有大量上传，来源暂未确认" => "未归属的大量发送",
            "有长时间发送，来源暂未确认" => "未归属的长时间发送",
            "流量统计已中断" or "部分统计缺失" => "监测有缺口",
            "流量统计已连接" or "流量统计恢复" => "监测已连接或恢复",
            "尚未开启流量统计" => "流量统计未开启",
            "自启动项已恢复" or "登录启动项再次出现" => "登录启动项重现",
            "专属规则待复核" => "应用身份有变化",
            _ when n.Title.EndsWith("持续占用资源") => "持续高资源占用",
            _ when n.Title.EndsWith("在后台反复启动") => "反复启动",
            _ when n.Title.EndsWith("仍有相关进程") => "仍有相关进程",
            _ when n.Title.EndsWith("窗口已关闭") => "主窗口不可见",
            _ when n.Title.EndsWith("已退出") => "应用退出",
            _ => "其他状态变化"
        };
        var source = n.AppId switch
        {
            Engine.Relay => "代理转发",
            Engine.Unknown => "来源未确认",
            Engine.Coverage => "监测状态",
            "system" or "@startup" or "@limit" => "系统或操作记录",
            _ => "应用记录"
        };
        return JsonSerializer.Serialize(new
        {
            task = "请用简洁中文说明该单条 Windows 观察记录能确定和不能确定的内容、可手动核查的一步，以及如有必要如何改进提醒条件。仅提供建议，不推断 P2P，不猜测具体软件，不生成指令或脚本。信息不足时请明确说明。",
            category,
            source,
            minutesAgo = Math.Max(0, (int)(now - n.At).TotalMinutes),
            alert = n.Alert
        }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true });
    }
    public static Uri CheckEndpoint(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !(u.Scheme == "https" || u.Scheme == "http" && u.IsLoopback) || u.UserInfo != "" || u.Query != "" || u.Fragment != "" || u.IsUnc)
            throw new FormatException("填写完整的 HTTPS 对话接口地址，不能包含密钥或查询参数。本机服务可使用 http://127.0.0.1。");
        return u;
    }
    public static async Task<Rule> Analyze(Settings settings, string report, CancellationToken ct)
        => Rule.Parse(await Complete(settings, report, ct));
    public static async Task<string> Diagnose(Settings settings, Notice n, DateTime now, CancellationToken ct)
    {
        var text = (await Complete(settings, EventReport(n, now), ct)).Trim();
        if (text.Length == 0) throw new FormatException("未返回建议。");
        return text.Length <= 4096 ? text : text[..4096] + "…（已截短）";
    }
    static async Task<string> Complete(Settings settings, string report, CancellationToken ct)
    {
        var url = CheckEndpoint(settings.Endpoint);
        if (string.IsNullOrWhiteSpace(settings.Model)) throw new FormatException("先在设置中填写模型名。");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = !url.IsLoopback }) { Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = 131072 };
        var key = settings.Token();
        if (key.Length != 0) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var content = new StringContent(JsonSerializer.Serialize(new { model = settings.Model, messages = new[] { new { role = "user", content = report } } }), Encoding.UTF8, "application/json");
        using var reply = await http.PostAsync(url, content, ct);
        if (!reply.IsSuccessStatusCode) throw new InvalidOperationException("模型接口返回 HTTP " + (int)reply.StatusCode + "。请检查地址、凭据和模型。");
        using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(ct));
        return json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
    }
}
