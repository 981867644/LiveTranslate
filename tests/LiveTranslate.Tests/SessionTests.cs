using System.Threading.Channels;
using LiveTranslate.Core;
using LiveTranslate.Core.Audio;
using LiveTranslate.Core.Captions;
using LiveTranslate.Core.Protocol;
using LiveTranslate.Core.Realtime;
using NAudio.Wave;

namespace LiveTranslate.Tests;

public class SessionTests
{
    private static AppSettings Settings() => new()
    {
        UseTrtc = true, TrtcAppId = "1", TrtcSdkKey = "test", TrtcSecretKey = "test",
        TrtcSecretId = "test", SourceLanguage = "en", TargetLanguage = "zh"
    };

    [Fact]
    public async Task ReconnectReopensCaptureAndSwitchKeepsClient()
    {
        var frames = Channel.CreateUnbounded<(Client Client, byte[] Data)>();
        var devices = new List<Source>();
        var clients = new List<Client>();
        var settings = Settings();
        await using var session = new TranslationSession(settings, new CaptionStore(), options =>
        {
            var client = new Client(frames.Writer, options.Target);
            clients.Add(client);
            return client;
        }, id =>
        {
            var device = new Source(id, (byte)(devices.Count + 1));
            devices.Add(device);
            return device;
        }, _ => { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        async Task<Client> ReadFrame(byte expected)
        {
            while (true)
            {
                var (client, data) = await frames.Reader.ReadAsync(timeout.Token);
                if (data[0] == 0) continue; // 静音补帧
                Assert.Equal(RealtimeProtocol.InputChunkBytes, data.Length);
                Assert.Equal(expected, data[0]);
                return client;
            }
        }

        session.Start();
        var first = await ReadFrame(1);
        settings.TargetLanguage = "fr";
        first.Disconnect();
        var second = await ReadFrame(2);
        Assert.NotSame(first, second);
        Assert.Equal("zh", second.Target);
        Assert.True(first.Disposed);
        Assert.True(devices[0].Disposed);

        session.SelectDevice(new("render:another", "speaker", false));
        Assert.Same(second, await ReadFrame(3));
        Assert.Equal("render:another", devices[2].DisplayName);
        session.Stop();
        await session.WaitForIdleAsync(2000);
        Assert.Equal(SessionPhase.Idle, session.Phase);
        Assert.Equal(2, clients.Count);
        Assert.All(devices, source => Assert.True(source.Disposed));
        Assert.True(second.Disposed);
        Assert.False(second.Finished);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopDuringHandshakeOrBackoffReleasesSourceAndDoesNotRetry(bool fail)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source(null, 0);
        var client = new Client(Channel.CreateUnbounded<(Client, byte[])>().Writer, "zh")
        {
            Connect = token =>
            {
                if (fail) throw new RealtimeConnectionException("test failure", null);
                reached.TrySetResult();
                return Task.Delay(Timeout.Infinite, token);
            }
        };
        var attempts = 0;
        await using var session = new TranslationSession(Settings(), new CaptionStore(),
            _ => { attempts++; return client; }, _ => source, _ => { });
        session.Notice += _ => reached.TrySetResult();
        session.Start();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Stop();
        await session.WaitForIdleAsync(2000);
        Assert.Equal(SessionPhase.Idle, session.Phase);
        Assert.Null(session.GetStatus().Error);
        Assert.True(source.Disposed);
        Assert.True(client.Disposed);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task InvalidConfigurationDoesNotOpenAnAudioDevice()
    {
        var settings = Settings();
        settings.TrtcSecretKey = "";
        var opened = false;
        await using var session = new TranslationSession(settings, new CaptionStore(), null,
            _ => { opened = true; return new Source(null, 0); }, _ => { });
        session.Start();
        Assert.False(opened);
        Assert.Equal(SessionPhase.Idle, session.Phase);
        Assert.Contains("SecretKey", session.GetStatus().Error);
    }

    [Fact]
    public async Task SwitchingProviderRetainsLanguageAndChoosesMatchingClient()
    {
        var settings = Settings();
        settings.SwitchProvider((int)TranslationProvider.Doubao);
        settings.DoubaoKey = "test";
        settings.SourceLanguage = "zhen";
        settings.TargetLanguage = "zhen";
        var factory = RealtimeClientFactory.Prepare(settings, null);
        settings.SwitchProvider((int)TranslationProvider.Trtc);
        Assert.Equal("en", settings.SourceLanguage);
        Assert.Equal("zh", settings.TargetLanguage);
        await using var client = factory();
        Assert.IsType<DoubaoRealtimeClient>(client);
        settings.SwitchProvider((int)TranslationProvider.Doubao);
        Assert.Equal("zhen", settings.SourceLanguage);
        Assert.Equal("zhen", settings.TargetLanguage);
    }

    private sealed class Source(string? id, byte sample) : IAudioSource
    {
        public string DisplayName => id ?? "default";
        public WaveFormat Format { get; } = new(16000, 16, 1);
        public int Channels => 1;
        public bool Disposed { get; private set; }
        public event Action<byte[]>? DataAvailable;
        public event Action<Exception>? CaptureStopped { add { } remove { } }
        public void Start() => DataAvailable?.Invoke([sample, 0]);
        public void Stop() { }
        public void Dispose() => Disposed = true;
    }

    private sealed class Client(ChannelWriter<(Client, byte[])> frames, string target) : IRealtimeClient
    {
        public Func<CancellationToken, Task>? Connect { get; init; }
        public string Target => target;
        public bool Disposed { get; private set; }
        public bool Finished { get; private set; }
        public string SessionId => "test";
        public string NegotiatedModel => "test";
        public RealtimeConnectionState State { get; private set; }
        public bool IsConnected => State == RealtimeConnectionState.Ready;
        public event Action<ConnectionClosedInfo>? Closed;
        public event Action<RealtimeEvent>? EventReceived { add { } remove { } }
        public event Action<StatusChangedInfo>? StatusChanged { add { } remove { } }
        public event Action<byte[]>? TranslatedAudio { add { } remove { } }

        public void Disconnect()
        {
            State = RealtimeConnectionState.Closed;
            Closed?.Invoke(new(State, null, null, false, "test disconnect"));
        }

        public Task ConnectAsync(CancellationToken token)
        {
            if (Connect != null) return Connect(token);
            State = RealtimeConnectionState.Ready;
            return Task.CompletedTask;
        }

        public Task SendAudioAsync(byte[] pcm, int length, CancellationToken token) =>
            frames.WriteAsync((this, pcm[..length]), token).AsTask();

        public Task<bool> FinishAsync(CancellationToken token)
        {
            Finished = true;
            return Task.FromResult(true);
        }

        public Task CloseGracefullyAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
