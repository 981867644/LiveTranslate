using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Realtime;

public sealed class RealtimeClientOptions
{
    public required string ApiKey { get; init; }

    /// <summary>业务空间 ID，可留空（使用百炼通用域名）。</summary>
    public string? WorkspaceId { get; init; }

    /// <summary>用户填写的服务地址，可留空；填写时优先于业务空间与地域。</summary>
    public string BailianModel { get; init; } = string.Empty;
    public string? BaseUrl { get; init; }

    /// <summary>cn-beijing 或 ap-southeast-1。</summary>
    public string Region { get; init; } = "cn-beijing";


    public RealtimeSessionOptions Session { get; init; } = new();


}

/// <summary>服务端通过 error 事件返回的业务错误。</summary>
public sealed class RealtimeServerException : Exception
{
    public RealtimeServerException(ServerErrorEvent error) : base(Describe(error))
    {
        Error = error;
    }

    public ServerErrorEvent Error { get; }

    public string Code => Error.Code;

    private static string Describe(ServerErrorEvent error)
    {
        var text = string.IsNullOrEmpty(error.Code) ? error.Message : $"{error.Message}（{error.Code}）";
        return string.IsNullOrEmpty(error.Param) ? text : $"{text} [参数：{error.Param}]";
    }
}

public enum RealtimeConnectionState
{
    Disconnected,
    Connecting,
    Configuring,
    Ready,
    Finishing,
    Closed,
}

public sealed record ConnectionClosedInfo(RealtimeConnectionState State, int? CloseStatus, string? CloseDescription, bool Clean, string? Error);

public sealed record StatusChangedInfo(RealtimeConnectionState State, string Detail);

/// <summary>
/// 百炼 Qwen-LiveTranslate-Realtime WebSocket 客户端。
/// 负责鉴权握手、session.update 配置确认、音频上行、事件接收与收尾（session.finish → session.finished）。
/// </summary>
public sealed class BailianRealtimeClient : IAsyncDisposable
{
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private const int HandshakeTimeoutMs = 15000;
    private const int SessionTimeoutMs = 15000;
    private const int FinishTimeoutMs = 6000;

    private readonly RealtimeClientOptions _options;
    private ClientWebSocket? _socket;
    private Task? _receiveTask;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly TaskCompletionSource _sessionCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _sessionUpdated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile RealtimeConnectionState _state = RealtimeConnectionState.Disconnected;
    private int _disposed;
    private int _finishRequested;
    private int _closeReported;

    public BailianRealtimeClient(RealtimeClientOptions options)
    {
        _options = options;
    }

    public string? SessionId { get; private set; }

    public string? NegotiatedModel { get; private set; }

    public RealtimeConnectionState State => _state;

    public bool IsConnected => _socket?.State == WebSocketState.Open;

    /// <summary>增量与结果事件回调（在接收线程上触发，订阅方需自行切换到界面线程）。</summary>
    public event Action<RealtimeEvent>? EventReceived;

    /// <summary>连接状态变化。</summary>
    public event Action<StatusChangedInfo>? StatusChanged;

    /// <summary>连接最终关闭（意外断开或正常退出均只触发一次）。</summary>
    public event Action<ConnectionClosedInfo>? Closed;

    /// <summary>译音分片（PCM 24 kHz 单声道 16 位），仅在请求了音频输出时触发，在接收线程上回调。</summary>
    public event Action<byte[]>? TranslatedAudio;

