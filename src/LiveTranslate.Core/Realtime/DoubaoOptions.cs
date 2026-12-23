using LiveTranslate.Core.Doubao;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Realtime;

internal sealed record DoubaoOptions(Uri Endpoint, string ResourceId, Corpus? Corpus)
{
    internal const string DefaultUrl = "wss://openspeech.bytedance.com/api/v4/ast/v2/translate";
    internal const string DefaultResource = "volc.service_type.10053";
    internal static readonly DoubaoOptions Default = new(new Uri(DefaultUrl), DefaultResource, null);

    internal static DoubaoOptions From(AppSettings settings)
    {
        var url = settings.DoubaoUrl?.Trim();
        if (!Uri.TryCreate(string.IsNullOrEmpty(url) ? DefaultUrl : url, UriKind.Absolute, out var uri)
            || uri.Scheme != "wss" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("请输入完整的 wss:// 服务地址，或留空使用豆包官方地址。");
        var resource = settings.DoubaoResourceId?.Trim();
        if (string.IsNullOrEmpty(resource)) resource = DefaultResource;
        if (resource.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new ArgumentException("豆包资源 ID 只能包含英文字母、数字、点、下划线或连字符。");

        var corpus = new Corpus();
        corpus.HotWordsList.Add(Lines(settings.DoubaoHotwords).Distinct());
        foreach (var line in Lines(settings.DoubaoGlossary))
        {
            var pair = line.Split(['=', '→'], 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || pair.Any(string.IsNullOrEmpty))
                throw new ArgumentException("豆包术语表每行应填写一组「原文=译文」。");
            corpus.GlossaryList[pair[0]] = pair[1];
        }
        return new(uri, resource, corpus.CalculateSize() == 0 ? null : corpus);
    }

    private static string[] Lines(string? text) =>
        (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

// 每个 154 事件只报告一个片段。保留未上报与明确为零之间的区别。
public sealed record DoubaoUsage(decimal? InputAudio, decimal? OutputText, decimal? OutputAudio,
    long DurationMs) : RealtimeEvent("doubao.usage")
{
    public decimal Total => (InputAudio ?? 0) + (OutputText ?? 0) + (OutputAudio ?? 0);
    public bool HasTokens => InputAudio.HasValue || OutputText.HasValue || OutputAudio.HasValue;

    internal static DoubaoUsage Parse(Billing billing)
    {
        decimal? Sum(string unit) => billing.Items.Where(i => i.Unit == unit)
            .Aggregate((decimal?)null, (sum, item) => (sum ?? 0) + (decimal)item.Quantity);
        return new(Sum("input_audio_tokens"), Sum("output_text_tokens"),
            Sum("output_audio_tokens"), billing.DurationMsec);
    }

    internal DoubaoUsage Add(DoubaoUsage next) => new(
        Merge(InputAudio, next.InputAudio), Merge(OutputText, next.OutputText),
        Merge(OutputAudio, next.OutputAudio), DurationMs + next.DurationMs);

    private static decimal? Merge(decimal? left, decimal? right) =>
        left.HasValue ? left + (right ?? 0) : right;
}
