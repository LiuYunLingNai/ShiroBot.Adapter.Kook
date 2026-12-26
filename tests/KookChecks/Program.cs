using System.IO.Compression;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ShiroBot.Adapter.Kook;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

var checks = 0;
void Check(bool result, string label)
{
    if (!result) throw new Exception("FAILED " + label);
    checks++;
}
async Task Throws<T>(Func<Task> action, string label) where T : Exception
{
    try { await action(); }
    catch (T) { checks++; return; }
    throw new Exception("FAILED " + label);
}
JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
HttpResponseMessage Ok(string data) => new(HttpStatusCode.OK)
{
    Content = new StringContent("{\"code\":0,\"data\":" + data + "}", Encoding.UTF8, "application/json")
};
var requests = new List<(string Path, string Body)>();
var handler = new FakeHttp(async (request, cancellation) =>
{
    Check(request.Headers.Authorization?.Scheme == "Bot" && request.Headers.Authorization.Parameter == "fixture-token", "Bot authentication");
    requests.Add((request.RequestUri!.PathAndQuery, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellation)));
    return Ok("{\"id\":\"9007199254740993\"}");
});
using (var api = new KookApi("fixture-token", 5, new HttpClient(handler)))
{
    var data = await api.RequestAsync(HttpMethod.Get, "user/view", new Dictionary<string, object?> { ["user_id"] = "9007199254740993", ["guild_id"] = "a&b" });
    Check(data.Text("id") == "9007199254740993", "IDs preserve precision");
    Check(requests[0].Path.Contains("guild_id=a%26b"), "query encoding");
    await Throws<ArgumentException>(() => api.RequestAsync(HttpMethod.Get, "https://example.invalid"), "reject external authenticated endpoint");
    await Throws<NotSupportedException>(() => api.RequestAsync(HttpMethod.Delete, "user/view"), "reject unsupported method");
}
var retries = 0;
using (var api = new KookApi("test", 5, new HttpClient(new FakeHttp((_, _) =>
{
    retries++;
    if (retries > 1) return Task.FromResult(Ok("{}"));
    var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
    response.Headers.Add("X-Rate-Limit-Reset", "0.001");
    return Task.FromResult(response);
}))))
{
    await api.RequestAsync(HttpMethod.Post, "message/create");
    Check(retries == 2, "429 retry after explicit rejection");
}
var failures = 0;
using (var api = new KookApi("test", 5, new HttpClient(new FakeHttp((_, _) =>
{
    failures++;
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
}))))
{
    await Throws<KookApiException>(() => api.RequestAsync(HttpMethod.Post, "message/create"), "HTTP errors reported");
    Check(failures == 1, "no duplicate send on server failure");
}
using (var api = new KookApi("test", 1, new HttpClient(new FakeHttp(async (_, ct) =>
{
    await Task.Delay(Timeout.Infinite, ct);
    return Ok("{}");
}))))
{
    await Throws<OperationCanceledException>(() => api.RequestAsync(HttpMethod.Get, "user/me"), "API deadline cancels slow transport");
}
using (var api = new KookApi("test", 5, new HttpClient(new FakeHttp((_, _) => Task.FromResult(
    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":40100,\"message\":\"fixture-token\"}") })))))
{
    try { await api.RequestAsync(HttpMethod.Get, "user/me"); throw new Exception("Expected API rejection"); }
    catch (KookApiException error) { Check(!error.ToString().Contains("fixture-token"), "errors exclude token and response body"); }
}

