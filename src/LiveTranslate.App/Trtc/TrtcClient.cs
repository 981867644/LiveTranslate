using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Threading;
using LiveTranslate.Core;
using LiveTranslate.Core.Protocol;
using LiveTranslate.Core.Realtime;
using Microsoft.Web.WebView2.Core;
using TencentCloud.Common;
using TencentCloud.Trtc.V20190722.Models;
using CloudClient = TencentCloud.Trtc.V20190722.TrtcClient;

namespace LiveTranslate.App;

internal sealed class TrtcClient(TrtcOptions options, Dispatcher dispatcher) : IRealtimeClient
{
    private readonly CloudClient _api = new(new Credential
        { SecretId = options.SecretId, SecretKey = options.SecretKey }, "ap-guangzhou");
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HwndSource? _window;
    private CoreWebView2Controller? _controller;
    private string? _taskId;
    private volatile RealtimeConnectionState _state;
    private Task? _closing;
    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public string NegotiatedModel => "腾讯 TRTC 2.0 · bigmodel-" + options.Source;
    public RealtimeConnectionState State => _state;
    public bool IsConnected => State == RealtimeConnectionState.Ready;
    public event Action<RealtimeEvent>? EventReceived;
    public event Action<StatusChangedInfo>? StatusChanged;
    public event Action<ConnectionClosedInfo>? Closed;
    public event Action<byte[]>? TranslatedAudio { add { } remove { } }

    private string Sign(string user) => TencentProtocol.Sign(options.AppId, options.SdkKey, user, 86400);
    private string Publisher => "audio_" + SessionId[..12];
    internal CreateCloudTranscriptionRequest Request()
    {
        var robot = "bot_" + SessionId[..12];
        return new()
        {
            SdkAppId = uint.Parse(options.AppId), RoomId = SessionId, RoomIdType = 1,
            TranscriptionParam = new()
            {
                UserId = robot, UserSig = Sign(robot), MaxIdleTime = 10, SendCustomMode = 1,
                SubscribeList = [new() { UserId = Publisher }]
            },
            AsrParam = new() { Lang = "bigmodel-" + options.Source },
            TranslationParam = new() { TargetLang = [options.Target] }
        };
    }

    public async Task ConnectAsync(CancellationToken token)
    {
        _state = RealtimeConnectionState.Connecting;
        await dispatcher.InvokeAsync(InitializeAsync).Task.Unwrap().ConfigureAwait(false);
        await _loaded.Task.WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        var message = JsonSerializer.Serialize(new { type = "join", room = new
        {
            sdkAppId = uint.Parse(options.AppId), strRoomId = SessionId, userId = Publisher,
            userSig = Sign(Publisher), target = options.Target
        }});
        await dispatcher.InvokeAsync(() => _controller!.CoreWebView2.PostWebMessageAsJson(message));
        await _joined.Task.WaitAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // Always collect the task ID even when stopped during creation, so disposal can delete it.
        var result = await _api.CreateCloudTranscription(Request()).ConfigureAwait(false);
        _taskId = result.TaskId ?? throw new InvalidDataException("腾讯云未返回转录任务 ID");
        SessionLog.Write($"TRTC room={SessionId} task={_taskId} model={NegotiatedModel}");
        token.ThrowIfCancellationRequested();
        if (_state == RealtimeConnectionState.Closed) throw new IOException("TRTC 房间已断开");
        _state = RealtimeConnectionState.Ready;
    }

    private async Task InitializeAsync()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LiveTranslate", "TrtcWebView");
        var env = await CoreWebView2Environment.CreateAsync(null, folder,
            new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
        _window = new HwndSource(new HwndSourceParameters("TRTC") { Width = 2, Height = 2, WindowStyle = 0 });
        _controller = await env.CreateCoreWebView2ControllerAsync(_window.Handle);
        _controller.IsVisible = false;
        var web = _controller.CoreWebView2;
        web.Settings.AreDevToolsEnabled = false;
        web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        web.ProcessFailed += (_, e) => Fail("WebView2 " + e.ProcessFailedKind);
        web.WebMessageReceived += (_, e) => Receive(e.WebMessageAsJson);
        const string origin = "https://trtc.localhost/";
        web.NavigationStarting += (_, e) => e.Cancel = e.Uri != origin;
        web.AddWebResourceRequestedFilter(origin + "*", CoreWebView2WebResourceContext.All);
        web.WebResourceRequested += (_, e) =>
        {
            var path = new Uri(e.Request.Uri).AbsolutePath;
            const string html = "<!doctype html><meta charset=utf-8><script src='/sdk.js'></script><script src='/plugin.js'></script><script src='/bridge.js'></script>";
            Stream? stream = path switch
            {
                "/" => new MemoryStream(Encoding.UTF8.GetBytes(html)),
                "/sdk.js" or "/plugin.js" or "/bridge.js" =>
                    typeof(TrtcClient).Assembly.GetManifestResourceStream("LiveTranslate.App.Trtc." + path[1..]),
                _ => null
            };
            var type = path == "/" ? "text/html" : "application/javascript";
            e.Response = stream == null ? env.CreateWebResourceResponse(null, 404, "Missing", "") :
                env.CreateWebResourceResponse(stream, 200, "OK", "Content-Type: " + type + "; charset=utf-8\r\nCache-Control: no-store");
        };
        web.Navigate(origin);
    }

