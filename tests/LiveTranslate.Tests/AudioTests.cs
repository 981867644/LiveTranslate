using LiveTranslate.Core.Audio;
using NAudio.Wave;

namespace LiveTranslate.Tests;

public class AudioTests
{
    [Fact]
    public void PartialReadKeepsRemainderAheadOfLaterPackets()
    {
        var buffer = new PcmBuffer(12);
        buffer.Write([1, 2, 3, 4]);
        buffer.Write([5, 6, 7, 8]);
        var result = new byte[6];
        buffer.Read(result.AsSpan(0, 2));
        buffer.Read(result);
        Assert.Equal(new byte[] { 3, 4, 5, 6, 7, 8 }, result);
        buffer.Read(result);
        Assert.Equal(new byte[6], result);
    }

    [Fact]
    public void RingBufferMatchesBoundedFifoAcrossWrapAndOverflow()
    {
        var random = new Random(42);
        var buffer = new PcmBuffer(64);
        var fifo = new Queue<byte>();
        for (var i = 0; i < 1000; i++)
        {
            var packet = new byte[random.Next(0, 96)];
            random.NextBytes(packet);
            buffer.Write(packet);
            foreach (var b in packet) fifo.Enqueue(b);
            while (fifo.Count > 64) fifo.Dequeue();

            var actual = new byte[random.Next(1, 80)];
            buffer.Read(actual);
            foreach (var b in actual)
                Assert.Equal(fifo.TryDequeue(out var value) ? value : (byte)0, b);
        }
        buffer.Clear();
        var silence = new byte[] { 1, 2 };
        buffer.Read(silence);
        Assert.Equal(new byte[2], silence);
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(44100)]
    [InlineData(48000)]
    public void SplitInputMaintainsAmplitudeAndExactSampleCount(int rate)
    {
        var converter = new PcmResampler(new WaveFormat(rate, 16, 1));
        var input = BitConverter.GetBytes((short)8192);
        var frames = 0;
        for (var i = 0; i < rate; i++)
        {
            var output = converter.Convert(input);
            for (var j = 0; j < output.Length; j += 2)
            {
                Assert.Equal(8192, BitConverter.ToInt16(output[j..]));
                frames++;
            }
        }
        Assert.Equal(16000, frames);
    }

    [Fact]
    public void NativePcmIsBitExactAndPublicResultIsIndependent()
    {
        var converter = new PcmResampler(new WaveFormat(16000, 16, 1));
        byte[] input = [0, 128, 255, 127];
        var output = converter.Process(input, input.Length);
        Assert.Equal(input, output);
        Assert.NotSame(input, output);
    }

    [Fact]
    public void Int32AndFloatAreDecodedSeparately()
    {
        var integer = new PcmResampler(new WaveFormat(16000, 32, 1));
        var floating = new PcmResampler(WaveFormat.CreateIeeeFloatWaveFormat(16000, 1));
        Assert.Equal(16384, BitConverter.ToInt16(integer.Convert(BitConverter.GetBytes(1 << 30))));
        Assert.Equal(16384, BitConverter.ToInt16(floating.Convert(BitConverter.GetBytes(.5f))));
    }

    [Fact]
    public void MeterTracksLastSamplesAcrossCallbacksAndReset()
    {
        var meter = new AudioLevelMeter(2);
        Assert.Equal(0.5, meter.Add([0, 0, 0, 64, 0, 64]));
        Assert.Equal(Math.Sqrt(0.125), meter.Add([0, 0]));
        meter.Reset();
        Assert.Equal(0, meter.Current);
        Assert.Equal(1, meter.Add([0, 128]));
    }
}