var groupData = Parse("""
{"channel_type":"GROUP","type":9,"target_id":"chan","author_id":"100","msg_id":"msg",
 "msg_timestamp":1700000000123,"content":"hello(met)99(met) world(met)all(met)",
 "extra":{"guild_id":"guild","channel_name":"general","author":{"id":"100","username":"Alice","nickname":"Ali"},
 "quote":{"id":"quoted","content":"previous"}}}
""");
var mapped = KookMapper.Message(groupData, "self");
Check(mapped.Channel.Id == "chan" && mapped.Channel.GuildId == "guild", "channel and guild are distinct");
Check(mapped.Sender.Id == "100" && mapped.Member?.Nick == "Ali", "sender mapping");
Check(mapped.HasMention("99") && mapped.HasMentionAll(), "mentions mapped");
Check(mapped.GetQuote()?.MessageId == "quoted", "quote mapped");
Check(mapped.Timestamp.ToUnixTimeMilliseconds() == 1700000000123, "millisecond timestamp");
Check(((JsonElement)mapped.Raw!).GetProperty("extra").GetProperty("guild_id").GetString() == "guild", "original payload retained");
var dm = KookMapper.Message(Parse("""
{"channel_type":"PERSON","type":1,"target_id":"self","author_id":"peer","content":"hello","msg_id":"direct"}
"""), "self");
Check(dm.Channel == Channel.Direct("peer"), "direct channel uses peer ID");
foreach (var type in new[] { 2, 3, 4, 8, 10, 19 })
{
    var segments = KookMapper.Segments(type, "https://example.invalid/media", default, default);
    Check(segments.Count == 1 && (type is 10 or 19 ? segments[0] is RawSegment : segments[0] is ResourceSegment), "media and unknown mapping " + type);
}
var deleted = KookMapper.SystemEvent(Parse("""
{"channel_type":"GROUP","target_id":"guild","type":255,"extra":{"type":"deleted_message","body":{"channel_id":"chan","msg_id":"msg"}}}
"""), "self", (_, _) => mapped);
Check(deleted is MessageDeletedEvent { MessageId: "msg", Channel.Id: "chan" }, "delete event");
var edited = KookMapper.SystemEvent(Parse("""
{"channel_type":"GROUP","target_id":"guild","msg_timestamp":1700000000223,"type":255,
 "extra":{"type":"updated_message","body":{"channel_id":"chan","msg_id":"msg","content":"changed"}}}
"""), "self", (_, _) => mapped);
Check(edited is MessageEditedEvent { Sender.Id: "100" }, "edited sender recovered from bounded cache");
var unknown = KookMapper.SystemEvent(Parse("""
{"type":255,"extra":{"type":"message_btn_click","body":{"value":"button"}}}
"""), "self", (_, _) => null);
Check(unknown is PlatformEvent { Kind: "message_btn_click" }, "platform event preserved");
var text = await KookOutgoing.PrepareAsync([new TextSegment("(met)all(met)"), new MentionSegment("123")], Upload, default);
Check(text.Type == 9 && text.Content == "\\(met\\)all\\(met\\)(met)123(met)", "literal text and explicit mention separated");
var mixed = await KookOutgoing.PrepareAsync([new TextSegment("first"), new ImageSegment("https://example.invalid/image"), new TextSegment("last"), new QuoteSegment("quote")], Upload, default);
var card = Parse(mixed.Content)[0].GetProperty("modules");
Check(mixed.Type == 10 && mixed.Quote == "quote" && card.GetArrayLength() == 3, "mixed media remains one ordered card");
Check(card[0].GetProperty("text").GetProperty("content").GetString() == "first" && card[2].GetProperty("text").GetProperty("content").GetString() == "last", "segment order retained");
await Throws<ArgumentException>(() => KookOutgoing.PrepareAsync([new QuoteSegment("quote")], Upload, default), "quote-only rejected");
await Throws<ArgumentException>(() => KookOutgoing.PrepareAsync([new MentionSegment("all")], Upload, default), "user mention cannot inject all");
await Throws<NotSupportedException>(() => KookOutgoing.PrepareAsync([new RawSegment("qq", "json", "{}")], Upload, default), "unsupported platform rejected");
await Throws<ArgumentException>(() => KookOutgoing.PrepareAsync([new TextSegment(new string('a', 8001))], Upload, default), "oversized content rejected");
var emoji = await KookOutgoing.PrepareAsync([new EmojiSegment("123") { Name = "custom" }, new EmojiSegment(":smile:")], Upload, default);
Check(emoji.Content == "(emj)custom(emj)[123]:smile:", "custom and built-in emoji syntax");
var rawCard = await KookOutgoing.PrepareAsync([new RawSegment("kook", "card", "[{\"type\":\"card\",\"modules\":[]}]")], Upload, default);
Check(rawCard.Type == 10, "native card pass-through");