    private void Fail(string message)
    {
        if (_state is RealtimeConnectionState.Closed or RealtimeConnectionState.Finishing) return;
        _state = RealtimeConnectionState.Closed;
        if (!_loaded.Task.IsCompleted) _loaded.TrySetException(new IOException(message));
        else if (!_joined.Task.IsCompleted) _joined.TrySetException(new IOException(message));
        Closed?.Invoke(new(_state, null, message, false, message));
    }

    private void Receive(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var msg = doc.RootElement;
        switch (msg.GetProperty("type").GetString())
        {
            case "loaded": _loaded.TrySetResult(); break;
            case "joined": _joined.TrySetResult(); break;
            case "exited": _exited.TrySetResult(); break;
            case "error": Fail(msg.GetProperty("message").GetString() ?? "TRTC 错误"); break;
            case "caption":
                var id = SessionId + ":" + msg.GetProperty("id").GetString();
                var source = msg.GetProperty("source").GetString() ?? "";
                var target = msg.GetProperty("target").GetString() ?? "";
                var done = msg.GetProperty("done").GetBoolean();
                if (source.Length > 0)
                    EventReceived?.Invoke(done ? new TranscriptionCompletedEvent(id, source, options.Source)
                        : new TranscriptionDeltaEvent(id, "", source, options.Source, null, true));
                if (target.Length > 0)
                {
                    EventReceived?.Invoke(new TranslationItemCreatedEvent(id, id));
                    EventReceived?.Invoke(done ? new TranslationDoneEvent(id, id, target)
                        : new TranslationDeltaEvent(id, id, "", target, true));
                }
                break;
        }
    }

    public async Task SendAudioAsync(byte[] pcm, int length, CancellationToken token)
    {
        var data = Convert.ToBase64String(pcm, 0, length);
        await dispatcher.InvokeAsync(() => _controller!.CoreWebView2.PostWebMessageAsString(data),
            DispatcherPriority.Normal, token);
    }

    public async Task<bool> FinishAsync(CancellationToken token)
    {
        _state = RealtimeConnectionState.Finishing;
        StatusChanged?.Invoke(new(_state, "正在等待尾句翻译"));
        await Task.Delay(2000, token).ConfigureAwait(false);
        await CloseGracefullyAsync().ConfigureAwait(false);
        return _taskId == null;
    }

    public Task CloseGracefullyAsync() => _closing ??= CleanupAsync();
    public ValueTask DisposeAsync() => new(CloseGracefullyAsync());

    private async Task CleanupAsync()
    {
        _state = RealtimeConnectionState.Finishing;
        var deletion = DeleteAsync();
        try
        {
            if (_joined.Task.IsCompletedSuccessfully)
            {
                await dispatcher.InvokeAsync(() => _controller!.CoreWebView2.PostWebMessageAsJson("{\"type\":\"exit\"}"));
                await _exited.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) { SessionLog.Write("TRTC exit: " + ex.Message); }
        finally
        {
            await dispatcher.InvokeAsync(() =>
            {
                _controller?.Close();
                _window?.Dispose();
            });
            await deletion.ConfigureAwait(false);
            _state = RealtimeConnectionState.Closed;
        }
    }

    private async Task DeleteAsync()
    {
        if (_taskId == null) return;
        try
        {
            await _api.DeleteCloudTranscription(new() { SdkAppId = uint.Parse(options.AppId), TaskId = _taskId }).ConfigureAwait(false);
            _taskId = null;
        }
        catch (Exception ex) { SessionLog.Write($"TRTC delete failed task={_taskId}: {ex.Message}"); }
    }
}
