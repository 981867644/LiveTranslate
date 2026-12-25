using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiveTranslate.Core.Protocol;

/// <summary>服务端目标语种（原文语种由模型自动识别）。</summary>
public sealed record LanguageOption(string Code, string DisplayName, bool TextOnly = false)
{
    public override string ToString() => DisplayName;
}

public static class RealtimeLanguages
{
    // 文档列出的 60 种互译语种：前 29 种支持文本+译音输出，后 31 种仅支持文本输出。
    public static readonly IReadOnlyList<LanguageOption> All = new List<LanguageOption>
    {
        new("zh", "中文"),
        new("en", "英语"),
        new("ja", "日语"),
        new("ko", "韩语"),
        new("fr", "法语"),
        new("de", "德语"),
        new("es", "西班牙语"),
        new("ru", "俄语"),
        new("pt", "葡萄牙语"),
        new("it", "意大利语"),
        new("ar", "阿拉伯语"),
        new("th", "泰语"),
        new("vi", "越南语"),
        new("id", "印度尼西亚语"),
        new("ms", "马来语"),
        new("tr", "土耳其语"),
        new("hi", "印地语"),
        new("nl", "荷兰语"),
        new("pl", "波兰语"),
        new("sv", "瑞典语"),
        new("da", "丹麦语"),
        new("fi", "芬兰语"),
        new("nb", "挪威语"),
        new("cs", "捷克语"),
        new("he", "希伯来语"),
        new("ur", "乌尔都语"),
        new("fil", "菲律宾语"),
        new("fa", "波斯语"),
        new("is", "冰岛语"),
        new("yue", "粤语", true),
        new("el", "希腊语", true),
        new("af", "南非荷兰语", true),
        new("ast", "阿斯图里亚斯语", true),
        new("be", "白俄罗斯语", true),
        new("bg", "保加利亚语", true),
        new("bn", "孟加拉语", true),
        new("bs", "波斯尼亚语", true),
        new("ca", "加泰罗尼亚语", true),
        new("ceb", "宿务语", true),
        new("et", "爱沙尼亚语", true),
        new("gl", "加利西亚语", true),
        new("gu", "古吉拉特语", true),
        new("hr", "克罗地亚语", true),
        new("hu", "匈牙利语", true),
        new("jv", "爪哇语", true),
        new("kk", "哈萨克语", true),
        new("kn", "卡纳达语", true),
        new("ky", "柯尔克孜语", true),
        new("lv", "拉脱维亚语", true),
        new("mk", "马其顿语", true),
        new("ml", "马拉雅拉姆语", true),
        new("mr", "马拉地语", true),
        new("pa", "旁遮普语", true),
        new("ro", "罗马尼亚语", true),
        new("sk", "斯洛伐克语", true),
        new("sl", "斯洛文尼亚语", true),
        new("sw", "斯瓦希里语", true),
        new("tg", "塔吉克语", true),
        new("az", "阿塞拜疆语", true),
        new("uk", "乌克兰语", true),
    };

    public static readonly IReadOnlyList<LanguageOption> Sources =
        [new("auto", "自动识别"), .. All];

    public static LanguageOption Resolve(string? code)
    {
        if (!string.IsNullOrWhiteSpace(code))
        {
            foreach (var option in All)
            {
                if (string.Equals(option.Code, code.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return option;
                }
            }
        }

        return All[1]; // en
    }
}

/// <summary>会话配置（与具体模型代际无关）。</summary>
public sealed record RealtimeSessionOptions
{
    /// <summary>目标语种代码，例如 "en"。</summary>
    public string TargetLanguage { get; init; } = "zh";

    /// <summary>可选：指定源语种（实验性提示，留空则自动识别）。</summary>
    public string? SourceLanguage { get; init; }

    /// <summary>true 表示仅请求文本译文；false 表示请求文本 + 译音。</summary>
    public bool TextOnly { get; init; } = true;

    /// <summary>热词固定译法，建议不超过 1000 条。</summary>
    public IReadOnlyDictionary<string, string>? Hotwords { get; init; }

    /// <summary>VAD 静音判定时长（毫秒，200~6000）。</summary>
    public int SilenceDurationMs { get; init; } = 800;

    /// <summary>VAD 灵敏度（-1.0~1.0）。</summary>
    public double VadThreshold { get; init; } = 0.2;
}

public static class RealtimeProtocol
{
    public const int InputSampleRate = 16000;

    /// <summary>每个上行音频分片对应的 PCM 字节数：1600 采样 × 2 字节 = 100 ms 音频。</summary>
    public const int InputChunkBytes = 3200;