var uploaded = 0;
using (var api = new KookApi("upload-token", 5, new HttpClient(new FakeHttp(async (request, ct) =>
{
    uploaded++;
    Check(request.Headers.Authorization?.Parameter == "upload-token", "asset API authenticated");
    Check(request.Content is MultipartFormDataContent, "multipart asset upload");
    Check((await request.Content!.ReadAsStringAsync(ct)).Contains("file"), "upload field name");
    return Ok("{\"url\":\"https://img.kookapp.cn/owned.png\"}");
}))))
using (var media = new KookMedia(api, 1, new HttpClient(new FakeHttp((request, _) =>
{
    Check(request.Headers.Authorization is null, "no Bot token sent to resource host");
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
}))))
{
    var url = await media.UploadAsync("https://example.invalid/media", "sample.png", default);
    Check(url.EndsWith("owned.png"), "upload URL returned");
    await media.UploadAsync(url, "sample.png", default);
    Check(uploaded == 1, "already-owned uploads reused per instance");
    await Throws<ArgumentException>(() => media.UploadAsync("relative.png", null, default), "relative media path rejected");
    await Throws<ArgumentException>(() => media.UploadAsync("data:text/plain,hello", null, default), "non-base64 data URI rejected");
    await Throws<InvalidDataException>(() => media.UploadAsync("base64://" + new string('A', 2000000), null, default), "base64 size bound before decode");
}

var sequences = new List<long>();
var gateway = new KookGateway(_ => Task.FromResult("wss://example.invalid/"), data =>
{
    sequences.Add(data.Number("order"));
    return Task.CompletedTask;
}, _ => { });
await gateway.AcceptEventAsync(Parse("{\"s\":0,\"sn\":2,\"d\":{\"order\":2}}"), default);
Check(gateway.LastSequence == 0, "out of order waits for missing event");
await gateway.AcceptEventAsync(Parse("{\"s\":0,\"sn\":1,\"d\":{\"order\":1}}"), default);
Check(sequences.SequenceEqual([1L, 2L]) && gateway.LastSequence == 2, "sequence buffer flushes in order");
await gateway.AcceptEventAsync(Parse("{\"s\":0,\"sn\":1,\"d\":{\"order\":1}}"), default);
Check(sequences.Count == 2, "replayed event deduplicated");
gateway.ResetSession();
Check(gateway.LastSequence == 0, "server reconnect resets sequence");
var endpoint = KookGateway.BuildEndpoint("wss://example.invalid/gateway?compress=0", "a&b", 12);
Check(endpoint.Query.Contains("sn=12") && endpoint.Query.Contains("session_id=a%26b"), "resume parameters encoded");
await Throws<InvalidDataException>(() => Task.FromResult(KookGateway.BuildEndpoint("ws://example.invalid", null, 0)), "insecure gateway rejected");
using (var socket = new FakeSocket())
{
    socket.Push("{\"s\":1,\"d\":{\"code\":0,\"session_id\":\"new-session\"}}");
    var connection = new KookGateway(_ => Task.FromResult("wss://example.invalid/"), _ => Task.CompletedTask, _ => { },
        (_, _) => Task.FromResult<WebSocket>(socket));
    Check(ReferenceEquals(await connection.OpenAsync(default), socket), "HELLO opens session");
}
using (var socket = new FakeSocket())
{
    socket.Push("{\"s\":1,\"d\":{\"code\":40101}}");
    var connection = new KookGateway(_ => Task.FromResult("wss://example.invalid/"), _ => Task.CompletedTask, _ => { },
        (_, _) => Task.FromResult<WebSocket>(socket));
    await Throws<InvalidDataException>(() => connection.OpenAsync(default), "invalid HELLO rejected");
}
using (var socket = new FakeSocket())
{
    using var bytes = new MemoryStream();
    using (var zipper = new ZLibStream(bytes, CompressionLevel.Fastest, true)) zipper.Write(Encoding.UTF8.GetBytes("{\"s\":3}"));
    socket.Push(bytes.ToArray(), WebSocketMessageType.Binary);
    Check((await KookGateway.ReadFrameAsync(socket, default)).Number("s") == 3, "compressed gateway data supported");
}
using (var socket = new FakeSocket())
{
    var seenPing = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    socket.OnSend = frame =>
    {
        if (frame.Number("s") == 2)
        {
            socket.Push("{\"s\":3}");
            seenPing.TrySetResult(frame.Number("sn"));
        }
    };
    var connection = new KookGateway(_ => Task.FromResult("wss://example.invalid/"), _ => Task.CompletedTask,
        _ => { }, heartbeatInterval: TimeSpan.FromMilliseconds(5));
    await connection.AcceptEventAsync(Parse("{\"s\":0,\"sn\":1,\"d\":{}}"), default);
    using var stop = new CancellationTokenSource();
    var running = connection.RunAsync(socket, stop.Token);
    Check(await seenPing.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 1, "heartbeat includes last processed sequence");
    await stop.CancelAsync();
    await running.WaitAsync(TimeSpan.FromSeconds(2));
    Check(socket.State != WebSocketState.Open, "heartbeat shutdown is cancellable");
}
using (var socket = new FakeSocket())
{
    socket.Push("{\"s\":1,\"d\":{\"code\":0,\"session_id\":\"sid\"}}");
    socket.Push("{\"s\":5,\"d\":{\"code\":40107}}");
    var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var connection = new KookGateway(_ => Task.FromResult("wss://example.invalid/"), _ => Task.CompletedTask,
        _ => requested.TrySetResult(), (_, _) => Task.FromResult<WebSocket>(socket));
    await connection.AcceptEventAsync(Parse("{\"s\":0,\"sn\":1,\"d\":{}}"), default);
    var opened = await connection.OpenAsync(default);
    using var stop = new CancellationTokenSource();
    var running = connection.RunAsync(opened, stop.Token);
    await requested.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(connection.LastSequence == 0, "RECONNECT signal clears old session sequence");
    await stop.CancelAsync();
    await running.WaitAsync(TimeSpan.FromSeconds(2));
}
using (var socket = new FakeSocket())
{
    socket.Push("{\"s\":0,\"sn\":1,\"d\":{\"text\":\"" + new string('x', 20000) + "\"}}");
    var frame = await KookGateway.ReadFrameAsync(socket, default);
    Check(frame.Field("d").Text("text").Length == 20000, "fragmented WebSocket frame reassembled");
}
await CheckLifecycle();
Console.WriteLine($"KOOK checks passed ({checks} assertions). No real token or platform messages were used.");
return;

