using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Tests;

public class ProtocolTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(RealtimeProtocol.InputChunkBytes)]
    public void AudioFrameMatchesOriginalJson(int length)
    {
        var audio = new byte[length];
        new Random(42).NextBytes(audio);
        var output = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(output))
            RealtimeProtocol.WriteAppendAudio(writer, audio);
        var expected = RealtimeProtocol.BuildAppendAudio(Convert.ToBase64String(audio));
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(output.WrittenSpan)));
    }
}
