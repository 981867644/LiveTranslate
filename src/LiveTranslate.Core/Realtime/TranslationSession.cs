using System.Threading.Channels;
using System.Net.WebSockets;
using LiveTranslate.Core.Audio;
using LiveTranslate.Core.Captions;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Realtime;

public enum SessionPhase
{
    Idle,
    Connecting,
    Running,
    Stopping,
}

/// <summary>面向界面的状态快照。</summary>
public sealed record TranslationStatus(
    SessionPhase Phase,
    string Message,
    string? Error,
    bool Connected,
    string? Model,
    int AudioSeconds,
    long TotalTokens,
    DateTime? StartedAt)
{
    public DoubaoUsage? DoubaoUsage { get; init; }
    public TokenUsage? Usage { get; init; }
    public bool UsageMayBeIncomplete { get; init; }
    public bool UseDoubao { get; init; }
    public bool UseTencent { get; init; }
}

/// <summary>
/// 协调音频采集与实时翻译连接：建连、按 100 ms 节拍发送定长音频分片、断线自动重连（指数退避，最多 2 次）、
/// 主动停止时直接断开，不等待尾包结果。
/// API Key 只保存在内存中的客户端选项里，不写入日志或界面提示。
/// </summary>
public sealed class TranslationSession : IAsyncDisposable
{
    private const int MaxAutoReconnects = 2;
    private static readonly TimeSpan ChunkInterval = TimeSpan.FromMilliseconds(100);

    private readonly Action<string> _log;
    private readonly AppSettings _settings;
    private readonly CaptionStore _captions;
    private readonly object _gate = new();
    private readonly Func<string?, IAudioSource> _openLoopback;
    private volatile SessionInput? _input;
    private long _lastFrames;
    private sealed record InputChange(string? DeviceId, ChromeTabSource? Tab);
    private Channel<InputChange>? _deviceChanges;

    internal bool TrySwitchTab(ChromeTabSource tab)
    {
        _selectedId = null;
        return _phase is SessionPhase.Connecting or SessionPhase.Running
            && _deviceChanges?.Writer.TryWrite(new(null, tab)) == true;
    }

    private string? _selectedId;

    public void SelectDevice(AudioDeviceInfo device)
    {
        if (_selectedId == device.DeviceId) return;
        _selectedId = device.DeviceId;
        if (_phase is SessionPhase.Connecting or SessionPhase.Running)
            _deviceChanges?.Writer.TryWrite(new(device.DeviceId, null));
    }

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private long _startedAtTicks;

    private long _sentBytes;
    private volatile DoubaoUsage? _doubaoUsage;
    private volatile TokenUsage? _usage;
    private int _connectionId;
    private volatile bool _usageMayBeIncomplete;
    private bool _useDoubao;
    private bool _useTencent;
    private volatile SessionPhase _phase = SessionPhase.Idle;
    private volatile string _message = "就绪";
    private volatile string? _error;
    private volatile string? _connectedModel;
    private int _runId;

    private readonly Func<TrtcOptions, IRealtimeClient>? _trtcFactory;

    public TranslationSession(AppSettings settings, CaptionStore captions, Func<TrtcOptions, IRealtimeClient>? trtcFactory = null)
        : this(settings, captions, trtcFactory, AudioDevices.OpenLoopback, SessionLog.Write) { }

    internal TranslationSession(AppSettings settings, CaptionStore captions,
        Func<TrtcOptions, IRealtimeClient>? trtcFactory, Func<string?, IAudioSource> openLoopback, Action<string> log)
    {
        _trtcFactory = trtcFactory;
        _openLoopback = openLoopback;
        _settings = settings;
        _captions = captions;
        _log = log;
    }

    public CaptionStore Captions => _captions;

    /// <summary>界面选择的输入源类型。开始前设置。</summary>
    public AudioSourceKind SelectedSourceKind { get; set; } = AudioSourceKind.SystemLoopback;

    // The UI owns the selection until configuration validation succeeds.
    internal ChromeTabSource? PreparedTab { get; set; }

