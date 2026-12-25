using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Audio;

/// <summary>一个翻译会话的采集、转换和缓冲。音源只能由会话循环切换。</summary>
internal sealed class SessionInput(Func<string?, IAudioSource> openLoopback) : IDisposable
{
    private readonly AudioLevelMeter _meter = new();
    private readonly PcmBuffer _buffer = new(80 * RealtimeProtocol.InputChunkBytes); // 8 秒
    private IAudioSource? _source;
    private string? _deviceId;
    private PcmResampler? _converter;
    private volatile bool _active;
    private long _frames;
    private TaskCompletionSource<Exception> _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ChromeTabSource? Tab => _source as ChromeTabSource;
    public Task<Exception> Failure => _failure.Task;
    public long Frames => Interlocked.Read(ref _frames);
    public double Level => _meter.Current;

    public void Select(string? deviceId, ChromeTabSource? tab)
    {
        ReleaseSource();
        _deviceId = deviceId;
        _source = (IAudioSource?)tab ?? openLoopback(deviceId);
        try
        {
            _converter = new PcmResampler(_source.Format);
            _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _source.DataAvailable += OnData;
            _source.CaptureStopped += OnStopped;
        }
        catch
        {
            ReleaseSource();
            throw;
        }
    }

    public void Start()
    {
        if (_source == null) Select(_deviceId, null);
        _buffer.Clear();
        _active = true;
        _source!.Start();
    }

    public void PauseForReconnect()
    {
        // 共享授权不能重复获取。保留 Chrome 连接，WASAPI 则在重连成功后重新打开。
        _active = false;
        if (Tab == null) ReleaseSource();
    }

    public void Read(Span<byte> chunk) => _buffer.Read(chunk);

    private void OnData(byte[] raw)
    {
        if (!_active) return;
        var pcm = _converter!.Convert(raw);
        if (pcm.IsEmpty) return;
        _meter.Add(pcm);
        _buffer.Write(pcm);
        Interlocked.Add(ref _frames, pcm.Length / 2);
    }

    private void OnStopped(Exception error) => _failure.TrySetResult(error);

    private void ReleaseSource()
    {
        _active = false;
        if (_source == null) return;
        _source.DataAvailable -= OnData;
        _source.CaptureStopped -= OnStopped;
        _source.Dispose();
        _source = null;
        _converter = null;
        _meter.Reset();
        _buffer.Clear();
    }

    public void Dispose() => ReleaseSource();
}
