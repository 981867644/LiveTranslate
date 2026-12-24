using System.Text.Json;
using System.Text.Json.Serialization;
using LiveTranslate.Core.Audio;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core;

/// <summary>持久化到本机的用户设置（包含 API Key，存放在当前用户配置目录）。</summary>
public sealed class AppSettings
{
    public const string DefaultDoubaoUrl = Realtime.DoubaoOptions.DefaultUrl;
    public void ValidateDoubaoSettings() => Realtime.DoubaoOptions.From(this);

    public string? DoubaoUrl { get; set; }
    public string? DoubaoResourceId { get; set; }
    public string? DoubaoHotwords { get; set; }
    public string? DoubaoGlossary { get; set; }
    public bool UseDoubao { get; set; }
    public string? DoubaoKey { get; set; }
    public bool UseTencent { get; set; }
    public bool UseTrtc { get; set; }
    public string? TrtcAppId { get; set; }
    public string? TrtcSdkKey { get; set; }
    public string? TrtcSecretId { get; set; }
    public string? TrtcSecretKey { get; set; }
    public string TencentAppId { get; set; } = string.Empty;
    public string? TencentKey { get; set; }

    public string? ApiKey { get; set; }

    /// <summary>业务空间 ID，可留空。</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>
    /// 服务地址，可留空。填写后直接决定实时 WebSocket 端点，优先级高于业务空间与地域。
    /// 可填完整实时地址（wss://host/api-ws/v1/realtime）、仅域名，或 OpenAI 兼容地址
    /// （例如 https://host/compatible-mode/v1，此时仅取域名）。
    /// </summary>
    public string? BaseUrl { get; set; }
    public string BailianModel { get; set; } = string.Empty;

    /// <summary>cn-beijing 或 ap-southeast-1。</summary>
    public string Region { get; set; } = "cn-beijing";

    public string TargetLanguage { get; set; } = "zh";

    /// <summary>source = 自动识别。</summary>
    public string SourceLanguage { get; set; } = "auto";

    /// <summary>系统声音 / 麦克风两种输入源各自的偏好设备。</summary>
    public string? LoopbackDeviceId { get; set; }

    public string? MicrophoneDeviceId { get; set; }

    /// <summary>true = 仅文本输出（节省流量与费用），false = 文本 + 译音。</summary>
    public bool TextOnly { get; set; } = true;

    /// <summary>VAD 静音判定时长（毫秒）。</summary>
    public int SilenceDurationMs { get; set; } = 800;

    /// <summary>VAD 灵敏度 0~1（界面值，映射到服务端 -1~1）。</summary>
    public double VadSensitivity { get; set; } = 0.6;

    public double WindowWidth { get; set; } = 560;

    public double WindowHeight { get; set; } = 720;

    public double? WindowLeft { get; set; }

    public double? WindowTop { get; set; }

    public bool UseMicrophone { get; set; }
    public bool AutoFollow { get; set; } = true;
    public bool DesktopVisible { get; set; }
    public double? DesktopLeft { get; set; }
    public double? DesktopBottom { get; set; }
    public bool MainMaximized { get; set; }
    public sealed record DialogBounds(double Left, double Top, double Width, double Height, bool Maximized);
    public DialogBounds? SettingsWindowBounds { get; set; }

    public bool AlwaysOnTop { get; set; }
    public bool HideDesktopSource { get; set; }
    public int DesktopBackgroundTransparency { get; set; } = 9;
    public const int DefaultSourceRgb = 0xC1CDDF;
    public const int DefaultTranslationRgb = 0xFFFFFF;
    public int DesktopSourceRgb { get; set; } = DefaultSourceRgb;
    public int DesktopTranslationRgb { get; set; } = DefaultTranslationRgb;

    /// <summary>界面字号缩放（0.85 ~ 1.5）。</summary>
    public double CaptionFontScale { get; set; } = 1.0;

    /// <summary>热词文本：每行 "原文=译文"。</summary>
    public string HotwordsText { get; set; } = string.Empty;

