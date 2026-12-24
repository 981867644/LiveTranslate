using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Realtime;

public sealed class TencentOptions(string appId, string secretKey, string source, string target)
{
    public string AppId { get; } = appId;
    internal string SecretKey { get; } = secretKey;
    public string Source { get; } = source;
    public string Target { get; } = target;


    public string? ValidationError =>
        !uint.TryParse(AppId, out var id) || id == 0 || string.IsNullOrWhiteSpace(SecretKey)
            ? "请在设置中填写腾讯 SDKAppID 和 SDK 密钥。"
        : !LanguageRules.Tencent.SupportsSource(Source)
            ? $"腾讯云不支持源语言 {Source}，请更换或选择自动识别。"
        : !LanguageRules.Tencent.Supports(Source, Target) ? $"腾讯云不支持目标语言 {Target}，请更换语言。" : null;
}

public static class TencentProtocol
{
    // TRTC TLS 2.0，签名身份必须与本次连接的 voice_id 相同。
    public static byte[] Start(TencentOptions options, string voiceId)
    {
        if (options.ValidationError is { } error) throw new ArgumentException(error);
        var sig = Sign(options.AppId, options.SecretKey, voiceId, 600);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "start",
            auth = new { sdkappid = options.AppId, usersig = sig },
            @params = new { voice_format = 1, source = options.Source, target = options.Target, delivery_mode = 0, enable_tts = 0 }
        });
    }

    internal static string Sign(string appId, string key, string voiceId, int expiry)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var content = $"TLS.identifier:{voiceId}\nTLS.sdkappid:{appId}\nTLS.time:{now}\nTLS.expire:{expiry}\n";
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(content));
        var payload = new Dictionary<string, object>
        {
            ["TLS.ver"] = "2.0", ["TLS.identifier"] = voiceId, ["TLS.sdkappid"] = uint.Parse(appId),
            ["TLS.time"] = now, ["TLS.expire"] = expiry, ["TLS.sig"] = Convert.ToBase64String(mac)
        };
        using var bytes = new MemoryStream();
        using (var zip = new ZLibStream(bytes, CompressionLevel.Optimal, true))
            JsonSerializer.Serialize(zip, payload);
        return Convert.ToBase64String(bytes.ToArray()).Replace('+', '*').Replace('/', '-').Replace('=', '_');
    }

    // 返回 true 表示已收到 final:1。
    public static bool Process(JsonElement frame, Action<RealtimeEvent> emit)
    {
        if (frame.TryGetProperty("code", out var code) && code.GetInt32() != 0)
        {
            var message = frame.TryGetProperty("message", out var msg) ? msg.GetString() : "请求失败";
            throw new InvalidDataException($"腾讯云 {code}：{message}");
        }
        if (frame.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && frame.TryGetProperty("sentence_id", out var sentence))
        {
            var id = sentence.GetString()!;
            var source = result.TryGetProperty("source_text", out var src) ? src.GetString() : result.GetProperty("voice_text_str").GetString();
            var target = result.TryGetProperty("target_text", out var dst) ? dst.GetString() : null;
            var lang = result.TryGetProperty("source", out var language) ? language.GetString() : null;
            var done = result.TryGetProperty("sentence_end", out var end) && end.GetBoolean();
            emit(done ? new TranscriptionCompletedEvent(id, source ?? "", lang)
                : new TranscriptionDeltaEvent(id, "", source ?? "", lang, null, true));
            emit(new TranslationItemCreatedEvent(id, id));
            if (done) emit(new TranslationDoneEvent(id, id, target ?? ""));
            else if (target != null) emit(new TranslationDeltaEvent(id, id, "", target, true));
        }
        return frame.TryGetProperty("final", out var final) && final.GetInt32() == 1;
    }
}
