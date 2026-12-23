using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Afterglow.Rules;

// No production credentials, app state or external network. Disable all ambient proxies in this test process.
HttpClient.DefaultProxy = new WebProxy();
bool slow = args.Contains("--full-timeout", StringComparer.Ordinal);
int passed = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException(label);
    Console.WriteLine($"OK {++passed}: {label}");
}
async Task<T> Expect<T>(Func<Task> action,string label) where T : Exception
{
    try { await action(); }
    catch(T error) { Check(true,label); return error; }
    throw new InvalidOperationException(label);
}
async Task SendRejected(Settings config, string report, string response, string what)
{
    using var local = new MockModel();
    var receive = local.ReplyAsync(200, response);
    await Expect<FormatException>(()=>Advisor.Analyze(config with { Endpoint=local.Uri },report,local.Token),what);
    await receive;
}
var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"))).FullName;
var when = new DateTime(2026,9,5,14,23,21,DateTimeKind.Local);
var s = new WindowSample(when.AddMinutes(-8), "sentinel-app-451", @"C:\Users\privateName\sample.exe 192.0.2.7",
    "demo-scope-993", 9876*1024L, 21, false, true, true);
var sample = new[] {s, s with { Partial=true, At=when.AddSeconds(-2) } };
var report = Advisor.Report(sample,when);
string fake = "fictional-" + Guid.NewGuid().ToString("N");
var next = new Rule(1,8,20,true,"limit");
string Wrap(string rule) => JsonSerializer.Serialize(new { choices = new[] { new { message = new { content=rule } } } });
try
{
    using(var parsed=JsonDocument.Parse(report))
    {
        var r=parsed.RootElement;
        Check(r.EnumerateObject().Select(p=>p.Name).ToHashSet().SetEquals(["samples","task"])
             && r.GetProperty("task").GetString()==Advisor.Prompt,"report contains only a fixed prompt and selected summaries");
        var row=r.GetProperty("samples")[0];
        Check(row.EnumerateObject().Select(p=>p.Name).ToHashSet().SetEquals(
            ["minutesAgo","sentKiB","activeSeconds","afterClose","incomplete","originalMatch"]),"per-sample field allowlist");
        Check(row.GetProperty("minutesAgo").GetInt32()==8 && row.GetProperty("sentKiB").GetInt64()==9876 &&
            row.GetProperty("activeSeconds").GetInt32()==21 && row.GetProperty("originalMatch").GetBoolean() &&
            row.GetProperty("afterClose").GetBoolean() && r.GetProperty("samples")[1].GetProperty("incomplete").GetBoolean(),
            "relative time, units, duration and known data gaps");
        Check(!new[]{s.Id,s.Scope,"privateName","192.0.2.7","sample.exe","2026-09-05",fake}.Any(report.Contains),
            "redaction of synthetic name, path, IP, app ID, scope, token and timestamp");
    }
    var config = new Settings { Model="fixture-中文-1" };
    var evt=new Notice(when.AddMinutes(-3),s.Id,s.Name,s.Name+" 持续占用资源",fake,true);
    var summary=Advisor.EventReport(evt,when);
    Check(!new[]{s.Id,"privateName","192.0.2.7","sample.exe",fake,"2026-09-05"}.Any(summary.Contains),"no raw title, app identity, detail or date in event report");
    using(var record=JsonDocument.Parse(summary)){
        var root=record.RootElement;
        Check(root.EnumerateObject().Count()==5&&root.GetProperty("minutesAgo").GetInt32()==3&&root.GetProperty("category").GetString()=="持续高资源占用","event allowlist and category");
    }
    using(var model=new MockModel()){
        var receiving=model.ReplyAsync(200,Wrap("先核对是否有正在运行的任务。"));
        var advice=await Advisor.Diagnose(config with {Endpoint=model.Uri},evt,when,model.Token);
        await receiving;
        Check(advice=="先核对是否有正在运行的任务。","plain text diagnosis through local endpoint");
    }
    config.SetKey(fake);
    config.Write(dir);
    string path=Path.Combine(dir,"settings.json");
    var settingsAfterReload=Settings.Read(dir);
    Check(!File.ReadAllText(path).Contains(fake) && !File.Exists(path+".tmp"),"saved credential is not plaintext");
    string decoded=Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(settingsAfterReload.EncryptedToken),null,DataProtectionScope.CurrentUser));
    Check(decoded==fake && settingsAfterReload.Token()==fake,"DPAPI current-user roundtrip with synthetic credential");
    using(var ledger=new Ledger(dir))
    {
        var original=Rule.Parse(Rule.Example);
        ledger.Apply(s.Id,s.Name,s.Scope,original);
        using(var local=new MockModel())
        {
            var request=local.ReplyAsync(200,Wrap(next.Serialize()));
            var draft=await Advisor.Analyze(settingsAfterReload with {Endpoint=local.Uri},report,local.Token);
            var http=await request;
            Check(http.RequestLine=="POST /v1/chat/completions HTTP/1.1" &&
                http.Headers["Content-Type"].StartsWith("application/json",StringComparison.OrdinalIgnoreCase),
                "POST to the expected Chat Completions path");
            Check(http.Headers["Authorization"]=="Bearer "+fake && !http.Headers.ContainsKey("Cookie") &&
                !http.Body.Contains(fake) && !http.Body.Contains(config.EncryptedToken),"no cookies or credentials in request body");
            using var body=JsonDocument.Parse(http.Body);
            var r=body.RootElement;
            var messages=r.GetProperty("messages");
            Check(r.GetProperty("model").GetString()==config.Model && messages.GetArrayLength()==1 &&
                messages[0].GetProperty("role").GetString()=="user" &&
                messages[0].GetProperty("content").GetString()==report,"exact UTF-8 report and model match the preview");
            Check(draft==next && Rule.Parse(draft.Serialize())==draft &&
                JsonDocument.Parse(draft.Serialize()).RootElement.EnumerateObject().Count()==5,
                "response becomes a round-trippable five-field rule");
            Check(ledger.Versions(s.Id).Single().Rule==original,"successful AI reply is only a draft");
        }
        using(var local=new MockModel())
        {
            var configWithoutKey=new Settings { Endpoint=local.Uri, Model="fixture" };
            var request=local.ReplyAsync(200,Wrap(next.Serialize()));
            await Advisor.Analyze(configWithoutKey,report,local.Token);
            Check(!(await request).Headers.ContainsKey("Authorization"),"optional local model needs no bearer header");
        }
        using(var destination=new MockModel())
        using(var local=new MockModel())
        {
            var request=local.ReplyAsync(307,"",destination.Uri);
            var error=await Expect<InvalidOperationException>(
                ()=>Advisor.Analyze(config with {Endpoint=local.Uri},report,local.Token),"HTTP 307 rejected");
            await request;
            Check(error.Message.Contains("307") && !destination.Accepted,"redirect target never contacted");
        }
        using(var local=new MockModel())
        {
            var request=local.ReplyAsync(401,"do-not-display-"+fake);
            var error=await Expect<InvalidOperationException>(
                ()=>Advisor.Analyze(config with {Endpoint=local.Uri},report,local.Token),"non-success status rejected");
            await request;
            Check(error.Message.Contains("401") && !error.Message.Contains(fake),"error omits private response body");
        }
        string bad=Rule.Example[..^1]+""","script":"forbidden"}""";
        await SendRejected(config,report,Wrap(bad),"AI extra field rejected");
        await Expect<FormatException>(()=>Task.FromResult(Rule.Parse(bad)),"file import enforces same field allowlist");
        await SendRejected(config,report,Wrap((next with { UploadMiB=0 }).Serialize()),"invalid range rejected");
        await SendRejected(config,report,Wrap((next with { Suggestion="startProgram" }).Serialize()),"unknown action rejected");
        using(var local=new MockModel())
        {
            var request=local.ReplyAsync(200,new string('X',132000));
            await Expect<HttpRequestException>(()=>Advisor.Analyze(config with {Endpoint=local.Uri},report,local.Token),
                "oversized service response rejected");
            try { await request; } catch(IOException) { /* the bounded client can close before the server finishes */ }
        }
        using(var local=new MockModel())
        using(var cancel=new CancellationTokenSource())
        {
            var request=local.HoldAsync();
            var pending=Advisor.Analyze(config with {Endpoint=local.Uri},report,cancel.Token);
            await request;
            cancel.CancelAfter(150);
            var timer=Stopwatch.StartNew();
            await Expect<OperationCanceledException>(()=>pending.WaitAsync(TimeSpan.FromSeconds(3)),
                "cancellation aborts a pending local response");
            Check(timer.Elapsed<TimeSpan.FromSeconds(3),"cancellation returns promptly");
        }
        if(slow)
        {
            using var local=new MockModel(60);
            var request=local.HoldAsync();
            var timer=Stopwatch.StartNew();
            var pending=Advisor.Analyze(config with {Endpoint=local.Uri},report,CancellationToken.None);
            await request;
            await Expect<OperationCanceledException>(()=>pending.WaitAsync(TimeSpan.FromSeconds(55)),
                "built-in HttpClient timeout reached");
            Check(timer.Elapsed.TotalSeconds is >40 and <55, "45-second boundary verified without external service");
        }
        Check(ledger.Versions(s.Id).Single().Rule==original,"failed or cancelled calls preserve saved rule");
        ledger.Apply(s.Id,s.Name,s.Scope,next);
        var history=ledger.Versions(s.Id);
        Check(history.Count==2 && history[0].Rule==next && history[1].Rule==original,"explicit acceptance adds a new revision");
        var previous=history[1];
        ledger.Apply(previous.Id,previous.Name,previous.Scope,previous.Rule,previous.Enabled);
        var restored=ledger.Versions(s.Id);
        Check(restored.Count==3 && restored[0].Rule==original && restored[0].Revision>history[0].Revision &&
              restored[1].Rule==next,"revert records the previous rule while retaining history");
    }
    using(var reopened=new Ledger(dir))
        Check(reopened.Versions(s.Id).First().Rule==Rule.Parse(Rule.Example),"reverted rule persists offline");
    config.SetKey("");config.Write(dir);
    Check(Settings.Read(dir).EncryptedToken=="" && !File.ReadAllText(path).Contains(settingsAfterReload.EncryptedToken),
        "removing the credential clears the current settings");
    Console.WriteLine($"{passed} checks passed. All API requests used IPv4 loopback.");
}
finally
{
    foreach(string name in new[]{"history.sqlite","history.sqlite-wal","history.sqlite-shm","history.sqlite-journal","settings.json.tmp","settings.json"})
        File.Delete(Path.Combine(dir,name));
    Directory.Delete(dir,false);
}

