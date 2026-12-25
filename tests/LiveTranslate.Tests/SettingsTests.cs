using System.Text.Json;
using LiveTranslate.Core;

namespace LiveTranslate.Tests;

public class SettingsTests
{
    [Fact]
    public void SecretsRoundTripOnCopyWithoutReadingOrWritingUserSettings()
    {
        var settings = new AppSettings
        {
            ApiKey = "test-bailian", TencentAppId = "123456", TencentKey = "test-tencent",
            DoubaoKey = "test-doubao", TrtcSdkKey = "test-trtc", TrtcSecretKey = "test-cloud",
            HotwordsText = "hello=你好", LoopbackDeviceId = "render:test"
        };
        var copy = settings.Clone();
        SettingsStore.TransformSecrets(copy, SecretProtector.Protect);
        var json = JsonSerializer.Serialize(copy);
        Assert.DoesNotContain("test-", json);
        Assert.DoesNotContain("render:test", json);
        Assert.DoesNotContain("\"Provider\"", json);
        Assert.DoesNotContain("\"ModelName\"", json);
        Assert.Equal("test-bailian", settings.ApiKey);
        var restored = JsonSerializer.Deserialize<AppSettings>(json)!;
        SettingsStore.TransformSecrets(restored, SecretProtector.Unprotect);
        Assert.Equal(settings.ApiKey, restored.ApiKey);
        Assert.Equal(settings.TencentAppId, restored.TencentAppId);
        Assert.Equal(settings.TencentKey, restored.TencentKey);
        Assert.Equal(settings.DoubaoKey, restored.DoubaoKey);
        Assert.Equal(settings.TrtcSdkKey, restored.TrtcSdkKey);
        Assert.Equal(settings.TrtcSecretKey, restored.TrtcSecretKey);
        Assert.Equal(settings.HotwordsText, restored.HotwordsText);
    }
}
