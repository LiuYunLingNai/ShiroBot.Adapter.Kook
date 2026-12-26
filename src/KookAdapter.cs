using System.Net.WebSockets;
using System.Text.Json;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Adapter.Kook;

[BotAdapter("kook", Name = "KOOK", Version = "1.0.0")]
public sealed partial class KookAdapter : IBotAdapter, IEventService, IMessageService, IUserService, IChannelService, IFileService, IKookApi
{
    private readonly SemaphoreSlim lifecycle = new(1);
    private KookRuntime? current;
    private readonly KookApi? providedApi;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>>? connectSocket;
    public KookAdapter() { }
    internal KookAdapter(KookApi api, Func<Uri, CancellationToken, Task<WebSocket>> connectSocket)
    {
        providedApi = api;
        this.connectSocket = connectSocket;
    }
    public IConfigContext Config { get; set; } = null!;
    public IConsoleLogger Logger { get; set; } = null!;
    public string Platform => KookMapper.Platform;
    public IMessageService Message => this;
    public IChannelService Channel => this;
    public IUserService User => this;
    public IEventService Event => this;
    public event Func<BotEvent, Task>? EventReceived;
    private KookRuntime Runtime => current ?? throw new InvalidOperationException("KOOK adapter is not connected.");

    public async Task StartAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (current is not null) return;
            var settings = Config.Load<KookConfig>();
            if (string.IsNullOrWhiteSpace(settings.Token))
                throw new InvalidOperationException("请先在适配器实例配置中填写 KOOK Bot Token。");
            var runtime = new KookRuntime(settings, PublishAsync, text => Logger.Warning(text), providedApi, connectSocket);
            current = runtime;
            try
            {
                await runtime.StartAsync().ConfigureAwait(false);
                Logger.Success($"KOOK connected as {runtime.Self.Id}.");
            }
            catch
            {
                current = null;
                await runtime.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var runtime = current;
            current = null;
            if (runtime is not null) await runtime.DisposeAsync().ConfigureAwait(false);
        }
        finally { lifecycle.Release(); }
    }

    private async Task PublishAsync(BotEvent payload)
    {
        var handlers = EventReceived;
        if (handlers is null) return;
        foreach (Func<BotEvent, Task> handler in handlers.GetInvocationList())
            await handler(payload).ConfigureAwait(false);
    }

    public Task<JsonElement> RequestAsync(HttpMethod method, string endpoint,
        IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default) =>
        Runtime.Api.RequestAsync(method, endpoint, parameters, cancellationToken);

    internal sealed class KookRuntime : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Func<BotEvent, Task> publish;
        private readonly KookConfig settings;
        private readonly Action<string> warning;
        private readonly Func<Uri, CancellationToken, Task<WebSocket>>? connectSocket;
        private Task? pump;
        private readonly Lock cacheLock = new();
        private readonly Dictionary<(ChannelType, string, string), MessageEvent> cache = [];
        private readonly Queue<(ChannelType, string, string)> order = [];
        internal Dictionary<string, string> ChatCodes { get; } = [];
        internal Lock ChatLock { get; } = new();
        internal KookApi Api { get; }
        internal KookMedia Media { get; }
        internal User Self { get; private set; } = new("");

        internal KookRuntime(KookConfig settings, Func<BotEvent, Task> publish, Action<string> warning,
            KookApi? api = null, Func<Uri, CancellationToken, Task<WebSocket>>? connectSocket = null)
        {
            this.settings = settings;
            this.publish = publish;
            this.warning = warning;
            this.connectSocket = connectSocket;
            Api = api ?? new KookApi(settings.Token.Trim(), settings.RequestTimeoutSeconds);
            Media = new KookMedia(Api, settings.MaxUploadMegabytes);
        }

        internal async Task StartAsync()
        {
            Self = KookMapper.User(await Api.RequestAsync(HttpMethod.Get, "user/me", cancellationToken: stop.Token).ConfigureAwait(false));
            Json.RequireId(Self.Id);
            var gateway = new KookGateway(async ct =>
            {
                var result = await Api.RequestAsync(HttpMethod.Get, "gateway/index", new Dictionary<string, object?> { ["compress"] = 0 }, ct).ConfigureAwait(false);
                return result.Text("url");
            }, ReceiveAsync, warning, connectSocket);
            WebSocket socket = await gateway.OpenAsync(stop.Token).ConfigureAwait(false);
            pump = gateway.RunAsync(socket, stop.Token);
        }

        internal void Cache(MessageEvent message)
        {
            var key = (message.Channel.Type, message.Channel.Id, message.MessageId);
            lock (cacheLock)
            {
                if (!cache.ContainsKey(key)) order.Enqueue(key);
                cache[key] = message;
                if (order.Count > 2048) cache.Remove(order.Dequeue());
            }
        }

        internal MessageEvent? Find(Channel channel, string id)
        {
            lock (cacheLock) return cache.GetValueOrDefault((channel.Type, channel.Id, id));
        }

        internal async Task ReceiveAsync(JsonElement data)
        {
            BotEvent? mapped;
            if (data.Number("type") == 255)
            {
                var direct = data.Text("channel_type") == "PERSON";
                mapped = KookMapper.SystemEvent(data, Self.Id, (peer, id) => Find(
                    new Channel(peer, direct ? ChannelType.Direct : ChannelType.Group), id));
                if (mapped is MessageDeletedEvent deleted)
                    lock (cacheLock) cache.Remove((deleted.Channel.Type, deleted.Channel.Id, deleted.MessageId));
            }
            else if (data.Text("channel_type") is "GROUP" or "PERSON")
            {
                var message = KookMapper.Message(data, Self.Id);
                if (message.Sender.Id == Self.Id || (settings.IgnoreBots && message.Sender.IsBot)) return;
                Cache(message);
                if (message.IsDirect && data.Field("extra").Text("code") is { Length: > 0 } code)
                    lock (ChatLock)
                    {
                        if (ChatCodes.Count >= 2048) ChatCodes.Clear();
                        ChatCodes[message.Channel.Id] = code;
                    }
                mapped = message;
            }
            else mapped = new PlatformEvent { Platform = KookMapper.Platform, SelfId = Self.Id, Kind = "unknown", Raw = data.Clone() };
            if (mapped is not null) await publish(mapped).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try { if (pump is not null) await pump.ConfigureAwait(false); }
            finally
            {
                Api.Dispose();
                Media.Dispose();
                stop.Dispose();
            }
        }
    }
}
