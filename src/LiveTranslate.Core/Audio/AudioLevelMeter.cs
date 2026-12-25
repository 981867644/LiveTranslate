namespace LiveTranslate.Core.Audio;

/// <summary>
/// 滑动窗口 RMS 音量表，供界面显示输入电平。
/// </summary>
public sealed class AudioLevelMeter
{
    private readonly double[] _window;
    private int _index;
    private int _count;
    private double _sumSquares;

    public AudioLevelMeter(int windowFrames = 24)
    {
        _window = new double[Math.Max(1, windowFrames)];
    }

    /// <summary>输入 16 位小端单声道 PCM，返回 0~1 的线性 RMS 电平。</summary>
    public double Add(byte[] pcm16Mono, int byteCount) => Add(pcm16Mono.AsSpan(0, byteCount));

    internal double Add(ReadOnlySpan<byte> pcm16Mono)
    {
        var frames = pcm16Mono.Length / 2;
        if (frames == 0) return Current;

        // 本次输入已覆盖整个窗口时，之前的样本不会影响最终读数。
        for (var i = Math.Max(0, frames - _window.Length); i < frames; i++)
        {
            var sample = BitConverter.ToInt16(pcm16Mono[(i * 2)..]) / 32768.0;
            _sumSquares -= _window[_index];
            _window[_index] = sample * sample;
            _sumSquares += _window[_index];
            if (++_index == _window.Length) _index = 0;
        }
        _count = Math.Min(_window.Length, _count + frames);
        _sumSquares = Math.Max(0, _sumSquares);
        Current = Math.Sqrt(_sumSquares / _count);
        return Current;
    }

    public double Current { get; private set; }

    public void Reset()
    {
        Array.Clear(_window);
        _index = 0;
        _count = 0;
        _sumSquares = 0;
        Current = 0;
    }
}
