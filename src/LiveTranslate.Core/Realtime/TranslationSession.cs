using System.Threading.Channels;
﻿using System.Diagnostics;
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
/// 停止时发送 session.finish 并等待尾包结果。
/// API Key 只保存在内存中的客户端选项里，不写入日志或界面提示。
/// </summary>
public sealed class TranslationSession : IAsyncDisposable
{
    private const int MaxAutoReconnects = 2;
    private const int MaxQueuedChunks = 80; // 8 秒音频，超出则丢弃最旧分片以控制延迟
    private static readonly TimeSpan ChunkInterval = TimeSpan.FromMilliseconds(100);

    private readonly AppSettings _settings;
    private readonly CaptionStore _captions;
    private readonly AudioLevelMeter _meter = new();

    private readonly object _gate = new();
    private readonly Queue<byte[]> _chunkQueue = new();
    private readonly AutoResetEvent _chunkAvailable = new(false);

    private int _queuedBytes;
    private readonly Channel<AudioDeviceInfo> _deviceChanges = Channel.CreateBounded<AudioDeviceInfo>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private string? _selectedId;

    public void SelectDevice(AudioDeviceInfo device)
    {
        if (_selectedId == device.DeviceId) return;
        _selectedId = device.DeviceId;
        if (_phase is SessionPhase.Connecting or SessionPhase.Running)
            _deviceChanges.Writer.TryWrite(device);
    }

    private IAudioSource? _source;
    private PcmResampler? _resampler;

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private int _reconnectAttempts;
    private long _startedAtTicks;

    private long _sentBytes;
    private long _droppedChunks;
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
    private long _audioFramesDelivered;

    private readonly Func<TrtcOptions, IRealtimeClient>? _trtcFactory;