    /// <summary>把界面灵敏度 0~1 映射为服务端 VAD threshold：灵敏度越高阈值越低。</summary>
    [JsonIgnore]
    public double VadThreshold
    {
        get
        {
            var sensitivity = Math.Clamp(VadSensitivity, 0.0, 1.0);
            return Math.Round(0.8 - sensitivity * 0.8, 2);
        }
    }

    public IReadOnlyDictionary<string, string> ParseHotwords()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(HotwordsText))
        {
            return result;
        }

        foreach (var rawLine in HotwordsText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var separator = line.IndexOf('=');
            if (separator <= 0 || separator == line.Length - 1)
            {
                separator = line.IndexOf('→');
            }
            if (separator <= 0 || separator == line.Length - 1)
            {
                continue;
            }

            var key = line.Substring(0, separator).Trim();
            var value = line.Substring(separator + 1).Trim();
            if (key.Length > 0 && value.Length > 0 && result.Count < 1000)
            {
                result[key] = value;
            }
        }

        return result;
    }

    public sealed record LanguagePair(string Source, string Target);
    public Dictionary<string, LanguagePair> ProviderLanguages { get; set; } = new();

    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.ProviderLanguages = new(ProviderLanguages);
        return copy;
    }

    private void RememberLanguages()
    {
        var current = UseDoubao ? "doubao" : UseTrtc ? "trtc2" : UseTencent ? "tencent" : "bailian";
        ProviderLanguages[current] = new(SourceLanguage, TargetLanguage);
    }

    public void SwitchProvider(int index)
    {
        RememberLanguages();
        UseDoubao = index == 2;
        UseTencent = index == 1;
        UseTrtc = index == 3;
        var next = UseDoubao ? "doubao" : UseTrtc ? "trtc2" : UseTencent ? "tencent" : "bailian";
        if (ProviderLanguages.TryGetValue(next, out var languages))
        {
            SourceLanguage = languages.Source;
            TargetLanguage = languages.Target;
        }
        else
        {
            var defaults = new AppSettings();
            SourceLanguage = UseTrtc ? "en" : defaults.SourceLanguage;
            TargetLanguage = defaults.TargetLanguage;
        }
        LanguageRules.For(this).Normalize(this);
    }

    /// <summary>校验并修正越界字段。</summary>
    public void Normalize()
    {
        ProviderLanguages ??= new();
        Region = string.Equals(Region, "ap-southeast-1", StringComparison.OrdinalIgnoreCase) ? "ap-southeast-1" : "cn-beijing";
        LanguageRules.For(this).Normalize(this);
        RememberLanguages();
        SilenceDurationMs = Math.Clamp(SilenceDurationMs, 200, 6000);
        VadSensitivity = Math.Clamp(VadSensitivity, 0.0, 1.0);
        CaptionFontScale = Math.Clamp(CaptionFontScale, 0.85, 1.5);
        DesktopBackgroundTransparency = Math.Clamp(DesktopBackgroundTransparency, 0, 100);
        if (DesktopSourceRgb is < 0 or > 0xFFFFFF) DesktopSourceRgb = DefaultSourceRgb;
        if (DesktopTranslationRgb is < 0 or > 0xFFFFFF) DesktopTranslationRgb = DefaultTranslationRgb;
        WindowWidth = Math.Clamp(WindowWidth, 420, 2400);
        WindowHeight = Math.Clamp(WindowHeight, 480, 2000);
        HotwordsText ??= string.Empty;
        ApiKey = ApiKey?.Trim();
        WorkspaceId = string.IsNullOrWhiteSpace(WorkspaceId) ? null : WorkspaceId.Trim();
        BailianModel = BailianModel?.Trim() ?? string.Empty;
        BaseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? null : BaseUrl.Trim();
    }
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string SettingsDirectory
    {
        get
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(baseDir, "LiveTranslate");
        }
    }

    public static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (settings != null)
                {
                    // 旧版可能自动写入预设的 SDKAppID，仅接受用户重新保存的加密值。
                    settings.TencentAppId = settings.TencentAppId?.StartsWith("dpapi:", StringComparison.Ordinal) == true
                        ? SecretProtector.Unprotect(settings.TencentAppId) : string.Empty;
                    settings.DoubaoKey = SecretProtector.Unprotect(settings.DoubaoKey);
                    settings.TencentKey = SecretProtector.Unprotect(settings.TencentKey);
                    settings.TrtcAppId = SecretProtector.Unprotect(settings.TrtcAppId);
                    settings.TrtcSdkKey = SecretProtector.Unprotect(settings.TrtcSdkKey);
                    settings.TrtcSecretId = SecretProtector.Unprotect(settings.TrtcSecretId);
                    settings.TrtcSecretKey = SecretProtector.Unprotect(settings.TrtcSecretKey);
                    settings.ApiKey = SecretProtector.Unprotect(settings.ApiKey);
                    settings.WorkspaceId = SecretProtector.Unprotect(settings.WorkspaceId);
                    settings.BaseUrl = SecretProtector.Unprotect(settings.BaseUrl);
                    settings.DoubaoUrl = SecretProtector.Unprotect(settings.DoubaoUrl);
                    settings.DoubaoResourceId = SecretProtector.Unprotect(settings.DoubaoResourceId);
                    settings.DoubaoGlossary = SecretProtector.Unprotect(settings.DoubaoGlossary);
                    settings.DoubaoHotwords = SecretProtector.Unprotect(settings.DoubaoHotwords);
                    settings.HotwordsText = SecretProtector.Unprotect(settings.HotwordsText);
                    settings.LoopbackDeviceId = SecretProtector.Unprotect(settings.LoopbackDeviceId);
                    settings.MicrophoneDeviceId = SecretProtector.Unprotect(settings.MicrophoneDeviceId);
                    settings.Normalize();
                    return settings;
                }
            }
        }
        catch (Exception)
        {
            // 配置损坏时使用默认值，不阻塞启动。
        }

        var fresh = new AppSettings();
        fresh.Normalize();
        return fresh;
    }

    public static event Action? SaveFailed;

    public static bool Save(AppSettings settings)
    {
        try
        {
            settings.Normalize();
            // 写盘前加密；Load 时再解密，避免 API Key 以明文形式留在配置文件中。
            // 必须序列化副本：调用方（主窗口）会继续持有 settings，原地改成密文会导致下一次保存二次加密。
            var persisted = settings.Clone();
            persisted.TencentAppId = SecretProtector.Protect(settings.TencentAppId);
            persisted.DoubaoKey = SecretProtector.Protect(settings.DoubaoKey);
            persisted.TencentKey = SecretProtector.Protect(settings.TencentKey);
            persisted.TrtcAppId = SecretProtector.Protect(settings.TrtcAppId);
            persisted.TrtcSdkKey = SecretProtector.Protect(settings.TrtcSdkKey);
            persisted.TrtcSecretId = SecretProtector.Protect(settings.TrtcSecretId);
            persisted.TrtcSecretKey = SecretProtector.Protect(settings.TrtcSecretKey);
            persisted.ApiKey = SecretProtector.Protect(settings.ApiKey);
            persisted.WorkspaceId = SecretProtector.Protect(settings.WorkspaceId);
            persisted.BaseUrl = SecretProtector.Protect(settings.BaseUrl);
            persisted.DoubaoUrl = SecretProtector.Protect(settings.DoubaoUrl);
            persisted.DoubaoResourceId = SecretProtector.Protect(settings.DoubaoResourceId);
            persisted.DoubaoGlossary = SecretProtector.Protect(settings.DoubaoGlossary);
            persisted.DoubaoHotwords = SecretProtector.Protect(settings.DoubaoHotwords);
            persisted.HotwordsText = SecretProtector.Protect(settings.HotwordsText);
            persisted.LoopbackDeviceId = SecretProtector.Protect(settings.LoopbackDeviceId);
            persisted.MicrophoneDeviceId = SecretProtector.Protect(settings.MicrophoneDeviceId);
            Directory.CreateDirectory(SettingsDirectory);
            var json = JsonSerializer.Serialize(persisted, JsonOptions);

            // 先写临时文件再替换，避免强退时配置半写入。
            var tempPath = SettingsPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsPath, overwrite: true);
            return true;
        }
        catch (Exception)
        {
            SaveFailed?.Invoke();
            return false;
        }
    }
}
