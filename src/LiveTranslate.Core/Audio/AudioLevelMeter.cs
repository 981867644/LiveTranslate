namespace LiveTranslate.Core.Audio;

/// <summary>
/// 滑动窗口 RMS 音量表，供界面显示输入电平。
/// </summary>
public sealed class AudioLevelMeter
{
    private readonly int _windowSize;
    private readonly double[] _window;
    private int _index;
    private int _count;
    private double _sumSquares;

    public AudioLevelMeter(int windowFrames = 24)
    {
        _windowSize = Math.Max(1, windowFrames);
        _window = new double[_windowSize];
    }

    /// <summary>输入 16 位小端单声道 PCM，返回 0~1 的线性 RMS 电平。</summary>
    public double Add(byte[] pcm16Mono, int byteCount)
    {
        var frames = byteCount / 2;
        if (frames == 0)
        {
            return Current;
        }

        for (var i = 0; i < frames; i++)
        {
            var offset = i * 2;
            var sample = (short)(pcm16Mono[offset] | (pcm16Mono[offset + 1] << 8)) / 32768.0;
            var frameRms = sample * sample;

            if (_count < _windowSize)
            {
                _window[_index] = frameRms;
                _sumSquares += frameRms;
                _count++;
            }
            else
            {
                _sumSquares -= _window[_index];
                _window[_index] = frameRms;
                _sumSquares += frameRms;
            }

            _index = (_index + 1) % _windowSize;
        }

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
