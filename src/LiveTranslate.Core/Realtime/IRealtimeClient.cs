using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Realtime;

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

// 保持原百炼客户端独立，无需改变其公共接口。
internal sealed class BailianAdapter(RealtimeClientOptions options) : IRealtimeClient
{
    private readonly BailianRealtimeClient _inner = new(options);

    public string? SessionId => _inner.SessionId;
    public string? NegotiatedModel => _inner.NegotiatedModel;
    public RealtimeConnectionState State => _inner.State;
    public bool IsConnected => _inner.IsConnected;
    public event Action<RealtimeEvent>? EventReceived
    {
        add => _inner.EventReceived += value;
        remove => _inner.EventReceived -= value;
    }
    public event Action<StatusChangedInfo>? StatusChanged
    {
        add => _inner.StatusChanged += value;
        remove => _inner.StatusChanged -= value;
    }
    public event Action<ConnectionClosedInfo>? Closed
    {
        add => _inner.Closed += value;
        remove => _inner.Closed -= value;
    }
    public event Action<byte[]>? TranslatedAudio
    {
        add => _inner.TranslatedAudio += value;
        remove => _inner.TranslatedAudio -= value;
    }
    public Task ConnectAsync(CancellationToken token) => _inner.ConnectAsync(token);
    public Task SendAudioAsync(byte[] pcm, int length, CancellationToken token) => _inner.SendAudioAsync(pcm, length, token);
    public Task<bool> FinishAsync(CancellationToken token) => _inner.FinishAsync(token);
    // 百炼的正常关闭会自动发送 session.finish 并等待确认。
    public Task CloseWithoutFinishAsync() => _inner.AbortAsync();
    public Task CloseGracefullyAsync() => _inner.CloseGracefullyAsync();
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
