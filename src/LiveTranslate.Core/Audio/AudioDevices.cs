using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LiveTranslate.Core.Audio;

public enum AudioSourceKind
{
    /// <summary>采集电脑正在播放的声音（WASAPI 环回）。</summary>
    SystemLoopback,

    /// <summary>采集麦克风等输入设备。</summary>
    Microphone,

    /// <summary>Chrome 原生共享选择器授权的单个标签页。</summary>
    ChromeTab,
}

/// <summary>
/// 面向界面的音频输入源描述。
/// DeviceId 约定：环回设备为 "render:{端点ID}"，麦克风为 "capture:{端点ID}"。
/// </summary>
public sealed record AudioDeviceInfo(AudioSourceKind Kind, string DeviceId, string DisplayName, bool IsDefault)
{
    /// <summary>设备的稳定标识（不含易变的默认标记）。</summary>
    public string PersistentId => DeviceId;

    public override string ToString() => DisplayName;
}

public sealed class AudioDeviceUnavailableException : Exception
{
    public AudioDeviceUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}

public static class AudioDevices
{
    public const string RenderPrefix = "render:";
    public const string CapturePrefix = "capture:";

    /// <summary>枚举全部输入源：系统播放（环回）在前，麦克风在后。</summary>
    public static IReadOnlyList<AudioDeviceInfo> Enumerate()
    {
        var list = new List<AudioDeviceInfo>();

        using var enumerator = new MMDeviceEnumerator();

        try
        {
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var isDefault = SafeIsDefault(enumerator, device.ID, DataFlow.Render);
                    list.Add(new AudioDeviceInfo(
                        AudioSourceKind.SystemLoopback,
                        RenderPrefix + device.ID,
                        "系统声音 · " + FriendlyName(device, "播放设备") + (isDefault ? "（默认）" : ""),
                        isDefault));
                }
            }
        }
        catch (Exception)
        {
            // 没有播放设备或音频服务异常时，继续枚举麦克风。
        }

        try
        {
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    var isDefault = SafeIsDefault(enumerator, device.ID, DataFlow.Capture);
                    list.Add(new AudioDeviceInfo(
                        AudioSourceKind.Microphone,
                        CapturePrefix + device.ID,
                        "麦克风 · " + FriendlyName(device, "录音设备") + (isDefault ? "（默认）" : ""),
                        isDefault));
                }
            }
        }
        catch (Exception)
        {
            // 忽略：没有麦克风。
        }

        return list;
    }

    /// <summary>
    /// 打开音频源。preferredDeviceId 为 null 或设备已不存在时，回退到该类输入源的默认设备。
    /// </summary>
    public static IAudioSource Open(AudioSourceKind kind, string? preferredDeviceId)
    {
        if (kind == AudioSourceKind.ChromeTab) return new ChromeTabSource();

        using var enumerator = new MMDeviceEnumerator();
        var flow = kind == AudioSourceKind.SystemLoopback ? DataFlow.Render : DataFlow.Capture;

        MMDevice? device = null;
        string? endpointId = ExtractEndpointId(preferredDeviceId, kind);
        if (endpointId != null)
        {
            try
            {
                var candidate = enumerator.GetDevice(endpointId);
                if (candidate.State == DeviceState.Active)
                {
                    device = candidate;
                }
                else
                {
                    candidate.Dispose();
                }
            }
            catch (Exception)
            {
                // 设备被拔掉或 ID 失效，回退到默认设备。
            }
        }

        device ??= enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);

        try
        {
            return new WasapiCaptureSource(device, kind);
        }
        catch (Exception ex)
        {
            device.Dispose();
            throw new AudioDeviceUnavailableException(
                kind == AudioSourceKind.SystemLoopback
                    ? "无法打开系统播放设备进行环回采集（请确认设备正在输出声音且未被独占）。"
                    : "无法打开麦克风设备（请检查系统隐私权限与设备占用情况）。",
                ex);
        }
    }

    public static string? ExtractEndpointId(string? persistentId, AudioSourceKind kind)
    {
        if (kind == AudioSourceKind.ChromeTab) return null;
        var prefix = kind == AudioSourceKind.SystemLoopback ? RenderPrefix : CapturePrefix;
        if (string.IsNullOrEmpty(persistentId) || !persistentId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return persistentId.Substring(prefix.Length);
    }

    private static bool SafeIsDefault(MMDeviceEnumerator enumerator, string deviceId, DataFlow flow)
    {
        try
        {
            var defaultDevice = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            using (defaultDevice)
            {
                return string.Equals(defaultDevice.ID, deviceId, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string FriendlyName(MMDevice device, string fallback)
    {
        try
        {
            var name = device.FriendlyName;
            return string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