    public TranslationSession(AppSettings settings, CaptionStore captions, Func<TrtcOptions, IRealtimeClient>? trtcFactory = null)
    {
        _trtcFactory = trtcFactory;
        _settings = settings;
        _captions = captions;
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
    public double InputLevel => _meter.Current;

    /// <summary>已送达发送缓冲的 16 kHz 采样帧数，用于界面判断"是否采集到数据"。</summary>
    public long AudioFramesDelivered => Interlocked.Read(ref _audioFramesDelivered);

    public SessionPhase Phase => _phase;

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
            _connectedModel ?? (_settings.UseDoubao ? "豆包同传 2.0" : _settings.UseTrtc ? "腾讯 TRTC 2.0" : _settings.UseTencent ? "腾讯 TRTC" : _settings.BailianModel),
            (int)(Interlocked.Read(ref _sentBytes) / (RealtimeProtocol.InputSampleRate * 2)),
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

        var apiKey = _settings.ApiKey?.Trim();
        if (!_settings.UseDoubao && !_settings.UseTencent && !_settings.UseTrtc && string.IsNullOrEmpty(apiKey))
        {
            SetStatus(SessionPhase.Idle, "未配置 API Key", "请先在设置中填写阿里云百炼 API Key。");
            return;
        }

        if (!LanguageRules.For(_settings).Supports(_settings.SourceLanguage, _settings.TargetLanguage))
        {
            SetStatus(SessionPhase.Idle, "语言设置无效", "请重新选择当前服务支持的源语言和目标语言。");
            return;
        }
        var options = new RealtimeSessionOptions
        {
            TargetLanguage = _settings.TargetLanguage,
            SourceLanguage = _settings.SourceLanguage == "auto" ? null : _settings.SourceLanguage,
            // 需求为字幕/文本形式展示，统一只请求文本输出，避免产生不需要的译音 Token 费用。
            TextOnly = true,
            Hotwords = _settings.ParseHotwords(),
            SilenceDurationMs = _settings.SilenceDurationMs,
            VadThreshold = _settings.VadThreshold,
        };

        var clientOptions = new RealtimeClientOptions
        {
            ApiKey = apiKey ?? "",
            WorkspaceId = _settings.WorkspaceId,
            BaseUrl = _settings.BaseUrl,
            BailianModel = _settings.BailianModel,
            Region = _settings.Region,
            Session = options,
        };

        Func<IRealtimeClient> createClient = () => new BailianAdapter(clientOptions);
        if (_settings.UseDoubao)
        {
            var key = _settings.DoubaoKey?.Trim() ?? "";
            var sourceCode = options.SourceLanguage ?? "auto";
            if (DoubaoRealtimeClient.Validate(key, sourceCode, options.TargetLanguage) is { } error)
            {
                SetStatus(SessionPhase.Idle, "豆包同传配置错误", error);
                return;
            }
            DoubaoOptions config;
            try { config = DoubaoOptions.From(_settings); }
            catch (ArgumentException ex)
            {
                SetStatus(SessionPhase.Idle, "豆包同传配置错误", ex.Message);
                return;
            }
            createClient = () => new DoubaoRealtimeClient(key, sourceCode, options.TargetLanguage, config);
        }
        else if (_settings.UseTrtc)
        {
            var config = TrtcOptions.From(_settings);
            if (_trtcFactory == null || config.ValidationError != null)
            {
                SetStatus(SessionPhase.Idle, "腾讯 TRTC 2.0 配置错误", config.ValidationError ?? "未加载 TRTC 组件");
                return;
            }
            createClient = () => _trtcFactory(config);
        }
        else if (_settings.UseTencent)
        {
            var config = new TencentOptions(_settings.TencentAppId, _settings.TencentKey ?? "",
                options.SourceLanguage ?? "auto", options.TargetLanguage);
            if (config.ValidationError is { } error)
            {
                SetStatus(SessionPhase.Idle, "腾讯云配置错误", error);
                return;
            }
            createClient = () => new TencentRealtimeClient(config);
        }

        while (_deviceChanges.Reader.TryRead(out _)) { }
        var sourceKind = SelectedSourceKind;
        var preferredDevice = sourceKind switch
        {
            AudioSourceKind.SystemLoopback => _settings.LoopbackDeviceId,
            AudioSourceKind.Microphone => _settings.MicrophoneDeviceId,
            _ => null
        };

        IAudioSource source;
        try
        {
            if (sourceKind == AudioSourceKind.ChromeTab)
            {
                if (PreparedTab is not { IsReady: true } tab)
                    throw new AudioDeviceUnavailableException("请先选择 Chrome 标签页并分享音频。");
                source = tab;
                PreparedTab = null;
            }
            else
            {
                source = AudioDevices.Open(sourceKind, preferredDevice);
            }
        }
        catch (Exception ex)
        {
            SetStatus(SessionPhase.Idle, "音频设备不可用", ex.Message);
            return;
        }

        CancellationToken token;
        int runId;

        lock (_gate)
        {
            _source = source;
            _resampler = new PcmResampler(source.Format);
            _chunkQueue.Clear();
            _queuedBytes = 0;
            Interlocked.Exchange(ref _sentBytes, 0);
            Interlocked.Exchange(ref _droppedChunks, 0);
            _doubaoUsage = null;
            _usage = null;
            _usageMayBeIncomplete = false;
            _useDoubao = _settings.UseDoubao;
            _useTencent = _settings.UseTencent || _settings.UseTrtc;
            Interlocked.Exchange(ref _audioFramesDelivered, 0);
            _reconnectAttempts = 0;
            _connectedModel = null;
            _meter.Reset();
            Interlocked.Exchange(ref _startedAtTicks, DateTime.Now.Ticks);
            _runCts = new CancellationTokenSource();
            token = _runCts.Token;
            runId = ++_runId;
            _phase = SessionPhase.Connecting;
            _message = "正在建立连接";
            _error = null;
            _runTask = Task.Run(() => RunAsync(runId, createClient, token), CancellationToken.None);
        }

        SessionLog.Write($"START run={runId} source={sourceKind} model={(_settings.UseDoubao ? "豆包同传 2.0" : _settings.UseTrtc ? "腾讯 TRTC 2.0" : _settings.UseTencent ? "TRTC" : _settings.BailianModel)} target={options.TargetLanguage}");
        RaiseStatus();
    }