    internal void ClearPreparedTab()
    {
        var tab = PreparedTab;
        PreparedTab = null;
        tab?.Dispose();
    }

    /// <summary>输入电平（0~1，线性 RMS），供界面定时读取。</summary>
    public double InputLevel => _input?.Level ?? 0;

    /// <summary>已送达发送缓冲的 16 kHz 采样帧数，用于界面判断"是否采集到数据"。</summary>
    public long AudioFramesDelivered => _input?.Frames ?? Interlocked.Read(ref _lastFrames);

    public SessionPhase Phase => _phase;
    public int AudioSeconds => (int)(Interlocked.Read(ref _sentBytes) / (RealtimeProtocol.InputSampleRate * 2));

    /// <summary>状态变化回调（可能来自后台线程）。</summary>
    public event Action<TranslationStatus>? StatusChanged;

    /// <summary>提示性消息（重连、错误恢复等），可能来自后台线程。</summary>
    public event Action<string>? Notice;

    /// <summary>译音 PCM（24 kHz、单声道、16 位），仅在非纯文本模式触发，在接收线程触发。</summary>
    public event Action<byte[]>? TranslatedAudio;

    public TranslationStatus GetStatus()
    {
        var usage = _usage;
        return new TranslationStatus(
            _phase,
            _message,
            _error,
            _phase == SessionPhase.Running,
            _connectedModel ?? _settings.ModelName,
            AudioSeconds,
            _doubaoUsage is { } bill ? (long)bill.Total : usage?.Total ?? 0,
            _startedAtTicks == 0 ? null : new DateTime(Interlocked.Read(ref _startedAtTicks)))
        {
            DoubaoUsage = _doubaoUsage,
            Usage = usage,
            UsageMayBeIncomplete = _usageMayBeIncomplete,
            UseDoubao = _useDoubao,
            UseTencent = _useTencent
        };
    }

    public void Start()
    {
        if (_phase != SessionPhase.Idle)
        {
            return;
        }

        Func<IRealtimeClient> createClient;
        try
        {
            createClient = RealtimeClientFactory.Prepare(_settings, _trtcFactory);
        }
        catch (ArgumentException ex)
        {
            SetStatus(SessionPhase.Idle, "翻译服务配置错误", ex.Message);
            return;
        }

        var input = new SessionInput(_openLoopback);
        try
        {
            ChromeTabSource? tab = null;
            if (SelectedSourceKind == AudioSourceKind.ChromeTab)
            {
                if (PreparedTab is not { IsReady: true })
                    throw new AudioDeviceUnavailableException("请先选择 Chrome 标签页并分享音频。");
                tab = PreparedTab;
                PreparedTab = null;
            }
            input.Select(_settings.LoopbackDeviceId, tab);
        }
        catch (Exception ex)
        {
            SetStatus(SessionPhase.Idle, "音频设备不可用", ex.Message);
            return;
        }

        _captions.BeginSession();
        CancellationToken token;
        int runId;

        lock (_gate)
        {
            _input = input;
            Interlocked.Exchange(ref _sentBytes, 0);
            _doubaoUsage = null;
            _usage = null;
            _usageMayBeIncomplete = false;
            _useDoubao = _settings.Provider == TranslationProvider.Doubao;
            _useTencent = _settings.Provider is TranslationProvider.Tencent or TranslationProvider.Trtc;
            _connectedModel = _settings.ModelName;
            Interlocked.Exchange(ref _startedAtTicks, DateTime.Now.Ticks);
            _runCts = new CancellationTokenSource();
            token = _runCts.Token;
            runId = ++_runId;
            _phase = SessionPhase.Connecting;
            _message = "正在建立连接";
            _error = null;
            var changes = _deviceChanges = Channel.CreateBounded<InputChange>(
                new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest },
                dropped => dropped.Tab?.Dispose());
            _runTask = Task.Run(() => RunAsync(runId, createClient, input, changes, token), CancellationToken.None);
        }