Task<string> Upload(string value, string? fileName, CancellationToken cancellation) =>
    Task.FromResult("https://img.kookapp.cn/uploaded");

async Task CheckLifecycle()
{
    var socket = new FakeSocket();
    socket.Push("{\"s\":1,\"d\":{\"code\":0,\"session_id\":\"session\"}}");
    var historyCalls = new List<string>();
    var api = new KookApi("test", 5, new HttpClient(new FakeHttp(async (request, ct) =>
    {
        var path = request.RequestUri!.AbsolutePath;
        historyCalls.Add(path);
        return path switch
        {
            "/api/v3/user/me" => Ok("{\"id\":\"self\",\"username\":\"Bot\",\"bot\":true}"),
            "/api/v3/gateway/index" => Ok("{\"url\":\"wss://example.invalid/?compress=0\"}"),
            "/api/v3/message/create" => Ok("{\"msg_id\":\"sent\",\"msg_timestamp\":1700000000000}"),
            "/api/v3/direct-message/create" => Ok("{\"msg_id\":\"dm-sent\"}"),
            "/api/v3/user-chat/create" => Ok("{\"code\":\"private-code\"}"),
            "/api/v3/direct-message/view" => Ok("{\"id\":\"dm-read\",\"author_id\":\"peer\",\"type\":1,\"content\":\"history\"}"),
            _ => throw new Exception("Unexpected endpoint " + path + await request.Content!.ReadAsStringAsync(ct))
        };
    })));
    var adapter = new KookAdapter(api, (_, _) => Task.FromResult<WebSocket>(socket))
    {
        Config = ConfigProxy.Create(),
        Logger = new TestLogger()
    };
    IBotAdapter contract = adapter;
    Check(contract.Platform == "kook" && contract.Message is not null && contract.Event is not null &&
        contract.Channel is not null && contract.User is not null, "adapter contract services");
    Check(contract.GetExtension<IKookApi>() is not null && contract.GetExtension<IFileService>() is not null, "optional native and upload APIs");
    var arrived = new TaskCompletionSource<MessageEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
    adapter.EventReceived += payload => { if (payload is MessageEvent message) arrived.TrySetResult(message); return Task.CompletedTask; };
    await adapter.StartAsync();
    await adapter.StartAsync();
    Check(historyCalls.Count(path => path.EndsWith("user/me")) == 1, "duplicate start does not duplicate connection");
    socket.Push("{\"s\":0,\"sn\":1,\"d\":" + groupData.GetRawText() + "}");
    var received = await arrived.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(received.Channel.Id == "chan" && received.SelfId == "self", "WebSocket event reaches SDK subscribers");
    var sent = await adapter.SendMessageAsync(Channel.Group("chan"), [new TextSegment("reply")]);
    Check(sent.MessageId == "sent", "channel send result");
    var dmSent = await adapter.SendMessageAsync(Channel.Direct("peer"), [new TextSegment("reply")]);
    Check(dmSent.MessageId == "dm-sent", "private send endpoint");
    var history = await adapter.GetMessageAsync(Channel.Direct("peer"), "dm-read");
    Check(history?.Channel.Id == "peer" && history.GetPlainText() == "history", "private history resolves chat code and peer");
    var started = DateTime.UtcNow;
    await adapter.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
    await adapter.StopAsync();
    Check(DateTime.UtcNow - started < TimeSpan.FromSeconds(2) && socket.State != WebSocketState.Open, "stop cancels receive and heartbeat and disposes socket");
    await Throws<InvalidOperationException>(() => adapter.GetSelfAsync(), "stopped adapter does not report connected identity");
}

