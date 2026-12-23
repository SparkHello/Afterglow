using System.ComponentModel;
using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Afterglow.Shared;

/// <summary>Read-only subscriber. All I/O and SCM calls happen on a background task.</summary>
public sealed class TrafficClient : IDisposable
{
    private readonly string _pipeName;
    private readonly Action _ensureService;
    private readonly Func<SafePipeHandle,bool> _verifyServer;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<(int, long, bool), TrafficRow> _rows = new();
    private string _status = "未开启流量统计";
    private bool _started, _disposed, _available, _gap;
    private long _lastPacket;
    private NamedPipeClientStream? _pipe;

    public TrafficClient() : this(TrafficWire.PipeName, ServiceAccess.EnsureRunning, ServiceAccess.IsOurService) { }

    // Only used by the offline IPC tests. Production calls always use the SCM-verified endpoint.
    internal TrafficClient(string name, Action ensureService, Func<SafePipeHandle,bool> verifyServer)
    {
        _pipeName = name;
        _ensureService = ensureService;
        _verifyServer = verifyServer;
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            _started = true;
            _status = "正在连接流量服务";
            _ = Task.Run(() => ConnectAsync(_stop.Token));
        }
    }

    public TrafficFrame Drain()
    {
        lock (_gate)
        {
            bool expired = _available && Environment.TickCount64 - _lastPacket > 6500;
            var result = new TrafficFrame(expired ? "流量统计暂时中断" : _status,
                _available && !expired, !_available || _gap || expired, _rows.Values.ToArray());
            _rows.Clear();
            _gap = false;
            return result;
        }
    }

    internal void Push(TrafficFrame frame)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _gap |= frame.Incomplete || (_available && Environment.TickCount64 - _lastPacket > 6500);
            _status = frame.Status;
            _available = frame.Available;
            _lastPacket = Environment.TickCount64;
            foreach (var item in frame.Rows)
            {
                var key = (item.Pid, item.StartUtcTicks, item.IsRelay);
                if (_rows.TryGetValue(key, out var row))
                {
                    _rows[key] = row with { Sent = row.Sent + item.Sent, Received = row.Received + item.Received,
                        LoopbackSent = row.LoopbackSent + item.LoopbackSent };
                }
                else if (_rows.Count < TrafficWire.MaxRows) _rows.Add(key, item);
                else _gap = true;
            }
        }
    }

    private async Task ConnectAsync(CancellationToken token)
    {
        int retrySeconds = 2;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (token.IsCancellationRequested) return;
                    _ensureService();
                    using var pipe = new NamedPipeClientStream(".", _pipeName,
                        PipeDirection.In, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                    lock (_gate)
                    {
                        if (_disposed) return;
                        _pipe = pipe;
                    }
                    await pipe.ConnectAsync(6500, token).ConfigureAwait(false);
                    if (!_verifyServer(pipe.SafePipeHandle)) throw new UnauthorizedAccessException();
                    while (!token.IsCancellationRequested)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(6));
                        var frame = await TrafficWire.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
                        Push(frame);
                        if (!frame.Available) break;
                        retrySeconds = 2;
                    }
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    string message = error switch
                    {
                        Win32Exception { NativeErrorCode: 1060 } => "未安装流量监测服务",
                        Win32Exception { NativeErrorCode: 1058 } => "流量监测服务已禁用",
                        Win32Exception { NativeErrorCode: 5 } or UnauthorizedAccessException => "没有流量监测权限",
                        InvalidDataException => "流量服务版本不匹配",
                        _ => "流量服务连接中断，正在重试"
                    };
                    Push(TrafficFrame.Offline(message));
                    if (error is Win32Exception { NativeErrorCode: 1060 or 1058 or 5 }) retrySeconds = 60;
                }
                finally { lock (_gate) _pipe = null; }
                await Task.Delay(TimeSpan.FromSeconds(retrySeconds), token).ConfigureAwait(false);
                retrySeconds = Math.Min(60, retrySeconds * 2);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally { _stop.Dispose(); }
    }

    public void Dispose()
    {
        NamedPipeClientStream? pipe;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _available = false;
            _status = "已停止流量统计";
            pipe = _pipe;
        }
        _stop.Cancel();
        pipe?.Dispose();
        if (!_started) _stop.Dispose();
    }
}