        _log($"START run={runId} source={SelectedSourceKind} model={_settings.ModelName} target={_settings.TargetLanguage}");
        RaiseStatus();
    }

    /// <summary>请求停止采集和发送，跳过尾包识别。</summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_phase is not (SessionPhase.Running or SessionPhase.Connecting))
            {
                return;
            }
            _phase = SessionPhase.Stopping;
            _message = "正在结束会话";
            cts = _runCts;
        }
        _log($"STOP run={_runId}");
        RaiseStatus();

        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task WaitForIdleAsync(int timeoutMs = 12000)
    {
        Task? task;
        lock (_gate)
        {
            task = _runTask;
        }

        if (task != null)
        {
            try { await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        ClearPreparedTab();
        Stop();
        await WaitForIdleAsync(7000).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ 运行流程

    private async Task RunAsync(int runId, Func<IRealtimeClient> createClient, SessionInput input,
        Channel<InputChange> changes, CancellationToken token)
    {
        (string Message, string? Error) result;
        try
        {
            using (input)
                result = await RunConnectionsAsync(runId, createClient, input, changes.Reader, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = ("已停止", null);
        }
        catch (AudioDeviceUnavailableException ex)
        {
            result = ("音频采集中断", ex.Message);
        }
        catch (Exception ex)
        {
            _log($"EXCEPTION {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            result = ("运行异常", ex.Message);
        }
        finally
        {
            changes.Writer.TryComplete();
            while (changes.Reader.TryRead(out var pending)) pending.Tab?.Dispose();
            Interlocked.Increment(ref _connectionId);
            _captions.FinalizeLive();
            Interlocked.Exchange(ref _lastFrames, input.Frames);
            _input = null;
            lock (_gate)
            {
                _deviceChanges = null;
                _runCts?.Dispose();
                _runCts = null;
            }
        }
        // 旧会话的资源全部释放后才允许界面再次启动。
        SetStatus(SessionPhase.Idle, result.Message, result.Error);
    }

    private async Task<(string Message, string? Error)> RunConnectionsAsync(int runId,
        Func<IRealtimeClient> createClient, SessionInput input, ChannelReader<InputChange> changes, CancellationToken token)
    {
        var attempts = 0;
        while (true)
        {
            if (attempts > 0) await Task.Delay(RetryDelay(attempts), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (changes.TryRead(out var pending)) input.Select(pending.DeviceId, pending.Tab);
            if (input.Tab is { IsReady: false } tab)
                return tab.ShareEnded ? ("Chrome 已停止共享", null) : ("音频采集中断", "Chrome 共享已结束，请重新选择标签页。");

            await using var client = createClient();
            AttachClient(runId, client);
            var disconnected = new TaskCompletionSource<ConnectionClosedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Closed += info => disconnected.TrySetResult(info);
            try
            {
                await client.ConnectAsync(token).ConfigureAwait(false);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return ("已停止", null);
            }
            catch (Exception ex) when ((ex is RealtimeConnectionException or WebSocketException) && attempts < MaxAutoReconnects)
            {
                var delay = RetryDelay(++attempts);
                SetStatus(SessionPhase.Connecting, $"连接失败，{delay.TotalSeconds:0.#} 秒后重试（{attempts}/{MaxAutoReconnects}）", ex.Message);
                Notice?.Invoke($"连接失败：{ex.Message} {delay.TotalSeconds:0.#} 秒后自动重试。");
                continue;
            }
            catch (Exception ex)
            {
                return ("连接失败", ex.Message);
            }

            if (token.IsCancellationRequested)
            {
                await client.CloseWithoutFinishAsync().ConfigureAwait(false);
                return ("已停止", null);
            }
            try
            {
                if (changes.TryRead(out var latest)) input.Select(latest.DeviceId, latest.Tab);
                input.Start();
            }
            catch (Exception ex)
            {
                return ("无法开始采集", "音频采集启动失败：" + ex.Message);
            }

            _log($"RUNNING run={runId} session={client.SessionId} model={client.NegotiatedModel}");
            _connectedModel = client.NegotiatedModel ?? _connectedModel;
            SetStatus(SessionPhase.Running, "正在翻译", null);

            var failure = await StreamAsync(client, input, changes, disconnected, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                input.Dispose();
                _usageMayBeIncomplete = true;
                await client.CloseWithoutFinishAsync().ConfigureAwait(false);
                return ("已停止", null);
            }

            if (failure != null)
            {
                var chrome = input.Tab;
                input.Dispose();
                SetStatus(SessionPhase.Stopping, "正在结束会话", null);
                await client.FinishAsync(CancellationToken.None).ConfigureAwait(false);
                await client.CloseGracefullyAsync().ConfigureAwait(false);
                if (chrome?.ShareEnded == true) return ("Chrome 已停止共享", null);
                return ("音频采集中断", chrome != null ? failure.Message :
                    "音频设备已停止工作（设备被拔出或音频服务变化）：" + failure.Message);
            }

            input.PauseForReconnect();
            var closed = await disconnected.Task.ConfigureAwait(false);
            _log($"SERVER CLOSED status={closed.CloseStatus} desc={closed.CloseDescription} error={closed.Error} phase={_phase}");
            var description = string.IsNullOrWhiteSpace(closed.CloseDescription) ? closed.Error ?? "" : closed.CloseDescription;
            if (closed.Clean && closed.CloseStatus is null or (int)WebSocketCloseStatus.NormalClosure)
                return ("会话已结束", null);
            if (description.StartsWith("腾讯云", StringComparison.Ordinal))
                return ("腾讯云会话中断", description);
            if (description.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
                return ("请求被限流", "百炼服务限流（WebSocket 1007）：请稍后再开始，并避免频繁重连。" + FormatClose(closed));
            // 已成功建连，下一次断线重新计算连续重试次数。
            attempts = 1;
            var backoff = RetryDelay(attempts);
            var noSemantic = description.Contains("no semantic result", StringComparison.OrdinalIgnoreCase)
                || description.Contains("60s", StringComparison.OrdinalIgnoreCase);
            Notice?.Invoke(noSemantic
                ? "超过 60 秒未检测到有效语音，服务端已中断会话，正在自动重连。"
                : $"连接意外断开{FormatClose(closed)}，{backoff.TotalSeconds:0.#} 秒后自动重连。");
            _usageMayBeIncomplete = true;
            _captions.FinalizeLive();
            SetStatus(SessionPhase.Connecting, $"连接中断，{backoff.TotalSeconds:0.#} 秒后重连（{attempts}/{MaxAutoReconnects}）",
                noSemantic ? "服务端超过 60 秒无有效语义，会话已重置" : FormatClose(closed));
        }
    }

    private static TimeSpan RetryDelay(int attempt) => TimeSpan.FromMilliseconds(800 << (attempt - 1));

    private static string FormatClose(ConnectionClosedInfo info)
    {
        var parts = new List<string>();
        if (info.CloseStatus is { } status)
        {
            parts.Add($"关闭码 {status}");
        }
        if (!string.IsNullOrWhiteSpace(info.CloseDescription))
        {
            parts.Add(info.CloseDescription!);
        }
        else if (!string.IsNullOrWhiteSpace(info.Error))
        {
            parts.Add(info.Error!);
        }
        return parts.Count == 0 ? "（连接被关闭）" : "（" + string.Join("：", parts) + "）";
    }

    // 仅在采集失败时返回异常。停止、连接关闭分别通过 token 和 disconnected 通知调用方。
    private async Task<Exception?> StreamAsync(IRealtimeClient client, SessionInput input,
        ChannelReader<InputChange> changes, TaskCompletionSource<ConnectionClosedInfo> disconnected, CancellationToken token)
    {
        using var streaming = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sender = SendLoopAsync(client, input, disconnected, streaming.Token);
        try
        {
            if (!client.IsConnected)
                disconnected.TrySetResult(new(client.State, null, null, false, "连接已关闭"));

            while (!token.IsCancellationRequested && !disconnected.Task.IsCompleted)
            {
                var changed = changes.WaitToReadAsync(streaming.Token).AsTask();
                var failed = input.Failure;
                var completed = await Task.WhenAny(disconnected.Task, changed, failed).ConfigureAwait(false);
                // 拔出设备时，WASAPI 可能先于 Windows 默认设备通知报错。
                if (completed == failed && input.Tab == null)
                    await Task.WhenAny(changed, disconnected.Task, Task.Delay(1500, token)).ConfigureAwait(false);
                if (token.IsCancellationRequested || disconnected.Task.IsCompleted) break;
                if (!changes.TryRead(out var change)) return await failed.ConfigureAwait(false);
                try
                {
                    input.Select(change.DeviceId, change.Tab);
                    input.Start();
                }
                catch (Exception ex)
                {
                    return ex;
                }
            }
            return null;
        }
        finally
        {
            streaming.Cancel();
            await sender.ConfigureAwait(false);
        }
    }

    private async Task SendLoopAsync(IRealtimeClient client, SessionInput input,
        TaskCompletionSource<ConnectionClosedInfo> disconnected, CancellationToken token)
    {
        var chunk = new byte[RealtimeProtocol.InputChunkBytes];
        // 周期定时器会合并错过的节拍，避免占用线程等待或在系统唤醒后突发补发。
        using var timer = new PeriodicTimer(ChunkInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (client.State != RealtimeConnectionState.Ready)
                {
                    disconnected.TrySetResult(new(client.State, null, null, false, "连接已关闭"));
                    return;
                }
                input.Read(chunk);
                await client.SendAudioAsync(chunk, chunk.Length, token).ConfigureAwait(false);
                Interlocked.Add(ref _sentBytes, chunk.Length);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // 发送失败时接收端不一定能及时观察到断线。
            disconnected.TrySetResult(new(client.State, null, null, false, ex.Message));
        }
    }

    // ------------------------------------------------------------------ 客户端事件

    private void AttachClient(int runId, IRealtimeClient client)
    {
        // response.done 是当前连接的累计值，重连前的用量只加一次。
        var previousConnections = _usage;
        var connectionId = Interlocked.Increment(ref _connectionId);
        bool IsCurrent() => runId == _runId && connectionId == Volatile.Read(ref _connectionId);
        client.EventReceived += evt =>
        {
            if (!IsCurrent()) return;
            // 所有服务端事件先交给字幕聚合器（未识别事件会被忽略）。
            _captions.Handle(evt);

            switch (evt)
            {
                case DoubaoUsage part:
                    _doubaoUsage = _doubaoUsage?.Add(part) ?? part;
                    if (!part.HasTokens) _usageMayBeIncomplete = true;
                    RaiseStatus();
                    break;

                case ResponseDoneEvent done:
                    if (done.Usage is { } tokens)
                    {
                        _usage = previousConnections?.AddConnection(tokens) ?? tokens;
                    }
                    else _usageMayBeIncomplete = true;
                    if (!string.Equals(done.Status, "completed", StringComparison.OrdinalIgnoreCase))
                    {
                        Notice?.Invoke("本次翻译响应未完整完成：" + (done.ErrorMessage ?? done.Status));
                    }
                    RaiseStatus();
                    break;

                case ServerErrorEvent error:
                    if (_phase is SessionPhase.Running or SessionPhase.Connecting)
                    {
                        Notice?.Invoke($"服务端错误：{error.Message}（{error.Code}）");
                    }
                    break;

                case SessionUpdatedEvent:
                    _connectedModel = client.NegotiatedModel ?? _connectedModel;
                    RaiseStatus();
                    break;
            }
        };

        client.TranslatedAudio += pcm =>
        {
            if (IsCurrent()) TranslatedAudio?.Invoke(pcm);
        };

        client.StatusChanged += info =>
        {
            if (IsCurrent() && info.State == RealtimeConnectionState.Finishing)
                SetStatus(SessionPhase.Stopping, "正在等待尾包识别结果", null);
        };
    }

    private void SetStatus(SessionPhase phase, string message, string? error)
    {
        _phase = phase;
        _message = message;
        _error = error;
        RaiseStatus();
    }

    private void RaiseStatus() => StatusChanged?.Invoke(GetStatus());
}