sealed class FakeHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request, cancellationToken);
}

public class ConfigProxy : DispatchProxy
{
    public static IConfigContext Create() => Create<IConfigContext, ConfigProxy>();
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method?.Name == "Load" ? new KookConfig { Token = "test" } : throw new NotSupportedException();
}

sealed class TestLogger : IConsoleLogger
{
    public bool IsEnabled { get; set; }
    public void Log(string value) { }
    public void Info(string value) { }
    public void Success(string value) { }
    public void Warning(string value) { }
    public void Error(string value) { }
}

sealed class FakeSocket : WebSocket
{
    private readonly System.Threading.Channels.Channel<(byte[], WebSocketMessageType)> incoming =
        System.Threading.Channels.Channel.CreateUnbounded<(byte[], WebSocketMessageType)>();
    private WebSocketState state = WebSocketState.Open;
    private (byte[] Data, WebSocketMessageType Type)? current;
    private int offset;
    internal Action<JsonElement>? OnSend { get; set; }
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => state;
    public override string? SubProtocol => null;
    internal void Push(string text) => Push(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text);
    internal void Push(byte[] bytes, WebSocketMessageType type) => incoming.Writer.TryWrite((bytes, type));
    public override void Abort() => state = WebSocketState.Aborted;
    public override void Dispose() => state = WebSocketState.Closed;
    public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken cancellation) { Dispose(); return Task.CompletedTask; }
    public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken cancellation) { Dispose(); return Task.CompletedTask; }
    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        current ??= await incoming.Reader.ReadAsync(cancellationToken);
        var payload = current.Value;
        var count = Math.Min(buffer.Count, payload.Data.Length - offset);
        payload.Data.AsMemory(offset, count).CopyTo(buffer.AsMemory());
        offset += count;
        var end = offset == payload.Data.Length;
        if (end) { current = null; offset = 0; }
        return new WebSocketReceiveResult(count, payload.Type, end);
    }
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken cancellation)
    {
        using var frame = JsonDocument.Parse(buffer.AsMemory());
        OnSend?.Invoke(frame.RootElement);
        return Task.CompletedTask;
    }
}
