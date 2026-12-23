using System.Net.WebSockets;
using Google.Protobuf;
using LiveTranslate.Core.Doubao;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Realtime;

internal sealed class DoubaoRealtimeClient(string key, string source, string target, DoubaoOptions? options = null) : IRealtimeClient
{
    private readonly DoubaoOptions _options = options ?? DoubaoOptions.Default;
    private readonly ClientWebSocket _socket = new();
    private readonly TaskCompletionSource<bool> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _receiver;
    private volatile RealtimeConnectionState _state;
    public string SessionId { get; } = Guid.NewGuid().ToString();
    public string NegotiatedModel => "豆包同传 2.0";
    public RealtimeConnectionState State => _state;
    public bool IsConnected => _state == RealtimeConnectionState.Ready && _socket.State == WebSocketState.Open;
    public event Action<RealtimeEvent>? EventReceived;
    public event Action<StatusChangedInfo>? StatusChanged;
    public event Action<ConnectionClosedInfo>? Closed;
    // 本模块仅请求文本。
    public event Action<byte[]>? TranslatedAudio { add { } remove { } }

    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _sourceIndex, _targetIndex;

    internal static string? Validate(string key, string source, string target)
    {
        if (string.IsNullOrWhiteSpace(key)) return "请先在设置中填写豆包语音 API Key。";
        return LanguageRules.Doubao.Supports(source, target) ? null
            : "豆包不支持该语言组合。自动识别和方言仅可译为中文或英语，中英互译须两端同时选择。";
    }

    private TranslateRequest Request(AstEvent type) => new()
    {
        Event = type,
        RequestMeta = new RequestMeta { SessionId = SessionId }
    };

    private ValueTask SendAsync(TranslateRequest request, CancellationToken token) =>
        _socket.SendAsync(request.ToByteArray().AsMemory(), WebSocketMessageType.Binary, true, token);

    public async Task ConnectAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        _state = RealtimeConnectionState.Connecting;
        _socket.Options.SetRequestHeader("X-Api-Key", key);
        _socket.Options.SetRequestHeader("X-Api-Resource-Id", _options.ResourceId);
        _socket.Options.CollectHttpResponseDetails = true;
        try
        {
            await OpenAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (WebSocketException ex) when ((int)_socket.HttpStatusCode is 401 or 403)
        {
            throw new InvalidOperationException($"豆包同传鉴权失败（{(int)_socket.HttpStatusCode}），请检查豆包语音 API Key 和同传 2.0 资源 {_options.ResourceId} 的授权。", ex);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("豆包同传连接超时", ex);
        }
    }

    private async Task OpenAsync(CancellationToken token)
    {
        await _socket.ConnectAsync(_options.Endpoint, token).ConfigureAwait(false);
        var start = Request(AstEvent.StartSession);
        start.SourceAudio = new SourceAudio { Format = "wav", Codec = "raw", Rate = 16000, Bits = 16, Channel = 1 };
        start.Request = new Parameters { Mode = "s2t", SourceLanguage = source, TargetLanguage = target, Corpus = _options.Corpus };
        await SendAsync(start, token).ConfigureAwait(false);
        _receiver = ReceiveAsync();
        await _started.Task.WaitAsync(token).ConfigureAwait(false);
    }

    // 原文和译文可能交错到达，分别按结束事件计数，共用同一句的字幕 ID。
    internal bool Process(TranslateResponse frame)
    {
        var original = $"{SessionId}-{_sourceIndex}";
        var translated = $"{SessionId}-{_targetIndex}";
        switch (frame.Event)
        {
            case AstEvent.SessionStarted:
                _state = RealtimeConnectionState.Ready;
                _started.TrySetResult();
                break;
            case AstEvent.SessionCanceled:
            case AstEvent.SessionFailed:
                throw new InvalidDataException($"豆包同传 {frame.ResponseMeta?.StatusCode} {frame.ResponseMeta?.Message}");
            case AstEvent.UsageResponse:
                if (frame.ResponseMeta?.Billing is { } billing)
                    EventReceived?.Invoke(DoubaoUsage.Parse(billing));
                break;
            case AstEvent.SessionFinished:
                return true;
            case AstEvent.SourceResponse:
                EventReceived?.Invoke(new TranscriptionDeltaEvent(original, "", frame.Text, null, null, true));
                break;
            case AstEvent.SourceEnd:
                EventReceived?.Invoke(new TranscriptionCompletedEvent(original, frame.Text, frame.DetectedLanguage));
                _sourceIndex++;
                break;
            case AstEvent.TargetStart:
                EventReceived?.Invoke(new TranslationItemCreatedEvent(translated, translated));
                break;
            case AstEvent.TargetResponse:
                EventReceived?.Invoke(new TranslationDeltaEvent(translated, translated, "", frame.Text, true));
                break;
            case AstEvent.TargetEnd:
                EventReceived?.Invoke(new TranslationDoneEvent(translated, translated, frame.Text));
                _targetIndex++;
                break;
        }
        return false;
    }

    public async Task SendAudioAsync(byte[] pcm, int length, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        // 停止采集时让当前帧发送完成，避免取消 WebSocket 导致尾包丢失。
        using var timeout = new CancellationTokenSource(1200);
        var request = Request(AstEvent.TaskRequest);
        request.SourceAudio = new SourceAudio { BinaryData = ByteString.CopyFrom(pcm, 0, length) };
        await SendAsync(request, timeout.Token).ConfigureAwait(false);
    }

    private async Task ReceiveAsync()
    {
        string? error = null;
        var final = false;
        try
        {
            var buffer = new byte[256 * 1024];
            while (!final)
            {
                var count = 0;
                ValueWebSocketReceiveResult part;
                do
                {
                    if (count == buffer.Length) throw new InvalidDataException("豆包返回帧过大");
                    part = await _socket.ReceiveAsync(buffer.AsMemory(count), CancellationToken.None).ConfigureAwait(false);
                    if (part.MessageType == WebSocketMessageType.Close) return;
                    count += part.Count;
                } while (!part.EndOfMessage);
                if (part.MessageType != WebSocketMessageType.Binary)
                    throw new InvalidDataException("豆包返回了非二进制消息");
                final = Process(TranslateResponse.Parser.ParseFrom(buffer, 0, count));
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            _state = RealtimeConnectionState.Closed;
            _started.TrySetException(new InvalidDataException(error ?? "豆包同传会话未启动"));
            Closed?.Invoke(new(_state, (int?)_socket.CloseStatus, error ?? _socket.CloseStatusDescription, final, error));
            _finished.TrySetResult(final);
        }
    }

    public async Task<bool> FinishAsync(CancellationToken token = default)
    {
        if (_finished.Task.IsCompleted) return await _finished.Task.ConfigureAwait(false);
        _state = RealtimeConnectionState.Finishing;
        StatusChanged?.Invoke(new(_state, "正在等待尾包"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(5000);
        try
        {
            await SendAsync(Request(AstEvent.FinishSession), timeout.Token).ConfigureAwait(false);
            return await _finished.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    public async Task CloseGracefullyAsync()
    {
        if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var timeout = new CancellationTokenSource(1000);
            try { await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _socket.Dispose();
        if (_receiver != null) await _receiver.ConfigureAwait(false);
    }
}