    /// <summary>请求停止：停止采集 → 发送 session.finish → 等待尾包结果 → 断开。</summary>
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
        SessionLog.Write($"STOP requested from phase={_phase} stack={Environment.StackTrace.Split('\n')[1].Trim()}");
        RaiseStatus();

        try { cts?.Cancel(); } catch (Exception) { }
        _chunkAvailable.Set();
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
            await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        ClearPreparedTab();
        Stop();
        await WaitForIdleAsync(7000).ConfigureAwait(false);
        _chunkAvailable.Dispose();
    }

    // ------------------------------------------------------------------ 运行流程

    private async Task RunAsync(int runId, Func<IRealtimeClient> createClient, CancellationToken cancellationToken)
    {
        var source = _source!;
        var resampler = _resampler!;
        var chrome = source as ChromeTabSource;
        var captureFailed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        long captureActive = 0;

        void OnData(byte[] raw)
        {
            var pcm = resampler.Process(raw, raw.Length);
            if (pcm.Length == 0)
            {
                return;
            }

            _meter.Add(pcm, pcm.Length);

            // 采集必须先于建连完成配置，开始发音频后才有意义；未就绪时由服务端缓冲行为兜底，这里仅在 Running 后入队。
            if (Volatile.Read(ref captureActive) == 0)
            {
                return;
            }

            EnqueuePcm(pcm);
        }

        void OnCaptureStopped(Exception ex)
        {
            if (chrome != null || Volatile.Read(ref captureActive) != 0)
            {
                captureFailed.TrySetResult(ex);
            }
        }

        source.DataAvailable += OnData;
        source.CaptureStopped += OnCaptureStopped;

        IRealtimeClient? client = null;
        Task? senderTask = null;
        CancellationTokenSource? sendCts = null;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (chrome != null && captureFailed.Task.IsCompletedSuccessfully)
                    throw await captureFailed.Task.ConfigureAwait(false);
                if (chrome is { IsReady: false })
                    throw new AudioDeviceUnavailableException("Chrome 共享已结束，请重新选择标签页。");

                // 1) 建立连接并完成会话配置
                client = createClient();
                AttachClient(runId, client);
                var disconnected = new TaskCompletionSource<ConnectionClosedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnClosed(ConnectionClosedInfo info) => disconnected.TrySetResult(info);
                client.Closed += OnClosed;

                try
                {
                    await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    client = null;
                    break;
                }
                catch (Exception ex)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    client = null;

                    var recoverable = ex is RealtimeConnectionException or System.Net.WebSockets.WebSocketException;
                    if (recoverable && _reconnectAttempts < MaxAutoReconnects)
                    {
                        _reconnectAttempts++;
                        var delay = TimeSpan.FromMilliseconds(800 * Math.Pow(2, _reconnectAttempts - 1));
                        SetPhaseMessage(SessionPhase.Connecting, $"连接失败，{delay.TotalSeconds:0.#} 秒后重试（{_reconnectAttempts}/{MaxAutoReconnects}）", ex.Message);
                        Notice?.Invoke($"连接失败：{ex.Message} {delay.TotalSeconds:0.#} 秒后自动重试。");
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    _phase = SessionPhase.Idle;
                    _message = "连接失败";
                    _error = ex.Message;
                    RaiseStatus();
                    return;
                }

                _reconnectAttempts = 0;

                // 2) 清空旧音频 → 启动采集 → 启动发送循环
                ResetQueue();
                try
                {
                    source.Start();
                }
                catch (Exception ex)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    client = null;
                    _phase = SessionPhase.Idle;
                    _message = "无法开始采集";
                    _error = "音频采集启动失败：" + ex.Message;
                    RaiseStatus();
                    return;
                }

                Volatile.Write(ref captureActive, 1);
                sendCts = new CancellationTokenSource();
                var localSendCts = sendCts;
                var localClient = client;
                senderTask = Task.Run(() => SendLoopAsync(localClient, localSendCts.Token), CancellationToken.None);

                SessionLog.Write($"RUNNING run={runId} session={client.SessionId} model={client.NegotiatedModel}");
                _phase = SessionPhase.Running;
                _connectedModel = client.NegotiatedModel;
                _message = "正在翻译";
                _error = null;
                RaiseStatus();

                // 3) 等待：用户停止 / 采集意外中止 / 服务端断开
                var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var cancelRegistration = cancellationToken.Register(() => stopRequested.TrySetResult());

                if (!client.IsConnected)
                {
                    disconnected.TrySetResult(new ConnectionClosedInfo(client.State, null, null, false, "连接已关闭"));
                }

                Task completed;
                using var changeWait = new CancellationTokenSource();
                while (true)
                {
                    var changed = _deviceChanges.Reader.WaitToReadAsync(changeWait.Token).AsTask();
                    completed = await Task.WhenAny(stopRequested.Task, disconnected.Task, changed, captureFailed.Task).ConfigureAwait(false);
                    // 拔出设备时，WASAPI 可能先于 Windows 默认设备通知报错。
                    if (completed == captureFailed.Task && chrome == null)
                        await Task.WhenAny(changed, stopRequested.Task, disconnected.Task, Task.Delay(1500)).ConfigureAwait(false);

                    if (stopRequested.Task.IsCompleted || disconnected.Task.IsCompleted)
                    {
                        completed = stopRequested.Task.IsCompleted ? stopRequested.Task : disconnected.Task;
                        break;
                    }
                    if (!_deviceChanges.Reader.TryRead(out var device)) break;

                    Volatile.Write(ref captureActive, 0);
                    source.DataAvailable -= OnData;
                    source.CaptureStopped -= OnCaptureStopped;
                    source.Stop();
                    captureFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    try
                    {
                        var oldSource = source;
                        source = AudioDevices.Open(device.Kind, device.DeviceId);
                        oldSource.Dispose();
                        resampler = new PcmResampler(source.Format);
                        source.DataAvailable += OnData;
                        source.CaptureStopped += OnCaptureStopped;
                        Volatile.Write(ref captureActive, 1);
                        source.Start();
                    }
                    catch (Exception ex)
                    {
                        captureFailed.TrySetResult(ex);
                        completed = captureFailed.Task;
                        break;
                    }
                }
                changeWait.Cancel();
                client.Closed -= OnClosed;
                Volatile.Write(ref captureActive, 0);

                if (completed == stopRequested.Task || cancellationToken.IsCancellationRequested)
                {
                    // 正常停止：停采集 → 停发送 → session.finish → 等 session.finished
                    try { source.Stop(); } catch (Exception) { }

                    _phase = SessionPhase.Stopping;
                    _message = "正在等待尾包识别结果";
                    RaiseStatus();

                    await StopSenderAsync(senderTask, sendCts).ConfigureAwait(false);
                    senderTask = null;

                    // 把已采集但尚未发出的尾包补齐（最多 1 秒），避免最后一句话被截断
                    DrainQueueToClient(client, cancellationToken);

                    SessionLog.Write($"FINISH requested by stop, waiting for session.finished");
                    var finished = await client.FinishAsync(CancellationToken.None).ConfigureAwait(false);
                    SessionLog.Write($"FINISH result={finished}");
                    if (!finished)
                    {
                        _usageMayBeIncomplete = true;
                        Notice?.Invoke("未在预期时间内收到服务端收尾确认，已直接断开连接。");
                    }
                    await client.CloseGracefullyAsync().ConfigureAwait(false);
                    break;
                }

                // Keep the same Chrome share alive across provider reconnects.
                if (chrome == null || completed == captureFailed.Task)
                {
                    try { source.Stop(); } catch (Exception) { }
                }
                await StopSenderAsync(senderTask, sendCts).ConfigureAwait(false);
                senderTask = null;

                if (completed == captureFailed.Task)
                {
                    // 采集设备被移除 / 系统音频服务变化：等待尾包后结束并提示。
                    var captureError = await captureFailed.Task.ConfigureAwait(false);
                    _phase = SessionPhase.Stopping;
                    _message = "正在结束会话";
                    RaiseStatus();

                    await client.FinishAsync(CancellationToken.None).ConfigureAwait(false);
                    await client.CloseGracefullyAsync().ConfigureAwait(false);
                    client = null;

                    if (chrome?.ShareEnded == true)
                        FinishRun("Chrome 已停止共享", null);
                    else
                        FinishRun("音频采集中断", chrome != null ? captureError.Message :
                            "音频设备已停止工作（设备被拔出或音频服务变化）：" + captureError.Message);
                    return;
                }

                // 服务端侧断开（60 秒无有效语义、限流、网络中断等）
                var closedInfo = await disconnected.Task.ConfigureAwait(false);
                SessionLog.Write($"SERVER CLOSED status={closedInfo.CloseStatus} desc={closedInfo.CloseDescription} error={closedInfo.Error} phase={_phase}");
                await client.DisposeAsync().ConfigureAwait(false);
                client = null;

                if (_phase == SessionPhase.Stopping || cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var description = string.IsNullOrWhiteSpace(closedInfo.CloseDescription) ? closedInfo.Error ?? string.Empty : closedInfo.CloseDescription!;
                // 两种场景都可能使用 1007：必须按关闭原因区分，否则会把"无有效语义"误判为限流。
                var rateLimited = description.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
                var noSemantic = description.Contains("no semantic result", StringComparison.OrdinalIgnoreCase) || description.Contains("60s", StringComparison.OrdinalIgnoreCase);

                if (closedInfo.Clean && closedInfo.CloseStatus is null or (int)System.Net.WebSockets.WebSocketCloseStatus.NormalClosure)
                {
                    FinishRun("会话已结束", null);
                    return;
                }

                if (description.StartsWith("腾讯云", StringComparison.Ordinal))
                {
                    FinishRun("腾讯云会话中断", description);
                    return;
                }

                if (rateLimited)
                {
                    FinishRun("请求被限流", "百炼服务限流（WebSocket 1007）：请稍后再开始，并避免频繁重连。" + FormatClose(closedInfo));
                    return;
                }

                if (_reconnectAttempts >= MaxAutoReconnects)
                {
                    FinishRun("连接中断", $"连接多次中断，已停止自动重连。{FormatClose(closedInfo)}");
                    return;
                }

                _reconnectAttempts++;
                var backoff = TimeSpan.FromMilliseconds(800 * Math.Pow(2, _reconnectAttempts - 1));
                Notice?.Invoke(noSemantic
                    ? "超过 60 秒未检测到有效语音，服务端已中断会话，正在自动重连。"
                    : $"连接意外断开{FormatClose(closedInfo)}，{backoff.TotalSeconds:0.#} 秒后自动重连。");

                _captions.FinalizeLive();
                _phase = SessionPhase.Connecting;
                _message = $"连接中断，{backoff.TotalSeconds:0.#} 秒后重连（{_reconnectAttempts}/{MaxAutoReconnects}）";
                _error = noSemantic ? "服务端超过 60 秒无有效语义，会话已重置" : FormatClose(closedInfo);
                RaiseStatus();

                await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
            }

            _captions.FinalizeLive();
            FinishRun("已停止", null);
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref captureActive, 0);
            _captions.FinalizeLive();
            if (client != null)
            {
                await StopSenderAsync(senderTask, sendCts).ConfigureAwait(false);
                senderTask = null;
                await client.CloseGracefullyAsync().ConfigureAwait(false);
            }
            FinishRun("已停止", null);
        }
        catch (AudioDeviceUnavailableException ex)
        {
            if (chrome?.ShareEnded == true)
                FinishRun("Chrome 已停止共享", null);
            else
                FinishRun("音频采集中断", ex.Message);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref captureActive, 0);
            _captions.FinalizeLive();
            SessionLog.Write($"EXCEPTION {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            FinishRun("运行异常", ex.Message);
        }
        finally
        {
            Volatile.Write(ref captureActive, 0);
            source.DataAvailable -= OnData;
            source.CaptureStopped -= OnCaptureStopped;
            if (sendCts != null)
            {
                try { sendCts.Cancel(); } catch (Exception) { }
                sendCts.Dispose();
            }
            if (client != null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            try { source.Dispose(); } catch (Exception) { }
            ResetQueue();
        }
    }

    private void FinishRun(string message, string? error)
    {
        _phase = SessionPhase.Idle;
        _message = message;
        _error = error;
        RaiseStatus();
    }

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

    private async Task StopSenderAsync(Task? senderTask, CancellationTokenSource? sendCts)
    {
        if (sendCts != null)
        {
            try { sendCts.Cancel(); } catch (Exception) { }
        }
        _chunkAvailable.Set();
        if (senderTask != null)
        {
            try { await Task.WhenAny(senderTask, Task.Delay(1500)).ConfigureAwait(false); } catch (Exception) { }
        }
    }

    /// <summary>
    /// 发送循环：每 100 ms 从队列取一段 100 ms 音频发送；队列为空时补静音，保持会话节拍。
    /// </summary>
    private async Task SendLoopAsync(IRealtimeClient client, CancellationToken cancellationToken)
    {
        var chunk = new byte[RealtimeProtocol.InputChunkBytes];
        var clock = Stopwatch.StartNew();
        long chunksSent = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var due = (chunksSent + 1) * ChunkInterval;
                var wait = due - clock.Elapsed;
                if (wait > TimeSpan.FromMilliseconds(2))
                {
                    if (cancellationToken.WaitHandle.WaitOne(wait))
                    {
                        break;
                    }
                }
                else if (wait < TimeSpan.FromMilliseconds(-400))
                {
                    // 系统休眠 / 长时间阻塞后重新对齐节拍，不突发补发。
                    clock.Restart();
                    chunksSent = 0;
                }

                if (client.State != RealtimeConnectionState.Ready)
                {
                    continue;
                }

                var filled = DequeuePcm(chunk, RealtimeProtocol.InputChunkBytes, cancellationToken);
                if (filled < RealtimeProtocol.InputChunkBytes)
                {
                    Array.Clear(chunk, filled, RealtimeProtocol.InputChunkBytes - filled);
                }

                await client.SendAudioAsync(chunk, RealtimeProtocol.InputChunkBytes, cancellationToken).ConfigureAwait(false);
                Interlocked.Add(ref _sentBytes, RealtimeProtocol.InputChunkBytes);
                chunksSent++;
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or ObjectDisposedException or RealtimeConnectionException or InvalidOperationException)
        {
            // 发送失败说明连接已坏，接收线程会同步感知并进入重连流程。
        }
    }

    /// <summary>停止采集后把队列中剩余音频直接补发给服务端，最多发送 10 个分片（1 秒）。</summary>
    private void DrainQueueToClient(IRealtimeClient client, CancellationToken cancellationToken)
    {
        if (client.State != RealtimeConnectionState.Ready)
        {
            return;
        }

        try
        {
            var chunk = new byte[RealtimeProtocol.InputChunkBytes];
            for (var i = 0; i < 10; i++)
            {
                var filled = DequeuePcm(chunk, RealtimeProtocol.InputChunkBytes, cancellationToken);
                if (filled == 0)
                {
                    break;
                }
                if (filled < RealtimeProtocol.InputChunkBytes)
                {
                    Array.Clear(chunk, filled, RealtimeProtocol.InputChunkBytes - filled);
                }
                client.SendAudioAsync(chunk, RealtimeProtocol.InputChunkBytes, CancellationToken.None).GetAwaiter().GetResult();
                Interlocked.Add(ref _sentBytes, RealtimeProtocol.InputChunkBytes);
            }
        }
        catch (Exception)
        {
            // 尾包补发失败不阻塞收尾。
        }
    }

    // ------------------------------------------------------------------ 采集 → 发送队列

    private void EnqueuePcm(byte[] pcm)
    {
        lock (_gate)
        {
            _chunkQueue.Enqueue(pcm);
            _queuedBytes += pcm.Length;
            Interlocked.Add(ref _audioFramesDelivered, pcm.Length / 2);

            // 超过 8 秒积压时丢弃最旧分片，避免延迟随时间累积。
            while (_queuedBytes > RealtimeProtocol.InputChunkBytes * MaxQueuedChunks && _chunkQueue.Count > 1)
            {
                var dropped = _chunkQueue.Dequeue();
                _queuedBytes -= dropped.Length;
                Interlocked.Increment(ref _droppedChunks);
            }
        }
        _chunkAvailable.Set();
    }

    /// <summary>取出最多 count 字节音频填入 destination，返回实际填充字节数（不足一帧时返回已有全部字节）。</summary>
    private int DequeuePcm(byte[] destination, int count, CancellationToken cancellationToken)
    {
        var filled = 0;

        lock (_gate)
        {
            while (filled < count && _chunkQueue.Count > 0)
            {
                var segment = _chunkQueue.Peek();
                var needed = count - filled;
                if (segment.Length <= needed)
                {
                    Buffer.BlockCopy(segment, 0, destination, filled, segment.Length);
                    filled += segment.Length;
                    _queuedBytes -= segment.Length;
                    _chunkQueue.Dequeue();
                }
                else
                {
                    Buffer.BlockCopy(segment, 0, destination, filled, needed);
                    filled += needed;
                    var remainder = new byte[segment.Length - needed];
                    Buffer.BlockCopy(segment, needed, remainder, 0, remainder.Length);
                    _chunkQueue.Dequeue();
                    _chunkQueue.Enqueue(remainder);
                    _queuedBytes -= needed;
                    break;
                }
            }
        }

        return filled;
    }

    private void ResetQueue()
    {
        lock (_gate)
        {
            _chunkQueue.Clear();
            _queuedBytes = 0;
        }
    }

    // ------------------------------------------------------------------ 客户端事件

    private void AttachClient(int runId, IRealtimeClient client)
    {
        // response.done 是当前连接的累计值，重连前的用量只加一次。
        var previousConnections = _usage;
        if (_reconnectAttempts > 0) _usageMayBeIncomplete = true;
        var connectionId = Interlocked.Increment(ref _connectionId);
        client.EventReceived += evt =>
        {
            if (runId != _runId || connectionId != Volatile.Read(ref _connectionId)) return;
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

                case TranslationDoneEvent:
                    RaiseStatus();
                    break;
            }
        };

        client.TranslatedAudio += pcm => TranslatedAudio?.Invoke(pcm);

        client.StatusChanged += info =>
        {
            if (info.State == RealtimeConnectionState.Finishing)
            {
                _phase = SessionPhase.Stopping;
                _message = "正在等待尾包识别结果";
                RaiseStatus();
            }
        };
    }

    private void SetStatus(SessionPhase phase, string message, string? error)
    {
        _phase = phase;
        _message = message;
        _error = error;
        RaiseStatus();
    }

    private void SetPhaseMessage(SessionPhase phase, string message, string? error)
    {
        _phase = phase;
        _message = message;
        _error = error;
        RaiseStatus();
    }

    private void RaiseStatus()
    {
        var status = GetStatus();
        StatusChanged?.Invoke(status);
    }
}
