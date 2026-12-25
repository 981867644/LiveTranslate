namespace LiveTranslate.Core.Audio;

/// <summary>
/// 统一的音频输入源。事件回调发生在采集线程上，订阅方不得在其中阻塞。
/// </summary>
public interface IAudioSource : IDisposable
{
    string DisplayName { get; }

    /// <summary>按 Format 交付原始音频，缓冲区仅在同步回调期间有效。</summary>
    event Action<byte[]>? DataAvailable;

    /// <summary>采集因设备被移除、音频服务重启等原因意外中止。</summary>
    event Action<Exception>? CaptureStopped;

    int Channels { get; }

    /// <summary>采集回调交付的原始音频格式。</summary>
    NAudio.Wave.WaveFormat Format { get; }

    void Start();

    void Stop();
}