    /// <summary>构造百炼实时翻译会话配置。
    /// </summary>
    public static JsonObject BuildSessionUpdate(RealtimeSessionOptions options)
    {
        var session = new JsonObject();
        var outputModalities = options.TextOnly
            ? new JsonArray("text")
            : new JsonArray("text", "audio");

        var translation = new JsonObject
        {
            ["language"] = options.TargetLanguage,
        };

        if (options.Hotwords is { Count: > 0 })
        {
            var phrases = new JsonObject();
            foreach (var pair in options.Hotwords)
            {
                phrases[pair.Key] = pair.Value;
            }
            translation["corpus"] = new JsonObject { ["phrases"] = phrases };
        }

        // 3.8 的 speaker_detection 同样接受 threshold（0~1）与 silence_duration_ms；灵敏度越高阈值越低。
        var threshold38 = Math.Round(Math.Clamp(options.VadThreshold, 0.0, 1.0), 2);
        var audioInput = new JsonObject
        {
            ["format"] = new JsonObject
            {
                ["type"] = "pcm",
                ["sample_rate"] = InputSampleRate,
            },
            ["turn_detection"] = new JsonObject
            {
                ["type"] = "speaker_detection",
                ["threshold"] = threshold38,
                ["silence_duration_ms"] = Math.Clamp(options.SilenceDurationMs, 200, 6000),
            },
        };
        // 手动选择仅作为实验性语言提示，自动模式不发送 transcription。
        if (options.SourceLanguage is { Length: > 0 } source && source != "auto")
        {
            if (!LanguageRules.Qwen38.SupportsSource(source))
                throw new ArgumentException("不支持的百炼源语言。", nameof(options));
            audioInput["transcription"] = new JsonObject
            {
                ["model"] = "qwen3-asr-flash-realtime",
                ["language"] = source,
            };
        }
        session["input_modalities"] = new JsonArray("audio");
        session["output_modalities"] = outputModalities;
        session["audio"] = new JsonObject
        {
            ["input"] = audioInput,
            ["output"] = new JsonObject
            {
                ["format"] = new JsonObject
                {
                    ["type"] = "pcm",
                    ["sample_rate"] = 24000,
                },
                ["voice"] = "Tina",
            },
        };
        session["translation"] = translation;

        return new JsonObject
        {
            ["type"] = "session.update",
            ["session"] = session,
        };
    }

    internal static void WriteAppendAudio(Utf8JsonWriter writer, ReadOnlySpan<byte> pcm)
    {
        writer.WriteStartObject();
        writer.WriteString("type"u8, "input_audio_buffer.append"u8);
        writer.WriteBase64String("audio"u8, pcm);
        writer.WriteEndObject();
    }

    public static JsonObject BuildAppendAudio(string base64Pcm) => new()
    {
        ["type"] = "input_audio_buffer.append",
        ["audio"] = base64Pcm,
    };

    public static JsonObject BuildCommit() => new() { ["type"] = "input_audio_buffer.commit" };

    public static JsonObject BuildClear() => new() { ["type"] = "input_audio_buffer.clear" };

    public static JsonObject BuildFinish() => new() { ["type"] = "session.finish" };

    /// <summary>实时会话固定路径（百炼 / 专属业务空间域名通用）。</summary>
    public const string RealtimePath = "/api-ws/v1/realtime";

    /// <summary>
    /// 由用户填写的服务地址推导实时 WebSocket 地址，无法识别时返回 null。
    /// 支持三种写法：
    /// 1) 完整实时地址：wss://host/api-ws/v1/realtime；
    /// 2) 仅域名：https://host 或 wss://host，自动补 /api-ws/v1/realtime；
    /// 3) OpenAI 兼容地址：https://host/compatible-mode/v1，只取域名再补实时路径。
    /// </summary>
    private static Uri? TryBuildEndpointFromBaseUrl(string? baseUrl, string model)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        var text = baseUrl.Trim().TrimEnd('/');
        if (text.Length == 0 || !Uri.TryCreate(text, UriKind.Absolute, out var parsed))
        {
            return null;
        }

        var isSecure = parsed.Scheme is "ws" or "wss" or "https";
        var isPlain = parsed.Scheme is "http";
        if (!isSecure && !isPlain)
        {
            return null;
        }

        var builder = new UriBuilder(parsed)
        {
            Scheme = isSecure ? "wss" : "ws",
            Port = parsed.IsDefaultPort ? -1 : parsed.Port,
        };

        // compatible-mode / apps/anthropic 等 HTTP 路径对实时会话无效，统一收敛到实时路径。
        var path = parsed.AbsolutePath.TrimEnd('/');
        builder.Path = path.Contains(RealtimePath, StringComparison.OrdinalIgnoreCase) ? path : RealtimePath;

        var parameters = builder.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !Uri.UnescapeDataString(p.Split('=')[0]).Equals("model", StringComparison.OrdinalIgnoreCase));
        builder.Query = string.Join("&", parameters.Append("model=" + Uri.EscapeDataString(model)));

        return builder.Uri;
    }

    /// <summary>
    /// 拼接 WebSocket 地址。优先使用用户填写的服务地址；否则未提供业务空间时使用百炼通用域名，
    /// 提供业务空间时使用专属域名。
    /// </summary>
    public static Uri BuildEndpoint(string region, string? workspaceId, string? baseUrl, string model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var custom = TryBuildEndpointFromBaseUrl(baseUrl, model);
        if (custom != null)
        {
            return custom;
        }

        var isIntl = string.Equals(region, "ap-southeast-1", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(region, "singapore", StringComparison.OrdinalIgnoreCase);

        string host;
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            host = isIntl ? "dashscope-intl.aliyuncs.com" : "dashscope.aliyuncs.com";
        }
        else
        {
            var ws = workspaceId.Trim();
            host = isIntl ? $"{ws}.ap-southeast-1.maas.aliyuncs.com" : $"{ws}.cn-beijing.maas.aliyuncs.com";
        }

        return new Uri($"wss://{host}{RealtimePath}?model={Uri.EscapeDataString(model)}");
    }
}
