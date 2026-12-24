using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Realtime;

public sealed class TrtcOptions
{
    public string AppId { get; }
    internal string SdkKey { get; }
    internal string SecretId { get; }
    internal string SecretKey { get; }
    public string Source { get; }
    public string Target { get; }

    private TrtcOptions(AppSettings settings)
    {
        AppId = settings.TrtcAppId ?? "";
        SdkKey = settings.TrtcSdkKey ?? "";
        SecretId = settings.TrtcSecretId ?? "";
        SecretKey = settings.TrtcSecretKey ?? "";
        Source = settings.SourceLanguage;
        Target = settings.TargetLanguage;
    }

    public static TrtcOptions From(AppSettings settings) => new(settings);

    public string? ValidationError =>
        !uint.TryParse(AppId, out var id) || id == 0 || string.IsNullOrWhiteSpace(SdkKey)
            ? "请在设置中填写 TRTC SDKAppID 和 SDK 密钥。"
        : string.IsNullOrWhiteSpace(SecretId) || string.IsNullOrWhiteSpace(SecretKey)
            ? "请在设置中填写云 API SecretId 和 SecretKey。"
        : !LanguageRules.Trtc.Supports(Source, Target) ? "请选择不同的识别和翻译语言。" : null;
}
