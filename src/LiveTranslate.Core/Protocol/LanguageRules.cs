namespace LiveTranslate.Core.Protocol;

public sealed class LanguageRules
{
    private static readonly LanguageOption Auto = new("auto", "自动识别");
    private static readonly LanguageOption Mutual = new("zhen", "中英互译");
    private static readonly LanguageOption[] DoubaoLanguages =
    [
        new("zh", "中文"), new("en", "英语"), new("ja", "日语"), new("ko", "韩语"),
        new("fr", "法语"), new("de", "德语"), new("es", "墨西哥西班牙语"), new("pt", "巴西葡萄牙语"),
        new("ru", "俄语"), new("ar", "阿拉伯语"), new("id", "印尼语"), new("th", "泰语"),
        new("vi", "越南语"), new("it", "意大利语"), new("nl", "荷兰语"), new("ro", "罗马尼亚语"),
        new("pl", "波兰语"), new("cs", "捷克语"), new("sk", "斯洛伐克语"), new("bg", "保加利亚语"),
        new("uk", "乌克兰语"), new("lt", "立陶宛语"), new("lv", "拉脱维亚语"), new("el", "希腊语"),
        new("ga", "爱尔兰语"), new("ca", "加泰罗尼亚语"), new("is", "冰岛语"), new("da", "丹麦语"),
        new("sv", "瑞典语"), new("no", "挪威语"), new("fi", "芬兰语"), new("et", "爱沙尼亚语"),
        new("hu", "匈牙利语"), new("ms", "马来语"), new("fil", "菲律宾语"), new("tr", "土耳其语"),
        new("fa", "波斯语"), new("hi", "印地语"), new("ur", "乌尔都语"), new("bn", "孟加拉语"),
        new("pa", "旁遮普语"), new("kk", "哈萨克语"), new("uz", "乌兹别克语"), new("az", "阿塞拜疆语"),
        new("my", "缅甸语"), new("km", "高棉语"), new("jv", "爪哇语"), new("sw", "斯瓦希里语"),
    ];
    private static readonly LanguageOption[] Dialects =
    [
        new("yue-CN", "粤语"),
        new("sh-CN", "上海话"),
        new("nan", "闽南语"),
        new("lany", "兰银官话"),
        new("hak", "客家话"),
        new("shaanxi", "中原官话"),
        new("jilu", "冀鲁官话"),
        new("jlua", "江淮官话"),
        new("sc", "四川话")
    ];

    public static readonly LanguageRules Qwen38 = new(RealtimeLanguages.Sources, RealtimeLanguages.All);
    private static readonly LanguageOption[] TencentLanguages =
        "zh en es pt fr de ru ar ja ko vi ms id it th".Split(' ')
            .Select(code => RealtimeLanguages.All.Single(l => l.Code == code)).ToArray();
    public static readonly LanguageRules Trtc = new(TencentLanguages, TencentLanguages);
    public static readonly LanguageRules Tencent = new(
        [Auto, new("zh_en", "中英混说"), .. TencentLanguages], TencentLanguages);
    public static readonly LanguageRules Doubao = new(
        [new("auto", "自动识别（中英）"), Mutual, .. DoubaoLanguages, .. Dialects], DoubaoLanguages);

    public static LanguageRules For(AppSettings settings) => settings.Provider switch
    {
        TranslationProvider.Doubao => Doubao,
        TranslationProvider.Trtc => Trtc,
        TranslationProvider.Tencent => Tencent,
        _ => Qwen38
    };

    public IReadOnlyList<LanguageOption> Sources { get; }
    private readonly IReadOnlyList<LanguageOption> _targets;

    private LanguageRules(IReadOnlyList<LanguageOption> sources, IReadOnlyList<LanguageOption> targets)
    {
        Sources = sources;
        _targets = targets;
    }

    public IReadOnlyList<LanguageOption> Targets(string source)
    {
        if (this == Trtc) return _targets.Where(l => l.Code != source).ToArray();
        if (this != Doubao || source is "zh" or "en") return _targets;
        if (source == "zhen") return [Mutual];
        return [DoubaoLanguages[0], DoubaoLanguages[1]];
    }

    public bool SupportsSource(string source) => Sources.Any(l => l.Code == source);
    public bool Supports(string source, string target) =>
        SupportsSource(source) && Targets(source).Any(l => l.Code == target);

    // 兼容旧版共用百炼语种代码的配置。
    public void Normalize(AppSettings settings)
    {
        string? Migrate(string? code) => this == Doubao ? code?.Trim() switch
        {
            "nb" => "no", "yue" => "yue-CN", var other => other
        } : code?.Trim();
        var source = Migrate(settings.SourceLanguage);
        var target = Migrate(settings.TargetLanguage);
        settings.SourceLanguage = Sources.FirstOrDefault(l => l.Code == source)?.Code ?? (this == Trtc ? "en" : "auto");
        var targets = Targets(settings.SourceLanguage);
        settings.TargetLanguage = targets.FirstOrDefault(l => l.Code == target)?.Code
            ?? targets[0].Code;
    }
}
