using System.Globalization;
using System.Text.Json;

namespace LiveTranslate.Core.Protocol;

/// <summary>解析后的服务端事件基类。</summary>
public abstract record RealtimeEvent(string Type);

public sealed record SessionCreatedEvent(string SessionId, string? Model, string? Voice) : RealtimeEvent("session.created");

public sealed record SessionUpdatedEvent(string SessionId, string? Model) : RealtimeEvent("session.updated");

public sealed record SpeechStartedEvent(string? ItemId, int? AudioStartMs, int? SpeakerId) : RealtimeEvent("input_audio_buffer.speech_started");

public sealed record SpeechStoppedEvent(string? ItemId, int? AudioEndMs) : RealtimeEvent("input_audio_buffer.speech_stopped");

/// <summary>原文增量。</summary>
public sealed record TranscriptionDeltaEvent(string ItemId, string Append, string Pending, string? Language, string? Emotion, bool Cumulative)
    : RealtimeEvent("transcription.delta");

/// <summary>译文增量。</summary>
/// <param name="Append">delta 事件为增量片段；text 事件为当前已确认的完整前缀。</param>
/// <param name="Cumulative">是否为已识别的完整前缀。</param>
public sealed record TranslationDeltaEvent(string ResponseId, string? ItemId, string Append, string Pending, bool Cumulative)
    : RealtimeEvent("translation.delta");

public sealed record TranscriptionCompletedEvent(string ItemId, string Transcript, string? Language) : RealtimeEvent("transcription.completed");

public sealed record TranslationDoneEvent(string ResponseId, string? ItemId, string Transcript) : RealtimeEvent("translation.done");

public sealed record TranscriptionFailedEvent(string ItemId, string Code, string Message) : RealtimeEvent("transcription.failed");

/// <summary>译文项与原文项的关联：ItemId 为译文 ID，PreviousItemId 为对应原文 ID。</summary>
public sealed record TranslationItemCreatedEvent(string ItemId, string? PreviousItemId) : RealtimeEvent("translation.item_created");

public sealed record ResponseCreatedEvent(string ResponseId) : RealtimeEvent("response.created");

public sealed record ResponseDoneEvent(string ResponseId, string Status, string? Transcript, long? TotalTokens, string? ErrorMessage)
    : RealtimeEvent("response.done")
{
    public TokenUsage? Usage { get; init; }
}

public sealed record TokenUsage(long Total, long? Input, long? Output,
    long? InputText, long? InputAudio, long? InputVideo, long? OutputText, long? OutputAudio)
{
    // 仅合并不同连接。任一连接缺少某项时，无法确定该项的合计。
    public TokenUsage AddConnection(TokenUsage next) => new(
        Total + next.Total, Input + next.Input, Output + next.Output,
        InputText + next.InputText, InputAudio + next.InputAudio, InputVideo + next.InputVideo,
        OutputText + next.OutputText, OutputAudio + next.OutputAudio);
}

public sealed record SessionFinishedEvent() : RealtimeEvent("session.finished");

public sealed record ServerErrorEvent(string Code, string Message, string? Param, string? ErrorType) : RealtimeEvent("error");

public static class RealtimeEventParser
{
    /// <summary>解析一条服务端文本或二进制 WebSocket 消息；无法识别的事件返回 null。</summary>
    public static RealtimeEvent? Parse(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8Json.ToArray());
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static RealtimeEvent? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var type = GetString(root, "type");
        if (string.IsNullOrEmpty(type))
        {
            return null;
        }

        switch (type)
        {
            case "session.created":
            {
                var session = GetObject(root, "session");
                return new SessionCreatedEvent(
                    session != null ? GetString(session.Value, "id") ?? string.Empty : string.Empty,
                    session != null ? GetString(session.Value, "model") : null,
                    session != null ? ReadVoice(session.Value) : null);
            }

            case "session.updated":
            {
                var session = GetObject(root, "session");
                return new SessionUpdatedEvent(
                    session != null ? GetString(session.Value, "id") ?? string.Empty : string.Empty,
                    session != null ? GetString(session.Value, "model") : null);
            }

            case "input_audio_buffer.speech_started":
                return new SpeechStartedEvent(
                    GetString(root, "item_id"),
                    GetInt(root, "audio_start_ms"),
                    GetInt(root, "speaker_id"));

            case "input_audio_buffer.speech_stopped":
                return new SpeechStoppedEvent(GetString(root, "item_id"), GetInt(root, "audio_end_ms"));

            case "conversation.item.input_audio_transcription.delta":
                return new TranscriptionDeltaEvent(
                    GetString(root, "item_id") ?? string.Empty,
                    GetString(root, "delta") ?? string.Empty,
                    string.Empty,
                    null,
                    null,
                    false);

            case "conversation.item.input_audio_transcription.completed":
                return new TranscriptionCompletedEvent(
                    GetString(root, "item_id") ?? string.Empty,
                    GetString(root, "transcript") ?? string.Empty,
                    GetString(root, "language"));

            case "conversation.item.input_audio_transcription.failed":
            {
                var error = GetObject(root, "error");
                return new TranscriptionFailedEvent(
                    GetString(root, "item_id") ?? string.Empty,
                    error != null ? GetString(error.Value, "code") ?? string.Empty : string.Empty,
                    error != null ? GetString(error.Value, "message") ?? string.Empty : string.Empty);
            }

            case "conversation.item.created":
            {
                var item = GetObject(root, "item");
                var id = item != null ? GetString(item.Value, "id") ?? string.Empty : string.Empty;
                var role = item != null ? GetString(item.Value, "role") : null;
                // 译文项 role=assistant 且带有 previous_item_id（指向原文项）。
                if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    return new TranslationItemCreatedEvent(id, GetString(root, "previous_item_id"));
                }
                return null;
            }

