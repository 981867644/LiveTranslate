namespace LiveTranslate.Core.Audio;

/// <summary>只在本地计算待机电平，不向翻译会话传递音频。</summary>
internal sealed class AudioPreview : IDisposable
{
    private IAudioSource? _source;
    private AudioLevelMeter _meter = new();
    private string? _deviceId;
    private long _lastSample;

    public double Read(AudioDeviceInfo device)
    {
        if (_deviceId != device.DeviceId)
        {
            Dispose();
            _deviceId = device.DeviceId;
            try
            {
                _source = AudioDevices.Open(device.Kind, device.DeviceId);
                var converter = new PcmResampler(_source.Format);
                var meter = _meter = new AudioLevelMeter();
                _source.DataAvailable += raw =>
                {
                    var pcm = converter.Process(raw, raw.Length);
                    if (pcm.Length == 0) return;
                    meter.Add(pcm, pcm.Length);
                    Volatile.Write(ref _lastSample, Environment.TickCount64);
                };
                _source.Start();
            }
            catch (Exception)
            {
                // 设备不可用时等用户刷新或切换设备，避免每次刷新界面都尝试打开。
                _source?.Dispose();
                _source = null;
            }
        }

        // 环回设备静音时可能完全停止回调。
        return _source != null && Environment.TickCount64 - Volatile.Read(ref _lastSample) < 300
            ? _meter.Current : 0;
    }

    public void Dispose()
    {
        _source?.Dispose();
        _source = null;
        _deviceId = null;
    }
}
