using NAudio.Wave;

namespace LiveTranslate.Core.Audio;

/// <summary>
/// 把 WASAPI 采集到的任意格式（16 位 PCM、32 位浮点等，任意声道/采样率）
/// 转换为服务端要求的 16 kHz、单声道、16 位有符号小端 PCM。
/// 降采样使用计入小数进位的滑动平均，长时间运行不会累积采样率漂移。
/// </summary>
public sealed class PcmResampler
{
    private readonly int _inputSampleRate;
    private readonly int _inputChannels;
    private readonly int _bytesPerSample;
    private readonly float _channelScale;
    private readonly bool _isFloat;
    private readonly int _outputSampleRate;

    private long _phase;
    private int _samples;
    private byte[] _buffer = [];
    private double _sum;

    public PcmResampler(WaveFormat inputFormat, int outputSampleRate = 16000)
    {
        _inputSampleRate = inputFormat.SampleRate;
        _inputChannels = inputFormat.Channels;
        _outputSampleRate = outputSampleRate;

        // 共享模式 MixFormat 可能是 32 位浮点（通常以 WAVE_FORMAT_EXTENSIBLE 封装）；
        // 其余按整数位深处理，避免把 32 位整数 PCM 误判为浮点。
        _isFloat = inputFormat.Encoding == WaveFormatEncoding.IeeeFloat
                      || (inputFormat.Encoding == WaveFormatEncoding.Extensible
                          && inputFormat is WaveFormatExtensible extensible
                          && extensible.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));
        _bytesPerSample = inputFormat.BitsPerSample / 8;

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputSampleRate);
        if (inputFormat.BitsPerSample is not (8 or 16 or 24 or 32) || (_isFloat && _bytesPerSample != 4) || _inputChannels <= 0 || _inputSampleRate <= 0)
        {
            throw new NotSupportedException($"不支持的音频采样格式：{inputFormat}");
        }

        ChannelsToMix = Math.Min(_inputChannels, 2);
        _channelScale = 1f / ChannelsToMix;
    }

    public int ChannelsToMix { get; }

    public int OutputSampleRate => _outputSampleRate;

    /// <summary>返回独立的单声道 PCM16 数组。</summary>
    public byte[] Process(byte[] interleavedBytes, int byteCount) =>
        Convert(interleavedBytes.AsSpan(0, byteCount)).ToArray();

    // 采集线程同步消费，返回的视图只在下一次转换前有效。
    internal ReadOnlySpan<byte> Convert(ReadOnlySpan<byte> input)
    {
        var frameSize = _bytesPerSample * _inputChannels;
        var frames = input.Length / frameSize;
        if (_inputSampleRate == _outputSampleRate && _inputChannels == 1 && _bytesPerSample == 2)
            return input[..(frames * 2)];

        // 整数相位跨回调保留余数，避免 44.1 kHz 等采样率下产生舍入漂移。
        var length = checked((int)((_phase + (long)frames * _outputSampleRate) / _inputSampleRate * 2));
        if (_buffer.Length < length) _buffer = new byte[length];
        var written = 0;
        for (var f = 0; f < frames; f++)
        {
            _sum += ReadMonoSample(input, f * frameSize);
            _samples++;
            _phase += _outputSampleRate;
            if (_phase < _inputSampleRate) continue;

            var value = _sum / _samples;
            _sum = 0;
            _samples = 0;
            do
            {
                written = WriteSample(_buffer, written, value);
                _phase -= _inputSampleRate;
            } while (_phase >= _inputSampleRate);
        }

        return _buffer.AsSpan(0, written);
    }

    private static int WriteSample(byte[] output, int offset, double value)
    {
        if (value > 1.0) value = 1.0;
        else if (value < -1.0) value = -1.0;

        var sample = (short)Math.Round(value * 32767.0);
        output[offset] = (byte)(sample & 0xFF);
        output[offset + 1] = (byte)((sample >> 8) & 0xFF);
        return offset + 2;
    }

    private double ReadMonoSample(ReadOnlySpan<byte> buffer, int frameOffset)
    {
        double sum = 0;
        for (var ch = 0; ch < ChannelsToMix; ch++)
        {
            sum += ReadChannel(buffer, frameOffset + ch * _bytesPerSample);
        }
        return sum * _channelScale;
    }

    private double ReadChannel(ReadOnlySpan<byte> buffer, int offset)
    {
        switch (_bytesPerSample)
        {
            case 2:
                return (short)(buffer[offset] | (buffer[offset + 1] << 8)) / 32768.0;
            case 4:
                return _isFloat ? BitConverter.ToSingle(buffer[offset..])
                    : BitConverter.ToInt32(buffer[offset..]) / 2147483648.0;
            case 3:
            {
                var value = buffer[offset] | (buffer[offset + 1] << 8) | ((sbyte)buffer[offset + 2] << 16);
                return value / 8388608.0;
            }
            case 1:
                return (buffer[offset] - 128) / 128.0;
            default:
                return 0;
        }
    }
}