            case "response.created":
            {
                var response = GetObject(root, "response");
                return new ResponseCreatedEvent(
                    response != null ? GetString(response.Value, "id") ?? string.Empty : GetString(root, "response_id") ?? string.Empty);
            }

            case "response.text.delta":
            case "response.audio_transcript.delta":
                return new TranslationDeltaEvent(
                    GetString(root, "response_id") ?? string.Empty,
                    GetString(root, "item_id"),
                    GetString(root, "delta") ?? string.Empty,
                    string.Empty,
                    false);

            case "response.text.done":
            case "response.audio_transcript.done":
                return new TranslationDoneEvent(
                    GetString(root, "response_id") ?? string.Empty,
                    GetString(root, "item_id"),
                    GetString(root, "text") ?? GetString(root, "transcript") ?? string.Empty);

            case "response.done":
            {
                var response = GetObject(root, "response");
                if (response == null)
                {
                    return new ResponseDoneEvent(GetString(root, "response_id") ?? string.Empty, "completed", null, null, null);
                }

                var status = GetString(response.Value, "status") ?? "completed";
                TokenUsage? tokens = null;
                if (TryGetObject(response.Value, "usage", out var usage))
                {
                    var input = GetLong(usage, "input_tokens");
                    var output = GetLong(usage, "output_tokens");
                    if ((GetLong(usage, "total_tokens") ?? (input + output)) is long total)
                    {
                        TryGetObject(usage, "input_tokens_details", out var i);
                        TryGetObject(usage, "output_tokens_details", out var o);
                        tokens = new TokenUsage(total, input, output,
                            GetLong(i, "text_tokens"), GetLong(i, "audio_tokens"), GetLong(i, "video_tokens"),
                            GetLong(o, "text_tokens"), GetLong(o, "audio_tokens"));
                    }
                }

                return new ResponseDoneEvent(
                    GetString(response.Value, "id") ?? string.Empty,
                    status,
                    ReadResponseTranscript(response.Value, status),
                    tokens?.Total,
                    ReadResponseError(response.Value, status)) { Usage = tokens };
            }

            case "session.finished":
                return new SessionFinishedEvent();

            case "error":
            {
                if (TryGetObject(root, "error", out var error))
                {
                    return new ServerErrorEvent(
                        GetString(error, "code") ?? type,
                        GetString(error, "message") ?? "服务端返回未知错误",
                        GetString(error, "param"),
                        GetString(error, "type"));
                }

                return new ServerErrorEvent(
                    GetString(root, "code") ?? type,
                    GetString(root, "message") ?? "服务端返回未知错误",
                    GetString(root, "param"),
                    null);
            }

            default:
                return null;
        }
    }

    private static string? ReadVoice(JsonElement session)
    {
        if (TryGetObject(session, "audio", out var audio) && TryGetObject(audio, "output", out var output))
        {
            return GetString(output, "voice");
        }
        return GetString(session, "voice");
    }

    private static string? ReadResponseTranscript(JsonElement response, string status)
    {
        if (status == "completed")
        {
            // response.done 的 output[].content[] 可能带完整文本（transcript 或 text）。
            if (response.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in output.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("content", out var content)
                        && content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in content.EnumerateArray())
                        {
                            if (part.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }
                            var text = GetString(part, "transcript") ?? GetString(part, "text");
                            if (!string.IsNullOrEmpty(text))
                            {
                                return text;
                            }
                        }
                    }
                }
            }
        }

        return null;
    }

    private static string? ReadResponseError(JsonElement response, string status)
    {
        if (string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (TryGetObject(response, "status_details", out var details))
        {
            if (TryGetObject(details, "error", out var error))
            {
                return GetString(error, "message") ?? GetString(error, "code");
            }
            return GetString(details, "reason");
        }

        return $"响应状态：{status}";
    }

    private static bool TryGetObject(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(name, out value)
            && value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }
        value = default;
        return false;
    }

    private static JsonElement? GetObject(JsonElement parent, string name)
    {
        return TryGetObject(parent, name, out var value) ? value : null;
    }

    private static string? GetString(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static int? GetInt(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d))
        {
            return (int)Math.Round(d);
        }

        return int.TryParse(GetString(parent, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static long? GetLong(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            return number;
        }

        return null;
    }
}