    /// <summary>
    /// 建立连接并完成会话配置：握手 → 等待 session.created → 发送 session.update → 等待 session.updated。
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var endpoint = RealtimeProtocol.BuildEndpoint(_options.Region, _options.WorkspaceId, _options.BaseUrl, _options.BailianModel);
        SetState(RealtimeConnectionState.Connecting, endpoint.Host);

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + _options.ApiKey);
        socket.Options.SetRequestHeader("User-Agent", "LiveTranslate/1.0");
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        _socket = socket;

        try
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeCts.CancelAfter(HandshakeTimeoutMs);
            await socket.ConnectAsync(endpoint, handshakeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RealtimeConnectionException("连接百炼服务超时，请检查网络或代理设置。", null);
        }
        catch (WebSocketException ex)
        {
            throw new RealtimeConnectionException(DescribeHandshakeError(ex), ex);
        }

        _receiveTask = Task.Run(ReceiveLoopAsync, CancellationToken.None);
        SetState(RealtimeConnectionState.Configuring, "等待会话创建");

        try
        {
            await WaitStageAsync(_sessionCreated.Task, cancellationToken).ConfigureAwait(false);
            SetState(RealtimeConnectionState.Configuring, "发送会话配置");

            var update = RealtimeProtocol.BuildSessionUpdate(_options.Session);
            await SendJsonAsync(update, cancellationToken).ConfigureAwait(false);

            await WaitStageAsync(_sessionUpdated.Task, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await AbortAsync().ConfigureAwait(false);
            throw;
        }

        SetState(RealtimeConnectionState.Ready, "会话就绪");
    }

    /// <summary>发送 100 ms 的 16 kHz 单声道 16 位 PCM 音频分片。</summary>
    public Task SendAudioAsync(byte[] pcm16kMono, int length, CancellationToken cancellationToken = default)
    {
        var base64 = Convert.ToBase64String(pcm16kMono, 0, length);
        return SendJsonAsync(RealtimeProtocol.BuildAppendAudio(base64), cancellationToken);
    }

    public Task SendCommitAsync(CancellationToken cancellationToken = default)
        => SendJsonAsync(RealtimeProtocol.BuildCommit(), cancellationToken);

    public Task SendClearAsync(CancellationToken cancellationToken = default)
        => SendJsonAsync(RealtimeProtocol.BuildClear(), cancellationToken);

    /// <summary>
    /// 通知服务端音频发送完毕（session.finish），随后等待 session.finished。
    /// 返回 true 表示收到 session.finished，false 表示超时或连接已断开。
    /// </summary>
    public async Task<bool> FinishAsync(CancellationToken cancellationToken = default)
    {
        if (_socket == null || _socket.State != WebSocketState.Open)
        {
            return false;
        }

        if (Interlocked.Exchange(ref _finishRequested, 1) == 1)
        {
            return await WaitFinishedAsync(FinishTimeoutMs, cancellationToken).ConfigureAwait(false);
        }

        SetState(RealtimeConnectionState.Finishing, "等待尾包结果");
        try
        {
            await SendJsonAsync(RealtimeProtocol.BuildFinish(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return false;
        }

        return await WaitFinishedAsync(FinishTimeoutMs, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>正常关闭：发送 session.finish 并尽力等待收尾，超时后直接断开。</summary>
    public async Task CloseGracefullyAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed != 0)
        {
            return;
        }

        try
        {
            if (_socket is { State: WebSocketState.Open })
            {
                await FinishAsync(cancellationToken).ConfigureAwait(false);
                await CloseSocketAsync(WebSocketCloseStatus.NormalClosure, "client closing").ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 收尾失败不影响退出。
        }
    }

    /// <summary>立即中止连接（停止后不再关心尾包结果时使用）。</summary>
    public async Task AbortAsync()
    {
        try
        {
            _socket?.Abort();
        }
        catch (Exception)
        {
            // 忽略。
        }

        if (_receiveTask != null)
        {
            try
            {
                await Task.WhenAny(_receiveTask, Task.Delay(1000)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 忽略。
            }
        }

        ReportClosed(new ConnectionClosedInfo(RealtimeConnectionState.Closed, null, null, false, null));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        try
        {
            if (_socket is { State: WebSocketState.Open })
            {
                await FinishAsync(CancellationToken.None).ConfigureAwait(false);
                await CloseSocketAsync(WebSocketCloseStatus.NormalClosure, "client closing").ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 忽略。
        }

        _socket?.Dispose();
        _sendLock.Dispose();
    }

    private async Task<bool> WaitFinishedAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(_finished.Task, Task.Delay(timeoutMs, cancellationToken)).ConfigureAwait(false);
        return completed == _finished.Task;
    }

    private static async Task WaitStageAsync(Task stage, CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(stage, Task.Delay(SessionTimeoutMs, cancellationToken)).ConfigureAwait(false);
        if (completed != stage)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new RealtimeConnectionException("服务端未在预期时间内确认会话，请稍后重试。", null);
        }

        await stage.ConfigureAwait(false);
    }

    private async Task SendJsonAsync(JsonObject payload, CancellationToken cancellationToken)
    {
        var socket = _socket;
        if (socket == null || socket.State != WebSocketState.Open)
        {
            throw new RealtimeConnectionException("连接已断开。", null);
        }

        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var socket = _socket!;
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream(32 * 1024);
        ConnectionClosedInfo? closedInfo = null;

        try
        {
            while (true)
            {
                message.SetLength(0);
                var closeFrame = false;

                while (true)
                {
                    var result = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        closeFrame = true;
                        break;
                    }

                    if (result.Count > 0)
                    {
                        if (message.Length + result.Count > MaxMessageBytes)
                        {
                            throw new InvalidOperationException("服务端消息过大，已断开会话。");
                        }
                        message.Write(buffer, 0, result.Count);
                    }

                    if (result.EndOfMessage)
                    {
                        break;
                    }
                }

                if (closeFrame)
                {
                    var status = (int?)socket.CloseStatus;
                    var description = socket.CloseStatusDescription;
                    closedInfo = new ConnectionClosedInfo(
                        _state,
                        status,
                        description,
                        status == (int)WebSocketCloseStatus.NormalClosure || status == (int)WebSocketCloseStatus.EndpointUnavailable,
                        null);

                    try
                    {
                        if (socket.State == WebSocketState.CloseReceived)
                        {
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ack", CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (Exception)
                    {
                        // 忽略。
                    }
                    break;
                }

                if (message.Length == 0)
                {
                    continue;
                }

                DispatchMessage(message.GetBuffer().AsSpan(0, (int)message.Length));
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            closedInfo = new ConnectionClosedInfo(_state, null, null, false, ex.Message);
        }

        var finalInfo = closedInfo ?? new ConnectionClosedInfo(_state, null, null, true, null);
        _sessionCreated.TrySetException(CreateStageFailure(finalInfo));
        _sessionUpdated.TrySetException(CreateStageFailure(finalInfo));
        _finished.TrySetResult();

        if (_state == RealtimeConnectionState.Ready || _state == RealtimeConnectionState.Configuring || _state == RealtimeConnectionState.Finishing)
        {
            SetState(RealtimeConnectionState.Closed, finalInfo.CloseDescription ?? finalInfo.Error ?? "连接已关闭");
        }

        ReportClosed(finalInfo);
    }

    private Exception CreateStageFailure(ConnectionClosedInfo info)
    {
        if (info.Error != null)
        {
            return new RealtimeConnectionException("连接中断：" + info.Error, null);
        }
        if (info.CloseStatus is { } status && status != (int)WebSocketCloseStatus.NormalClosure)
        {
            var desc = string.IsNullOrWhiteSpace(info.CloseDescription) ? "未提供原因" : info.CloseDescription;
            return new RealtimeConnectionException($"服务端关闭了连接（{status}）：{desc}", null);
        }
        return new RealtimeConnectionException("连接已被关闭。", null);
    }

    private void DispatchMessage(ReadOnlySpan<byte> utf8Json)
    {
        // 译音分片数据量较大且无需聚合，单独快速处理，避免构造完整事件对象。
        if (utf8Json.Length > 64 && utf8Json.IndexOf("\"response.audio.delta\""u8) >= 0)
        {
            try
            {
                using var document = JsonDocument.Parse(utf8Json.ToArray());
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("type", out var typeElement)
                    && typeElement.GetString() == "response.audio.delta"
                    && root.TryGetProperty("delta", out var deltaElement)
                    && deltaElement.ValueKind == JsonValueKind.String)
                {
                    var payload = Convert.FromBase64String(deltaElement.GetString() ?? string.Empty);
                    if (payload.Length > 0)
                    {
                        TranslatedAudio?.Invoke(payload);
                    }
                }
            }
            catch (Exception)
            {
                // 非法译音分片忽略，不影响字幕主流程。
            }
            return;
        }

        var evt = RealtimeEventParser.Parse(utf8Json);
        if (evt == null)
        {
            return;
        }

        switch (evt)
        {
            case SessionCreatedEvent created:
                SessionId = created.SessionId;
                NegotiatedModel = created.Model ?? _options.BailianModel;
                _sessionCreated.TrySetResult();
                break;

            case SessionUpdatedEvent updated:
                if (!string.IsNullOrEmpty(updated.SessionId))
                {
                    SessionId = updated.SessionId;
                }
                NegotiatedModel = updated.Model ?? NegotiatedModel;
                _sessionUpdated.TrySetResult();
                break;

            case SessionFinishedEvent:
                _finished.TrySetResult();
                break;

            case ServerErrorEvent error:
                // 配置阶段出错意味着会话无法按预期启动，让 ConnectAsync 抛出带服务端信息的异常。
                if (_state == RealtimeConnectionState.Connecting || _state == RealtimeConnectionState.Configuring)
                {
                    var exception = new RealtimeServerException(error);
                    _sessionCreated.TrySetException(exception);
                    _sessionUpdated.TrySetException(exception);
                }
                break;
        }

        EventReceived?.Invoke(evt);
    }

    private async Task CloseSocketAsync(WebSocketCloseStatus status, string description)
    {
        var socket = _socket;
        if (socket == null || socket.State != WebSocketState.Open)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(2000);
            await socket.CloseOutputAsync(status, description, cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 忽略。
        }

        if (_receiveTask != null)
        {
            await Task.WhenAny(_receiveTask, Task.Delay(1500)).ConfigureAwait(false);
        }
    }

    private void SetState(RealtimeConnectionState state, string detail)
    {
        _state = state;
        StatusChanged?.Invoke(new StatusChangedInfo(state, detail));
    }

    private void ReportClosed(ConnectionClosedInfo info)
    {
        if (Interlocked.Exchange(ref _closeReported, 1) == 1)
        {
            return;
        }

        // 交给线程池触发，避免订阅者在持锁回调中调用本类方法造成死锁。
        var handlers = Closed;
        if (handlers != null)
        {
            Task.Run(() =>
            {
                try
                {
                    handlers(info);
                }
                catch (Exception)
                {
                    // 订阅者异常不影响接收线程。
                }
            });
        }
    }

    private string DescribeHandshakeError(WebSocketException ex)
    {
        var status = TryGetHttpStatus(ex);
        var workspaceHint = string.IsNullOrWhiteSpace(_options.WorkspaceId)
            ? "请确认 API Key 所属地域（北京 / 新加坡）与业务空间。"
            : $"请确认 API Key 与业务空间 {_options.WorkspaceId}、地域一致。";

        return status switch
        {
            401 => "鉴权失败（HTTP 401）：API Key 无效或已过期，请到阿里云百炼控制台检查。",
            403 => "无权访问（HTTP 403）：API Key 没有该业务空间或模型的调用权限。",
            404 => "接口或模型不存在（HTTP 404）：请检查业务空间 ID、地域与模型名称。",
            429 => "请求过于频繁（HTTP 429）：请稍后再试。",
            >= 500 => $"服务端暂时不可用（HTTP {status}），请稍后重试。",
            _ => $"无法连接到百炼实时服务（{ex.WebSocketErrorCode}）。{workspaceHint}",
        };
    }

    private static int? TryGetHttpStatus(Exception ex)
    {
        for (var current = ex.InnerException; current != null; current = current.InnerException)
        {
            if (current is System.Net.Http.HttpRequestException http && http.StatusCode is { } code)
            {
                return (int)code;
            }
        }
        return null;
    }
}

public sealed class RealtimeConnectionException : Exception
{
    public RealtimeConnectionException(string message, Exception? inner) : base(message, inner) { }
}
