using System.Net.WebSockets;
using System.Text.Json;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Realtime;

public sealed class TencentRealtimeClient(TencentOptions options) : IRealtimeClient
{
    private readonly ClientWebSocket _socket = new();
    private readonly TaskCompletionSource<bool> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _receiver;
    private volatile RealtimeConnectionState _state;
    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public string NegotiatedModel => "腾讯 TRTC";
    public RealtimeConnectionState State => _state;
    public bool IsConnected => _state == RealtimeConnectionState.Ready && _socket.State == WebSocketState.Open;
    public event Action<RealtimeEvent>? EventReceived;
    public event Action<StatusChangedInfo>? StatusChanged;
    public event Action<ConnectionClosedInfo>? Closed;
    // 本模块仅请求文本。
    public event Action<byte[]>? TranslatedAudio { add { } remove { } }

    public async Task ConnectAsync(CancellationToken token = default)
    {
        var start = TencentProtocol.Start(options, SessionId);
        _state = RealtimeConnectionState.Connecting;
        // 按腾讯客服建议测试翻译入口，握手成功不代表服务端采用了该引擎。
        var uri = new Uri($"wss://realtime.cloud-rtc.com/v2/realtime/translate?voice_id={SessionId}&engine_model_type=bigmodel");
        await _socket.ConnectAsync(uri, token).ConfigureAwait(false);
        await _socket.SendAsync(start.AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        _state = RealtimeConnectionState.Ready;
        _receiver = ReceiveAsync();
    }

    public async Task SendAudioAsync(byte[] pcm, int length, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        // 停止采集时让当前帧发送完成，避免取消 WebSocket 导致尾包丢失。
        using var timeout = new CancellationTokenSource(1200);
        await _socket.SendAsync(pcm.AsMemory(0, length), WebSocketMessageType.Binary, true, timeout.Token).ConfigureAwait(false);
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
                    if (count == buffer.Length) throw new InvalidDataException("腾讯云返回帧过大");
                    part = await _socket.ReceiveAsync(buffer.AsMemory(count), CancellationToken.None).ConfigureAwait(false);
                    if (part.MessageType == WebSocketMessageType.Close) return;
                    count += part.Count;
                } while (!part.EndOfMessage);
                if (part.MessageType != WebSocketMessageType.Text) continue;
                using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
                final = TencentProtocol.Process(json.RootElement, evt => EventReceived?.Invoke(evt));
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            _state = RealtimeConnectionState.Closed;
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
            await _socket.SendAsync("{\"type\":\"end\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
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
