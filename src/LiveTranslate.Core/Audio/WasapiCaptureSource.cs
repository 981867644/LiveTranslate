using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LiveTranslate.Core.Audio;

/// <summary>
/// 通过 WASAPI 环回采集播放设备的系统声音。
/// 底层由 Windows 音频引擎完成重采样与混音，进程内几乎不增加额外占用。
/// </summary>
public sealed class WasapiCaptureSource : IAudioSource
{
    private readonly WasapiLoopbackCapture _capture;
    private readonly MMDevice _device;
    private int _started;
    private int _stopped;

    public WasapiCaptureSource(MMDevice device)
    {
        _device = device;

        // 共享模式下由 Windows 音频引擎按设备混音格式交付数据（通常是 48 kHz 浮点或 16 位 PCM），
        // 声道数与采样率不做假设，统一交给 PcmResampler 转换为 16 kHz 单声道 16 位 PCM。
        _capture = new WasapiLoopbackCapture(device);
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;

        var formatInfo = _capture.WaveFormat;
        Channels = formatInfo.Channels;
        Format = formatInfo;
        DisplayName = SafeDeviceName(device);
    }

    public WaveFormat Format { get; }

    public int Channels { get; }

    public string DisplayName { get; }

    public event Action<byte[]>? DataAvailable;

    public event Action<Exception>? CaptureStopped;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _capture.StartRecording();
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        try
        {
            _capture.StopRecording();
        }
        catch (Exception)
        {
            // 设备已移除时停止可能抛出，忽略。
        }
    }

    public void Dispose()
    {
        Stop();
        _capture.DataAvailable -= OnDataAvailable;
        _capture.RecordingStopped -= OnRecordingStopped;
        _capture.Dispose();
        _device.Dispose();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0)
        {
            return;
        }

        var buffer = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, buffer, 0, e.BytesRecorded);
        DataAvailable?.Invoke(buffer);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            CaptureStopped?.Invoke(e.Exception);
        }
    }

    private static string SafeDeviceName(MMDevice device)
    {
        try
        {
            return device.FriendlyName;
        }
        catch (Exception)
        {
            return "音频设备";
        }
    }
}
