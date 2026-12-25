using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace LiveTranslate.Core.Audio;

public sealed class AudioDeviceMonitor : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator _devices = new();
    private readonly Action _changed;

    public AudioDeviceMonitor(Action changed)
    {
        _changed = changed;
        _devices.RegisterEndpointNotificationCallback(this);
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => _changed();
    public void OnDeviceAdded(string deviceId) => _changed();
    public void OnDeviceRemoved(string deviceId) => _changed();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia) _changed();
    }

    public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }

    public void Dispose()
    {
        _devices.UnregisterEndpointNotificationCallback(this);
        _devices.Dispose();
    }
}
