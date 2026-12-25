using System.Text;
using System.Net;
using System.Net.WebSockets;
using NAudio.Wave;

namespace LiveTranslate.Core.Audio;

/// <summary>One local connection from the LiveTranslate Chrome extension per selection.</summary>
internal sealed class ChromeTabSource : IAudioSource
{
    private const string Endpoint = "http://127.0.0.1:49372/livetranslate/";
    // Stable unpacked extension ID derived from the public key in manifest.json.
    internal const string ExtensionOrigin = "chrome-extension://hboliidldgnimdfffgefbkdelhjehdcj";
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _sendAudio = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _ended;
    private volatile int _previewLevel;
    internal double PreviewLevel => _previewLevel / 32768.0;
    private Task? _worker;

    public string DisplayName { get; private set; } = "Chrome 标签页";
    public WaveFormat Format { get; } = new(16000, 16, 1);
    public int Channels => Format.Channels;
    public event Action<byte[]>? DataAvailable;
    public event Action<Exception>? CaptureStopped;
    internal bool IsReady => _ready.Task.IsCompletedSuccessfully && !_ended;
    internal bool ShareEnded { get; private set; }

    internal static async Task ListenAsync(Action<ChromeTabSource> select, CancellationToken token)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add(Endpoint);
        listener.Start();
        while (!token.IsCancellationRequested)
        {
            WebSocket socket;
            try { socket = await AcceptAsync(listener, token); }
            catch (WebSocketException) { continue; }
            var tab = new ChromeTabSource();
            tab._worker = tab.RunAsync(socket);
            try { await tab._ready.Task.WaitAsync(token); }
            catch (AudioDeviceUnavailableException) { tab.Dispose(); continue; }
            catch { tab.Dispose(); throw; }
            if (token.IsCancellationRequested || !tab.IsReady) tab.Dispose();
            else select(tab);
        }
    }

    public void Start()
    {
        if (!IsReady) throw new AudioDeviceUnavailableException("请先在 Chrome 中选择标签页并分享音频。");
        _sendAudio.TrySetResult();
    }

    public void Stop()
    {
        _ended = true;
        _stop.Cancel();
    }

    public void Dispose()
    {
        Stop();
        _worker?.GetAwaiter().GetResult();
        _stop.Dispose();
    }

    private async Task RunAsync(WebSocket connection)
    {
        try
        {
            using var socket = connection;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var abort = timeout.Token.Register(socket.Abort);
            var packet = new byte[1280];
            var hello = await socket.ReceiveAsync(packet.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            CheckClosed(hello);
            if (hello.MessageType != WebSocketMessageType.Text || !hello.EndOfMessage ||
                !packet.AsSpan(0, hello.Count).StartsWith("ready:"u8))
                throw new AudioDeviceUnavailableException("Chrome 标签页未确认共享，请重新选择。");

            var title = Encoding.UTF8.GetString(packet, 6, hello.Count - 6).Trim();
            if (title.Length > 0) DisplayName = title;

            // Watch for cancellation/closure while the user is still configuring the session.
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            await socket.SendAsync("meter"u8.ToArray(), WebSocketMessageType.Text, true, _stop.Token).ConfigureAwait(false);
            _ready.TrySetResult();
            var first = socket.ReceiveAsync(packet.AsMemory(), CancellationToken.None).AsTask();
            while (!_sendAudio.Task.IsCompleted && await Task.WhenAny(first, _sendAudio.Task).ConfigureAwait(false) == first)
            {
                var preview = await first.ConfigureAwait(false);
                CheckClosed(preview);
                if (!ReadLevel(preview, packet))
                    throw new AudioDeviceUnavailableException("Chrome 在开始翻译前发送了意外数据。");
                first = socket.ReceiveAsync(packet.AsMemory(), CancellationToken.None).AsTask();
            }
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await socket.SendAsync("start"u8.ToArray(), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
            // pcm.js batches 640 mono PCM16 samples per WebSocket message.
            var offset = 0;
            var part = await first.ConfigureAwait(false);
            // 开始指令发出时，最后的电平消息可能仍在传输中。
            while (ReadLevel(part, packet))
                part = await socket.ReceiveAsync(packet.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            while (true)
            {
                CheckClosed(part);
                offset += part.Count;
                if (part.MessageType != WebSocketMessageType.Binary || part.EndOfMessage != (offset == packet.Length))
                    throw new AudioDeviceUnavailableException("Chrome 返回了无效的音频数据。");
                if (part.EndOfMessage)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    DataAvailable?.Invoke(packet);
                    packet = new byte[1280];
                    offset = 0;
                }
                part = await socket.ReceiveAsync(packet.AsMemory(offset), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _ended = true;
            if (_stop.IsCancellationRequested)
            {
                _ready.TrySetCanceled();
                return;
            }
            var error = ex as AudioDeviceUnavailableException ?? new AudioDeviceUnavailableException(
                ex is HttpListenerException ? "无法监听本机端口 49372，请检查是否已打开另一份 LiveTranslate。" :
                ex is OperationCanceledException ? "等待 Chrome 共享超时，请重新选择标签页。" :
                ex is WebSocketException ? "Chrome 共享连接已断开，请重新选择标签页。" :
                $"无法采集 Chrome 标签页：{ex.Message}", ex);
            if (!_ready.TrySetException(error)) CaptureStopped?.Invoke(error);
        }
    }

    private bool ReadLevel(ValueWebSocketReceiveResult part, byte[] packet)
    {
        var data = packet.AsSpan(0, part.Count);
        if (part.MessageType != WebSocketMessageType.Text || !part.EndOfMessage ||
            !data.StartsWith("level:"u8) || !int.TryParse(data[6..], out var level)) return false;
        _previewLevel = Math.Clamp(level, 0, 32768);
        return true;
    }

    private void CheckClosed(ValueWebSocketReceiveResult part)
    {
        if (part.MessageType != WebSocketMessageType.Close) return;
        ShareEnded = true;
        throw new AudioDeviceUnavailableException("Chrome 已停止共享标签页。");
    }

    private static async Task<WebSocket> AcceptAsync(HttpListener listener, CancellationToken token)
    {
        while (true)
        {
            var context = await listener.GetContextAsync().WaitAsync(token).ConfigureAwait(false);
            var request = context.Request;
            if (request.IsLocal && request.IsWebSocketRequest && request.RawUrl == "/livetranslate/" &&
                request.Headers["Origin"] == ExtensionOrigin)
                return (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;

            context.Response.StatusCode = 403;
            context.Response.Close();
        }
    }
}
