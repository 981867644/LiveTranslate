using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Realtime;

public enum RealtimeConnectionState
{
    Disconnected,
    Connecting,
    Configuring,
    Ready,
    Finishing,
    Closed,
}

public sealed record ConnectionClosedInfo(RealtimeConnectionState State, int? CloseStatus, string? CloseDescription, bool Clean, string? Error);

public sealed record StatusChangedInfo(RealtimeConnectionState State, string Detail);

public interface IRealtimeClient : IAsyncDisposable
{
    string? SessionId { get; }
    string? NegotiatedModel { get; }
    RealtimeConnectionState State { get; }
    bool IsConnected { get; }
    event Action<RealtimeEvent>? EventReceived;
    event Action<StatusChangedInfo>? StatusChanged;
    event Action<ConnectionClosedInfo>? Closed;
    event Action<byte[]>? TranslatedAudio;
    Task ConnectAsync(CancellationToken token);
    Task SendAudioAsync(byte[] pcm, int length, CancellationToken token);
    Task<bool> FinishAsync(CancellationToken token);
    Task CloseGracefullyAsync();
    Task CloseWithoutFinishAsync() => CloseGracefullyAsync();
}