internal sealed record Request(string RequestLine,Dictionary<string,string> Headers,string Body);

/// <summary>Single request, HTTP/1.1, ephemeral IPv4 loopback socket. Never binds to an external interface.</summary>
internal sealed class MockModel : IDisposable
{
    private readonly TcpListener _server=new(IPAddress.Loopback,0);
    private readonly CancellationTokenSource _deadline;
    private TcpClient? _client;
    internal string Uri {get;}
    internal CancellationToken Token=>_deadline.Token;
    internal bool Accepted=>_client!=null || _server.Pending();
    internal MockModel(int timeout=6)
    {
        _deadline=new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        _server.Start(1);
        Uri=$"http://127.0.0.1:{((IPEndPoint)_server.LocalEndpoint).Port}/v1/chat/completions";
    }
    internal async Task<Request> HoldAsync()
    {
        _client=await _server.AcceptTcpClientAsync(Token);
        using var input=new MemoryStream();
        var stream=_client.GetStream();
        byte[] b=new byte[1];
        while(input.Length<8192)
        {
            await stream.ReadExactlyAsync(b,Token);
            input.WriteByte(b[0]);
            if(input.Length>=4 && input.GetBuffer().AsSpan((int)input.Length-4,4).SequenceEqual("\r\n\r\n"u8))break;
        }
        string[] lines=Encoding.ASCII.GetString(input.ToArray()).Split("\r\n",StringSplitOptions.RemoveEmptyEntries);
        var headers=lines.Skip(1).Select(s=>s.Split(':',2)).ToDictionary(a=>a[0],a=>a[1].Trim(),StringComparer.OrdinalIgnoreCase);
        if(!int.TryParse(headers["Content-Length"],out int len)||len<1||len>65536)throw new InvalidDataException("fixture frame");
        var body=new byte[len];
        await stream.ReadExactlyAsync(body,Token);
        return new Request(lines[0],headers,Encoding.UTF8.GetString(body));
    }
    internal async Task<Request> ReplyAsync(int status, string body, string? redirect=null)
    {
        var request=await HoldAsync();
        byte[] payload=Encoding.UTF8.GetBytes(body);
        var header=$"HTTP/1.1 {status} Fixture\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\n";
        if(redirect!=null)header+="Location: "+redirect+"\r\n";
        var stream=_client!.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header+"\r\n"),Token);
        await stream.WriteAsync(payload,Token);
        return request;
    }
    public void Dispose()
    {
        _deadline.Cancel();
        _client?.Dispose();
        _server.Stop();
        _deadline.Dispose();
    }
}
