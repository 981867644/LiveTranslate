using NAudio.CoreAudioApi;

namespace LiveTranslate.Core.Audio;

public enum AudioSourceKind
{
    /// <summary>采集电脑正在播放的声音（WASAPI 环回）。</summary>
    SystemLoopback,

    /// <summary>Chrome 原生共享选择器授权的单个标签页。</summary>
    ChromeTab,
}

/// <summary>
/// 系统播放设备，DeviceId 为 "render:{端点ID}"。
/// </summary>
public sealed record AudioDeviceInfo(string DeviceId, string DisplayName, bool IsDefault)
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

    public static IReadOnlyList<AudioDeviceInfo> Enumerate()
    {
        var list = new List<AudioDeviceInfo>();

        using var enumerator = new MMDeviceEnumerator();

        try
        {
            var defaultId = GetDefaultId(enumerator);
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var id = device.ID;
                    var isDefault = string.Equals(defaultId, id, StringComparison.OrdinalIgnoreCase);
                    list.Add(new AudioDeviceInfo(
                        RenderPrefix + id,
                        "系统声音 · " + FriendlyName(device, "播放设备") + (isDefault ? "（默认）" : ""),
                        isDefault));
                }
            }
        }
        catch (Exception)
        {
            // 音频服务不可用时返回已发现的播放设备。
        }

        return list;
    }

    public static IAudioSource OpenLoopback(string? preferredDeviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice? device = null;
        string? endpointId = ExtractEndpointId(preferredDeviceId);
        if (endpointId != null)
        {
            try
            {
                var candidate = enumerator.GetDevice(endpointId);
                if (candidate.DataFlow == DataFlow.Render && candidate.State == DeviceState.Active)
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

        device ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

        try
        {
            return new WasapiCaptureSource(device);
        }
        catch (Exception ex)
        {
            device.Dispose();
            throw new AudioDeviceUnavailableException(
                "无法打开系统播放设备进行环回采集（请确认设备正在输出声音且未被独占）。",
                ex);
        }
    }

    private static string? ExtractEndpointId(string? id) =>
        id?.StartsWith(RenderPrefix, StringComparison.OrdinalIgnoreCase) == true
            ? id[RenderPrefix.Length..] : null;

    private static string? GetDefaultId(MMDeviceEnumerator enumerator)
    {
        try
        {
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return device.ID;
        }
        catch (Exception)
        {
            return null;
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
