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
    private readonly double _ratio;
    private readonly int _outputSampleRate;

    private double _phase;
    private double _sum;

    public PcmResampler(WaveFormat inputFormat, int outputSampleRate = 16000)
    {
        _inputSampleRate = inputFormat.SampleRate;
        _inputChannels = inputFormat.Channels;
        _outputSampleRate = outputSampleRate;

        // 共享模式 MixFormat 可能是 32 位浮点（通常以 WAVE_FORMAT_EXTENSIBLE 封装）；
        // 其余按整数位深处理，避免把 32 位整数 PCM 误判为浮点。
        var isFloat = inputFormat.Encoding == WaveFormatEncoding.IeeeFloat
                      || (inputFormat.Encoding == WaveFormatEncoding.Extensible
                          && inputFormat is WaveFormatExtensible extensible
                          && extensible.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));
        _bytesPerSample = isFloat ? 4 : inputFormat.BitsPerSample / 8;

        if (_bytesPerSample <= 0 || _inputChannels <= 0 || _inputSampleRate <= 0)
        {
            throw new NotSupportedException($"不支持的音频采样格式：{inputFormat}");
        }

        ChannelsToMix = Math.Min(_inputChannels, 2);
        _channelScale = 1f / ChannelsToMix;
        _ratio = (double)_inputSampleRate / _outputSampleRate;
    }

    public int ChannelsToMix { get; }

    public int OutputSampleRate => _outputSampleRate;

    /// <summary>输入一段 16 位交错音频，返回转换后的 16 kHz 单声道 PCM 字节。</summary>
    public byte[] Process(byte[] interleavedBytes, int byteCount)
    {
        var frameSize = _bytesPerSample * _inputChannels;
        var frames = byteCount / frameSize;
        if (frames <= 0)
        {
            return Array.Empty<byte>();
        }

        var output = new byte[(int)(frames / _ratio + 2) * 2];
        var written = 0;

        if (_ratio >= 1.0)
        {
            // 降采样：每个输出样本取覆盖窗口内输入样本的平均值，作为轻量抗混叠滤波。
            for (var f = 0; f < frames; f++)
            {
                _phase += 1.0;
                _sum += ReadMonoSample(interleavedBytes, f * frameSize);

                if (_phase >= _ratio)
                {
                    var value = _sum / _phase;
                    _sum = 0;
                    _phase -= _ratio;
                    written = WriteSample(output, written, value);
                }
            }
        }
        else
        {
            // 升采样（输入低于 16 kHz）：采样保持，保证时间轴正确。
            var step = _phase;
            for (var f = 0; f < frames; f++)
            {
                var value = ReadMonoSample(interleavedBytes, f * frameSize);
                step += 1.0;
                while (step >= _ratio)
                {
                    step -= _ratio;
                    written = WriteSample(output, written, value);
                }
            }
            _phase = step;
        }

        if (written == output.Length)
        {
            return output;
        }

        var trimmed = new byte[written];
        Buffer.BlockCopy(output, 0, trimmed, 0, written);
        return trimmed;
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

    private double ReadMonoSample(byte[] buffer, int frameOffset)
    {
        double sum = 0;
        for (var ch = 0; ch < ChannelsToMix; ch++)
        {
            sum += ReadChannel(buffer, frameOffset + ch * _bytesPerSample);
        }
        return sum * _channelScale;
    }

    private double ReadChannel(byte[] buffer, int offset)
    {
        switch (_bytesPerSample)
        {
            case 2:
                return (short)(buffer[offset] | (buffer[offset + 1] << 8)) / 32768.0;
            case 4:
                return BitConverter.ToSingle(buffer, offset);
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
