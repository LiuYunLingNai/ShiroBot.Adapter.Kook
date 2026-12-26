using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ShiroBot.Adapter.Kook;

internal sealed class KookGateway(
    Func<CancellationToken, Task<string>> gateway,
    Func<JsonElement, Task> publish,
    Action<string> warning,
    Func<Uri, CancellationToken, Task<WebSocket>>? connect = null,
    TimeSpan? heartbeatInterval = null)
{
    private readonly SortedDictionary<long, JsonElement> pending = [];
    private readonly SemaphoreSlim sendLock = new(1);
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> connectSocket = connect ?? ConnectAsync;
    private string? session;
    private string? address;
    private long lastSequence;
    private TaskCompletionSource pong = NewPong();
    internal long LastSequence => Interlocked.Read(ref lastSequence);

    internal async Task<WebSocket> OpenAsync(CancellationToken cancellationToken)
    {
        address ??= await gateway(cancellationToken).ConfigureAwait(false);
        var endpoint = BuildEndpoint(address, session, LastSequence);
        WebSocket? socket = null;
        try
        {
            socket = await connectSocket(endpoint, cancellationToken).ConfigureAwait(false);
            using var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            helloTimeout.CancelAfter(TimeSpan.FromSeconds(6));
            var hello = await ReadFrameAsync(socket, helloTimeout.Token).ConfigureAwait(false);
            if (hello.Number("s", -1) != 1 || hello.Field("d").Number("code", -1) != 0)
                throw new InvalidDataException("KOOK gateway HELLO was rejected.");
            var id = hello.Field("d").Text("session_id");
            if (id.Length == 0) throw new InvalidDataException("KOOK HELLO has no session ID.");
            session = id;
            return socket;
        }
        catch
        {
            socket?.Dispose();
            throw;
        }
    }

    internal async Task RunAsync(WebSocket first, CancellationToken cancellationToken)
    {
        WebSocket? socket = first;
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                socket ??= await OpenAsync(cancellationToken).ConfigureAwait(false);
                failures = 0;
                await RunSessionAsync(socket, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                warning($"KOOK gateway disconnected ({error.GetType().Name}); reconnecting.");
            }
            finally
            {
                socket?.Abort();
                socket?.Dispose();
                socket = null;
            }
            if (cancellationToken.IsCancellationRequested) break;
            failures++;
            if (failures >= 2) ResetSession();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(failures, 6)))), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    private async Task RunSessionAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var receiving = ReceiveLoopAsync(socket, sessionStop.Token);
        var heartbeat = HeartbeatAsync(socket, sessionStop.Token);
        try
        {
            var completed = await Task.WhenAny(receiving, heartbeat).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
        }
        finally
        {
            await sessionStop.CancelAsync().ConfigureAwait(false);
            socket.Abort();
            try { await Task.WhenAll(receiving, heartbeat).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var frame = await ReadFrameAsync(socket, cancellationToken).ConfigureAwait(false);
            switch (frame.Number("s", -1))
            {
                case 0:
                    await AcceptEventAsync(frame, cancellationToken).ConfigureAwait(false);
                    break;
                case 3:
                    pong.TrySetResult();
                    break;
                case 5:
                    ResetSession();
                    throw new WebSocketException("KOOK requested a fresh session.");
                case 6:
                    if (frame.Field("d").Text("session_id") is { Length: > 0 } id) session = id;
                    break;
            }
        }
    }

    internal async Task AcceptEventAsync(JsonElement frame, CancellationToken cancellationToken)
    {
        var sequence = frame.Number("sn");
        if (sequence <= LastSequence) return;
        if (pending.Count >= 256 && !pending.ContainsKey(sequence))
            throw new InvalidDataException("KOOK out-of-order event buffer exceeded.");
        pending[sequence] = frame.Field("d").Clone();
        while (pending.TryGetValue(LastSequence + 1, out var payload))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await publish(payload).ConfigureAwait(false);
            pending.Remove(LastSequence + 1);
            Interlocked.Increment(ref lastSequence);
        }
    }

    private async Task HeartbeatAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(heartbeatInterval ?? TimeSpan.FromSeconds(Random.Shared.Next(25, 36)), cancellationToken).ConfigureAwait(false);
            var success = false;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(attempt == 1 ? 2 : 4), cancellationToken).ConfigureAwait(false);
                var waiting = NewPong();
                pong = waiting;
                await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(new { s = 2, sn = LastSequence });
                    await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
                }
                finally { sendLock.Release(); }
                try
                {
                    await waiting.Task.WaitAsync(TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
                    success = true;
                    break;
                }
                catch (TimeoutException) { }
            }
            if (!success) throw new TimeoutException("KOOK heartbeat timed out.");
        }
    }

    internal void ResetSession()
    {
        session = null;
        address = null;
        Interlocked.Exchange(ref lastSequence, 0);
        pending.Clear();
    }

    internal static Uri BuildEndpoint(string address, string? sessionId, long sequence)
    {
        var endpoint = new Uri(address, UriKind.Absolute);
        if (endpoint.Scheme != "wss" || !string.IsNullOrEmpty(endpoint.UserInfo))
            throw new InvalidDataException("KOOK gateway requires a secure WebSocket URL.");
        if (sessionId is null) return endpoint;
        return new Uri(address + (endpoint.Query.Length == 0 ? "?" : "&") +
            $"resume=1&sn={sequence}&session_id={Uri.EscapeDataString(sessionId)}");
    }

    internal static async Task<JsonElement> ReadFrameAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        WebSocketReceiveResult result;
        WebSocketMessageType? messageType = null;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(chunk), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) throw new WebSocketException("KOOK gateway closed.");
            messageType ??= result.MessageType;
            if (messageType != result.MessageType) throw new InvalidDataException("Inconsistent WebSocket frame type.");
            if (buffer.Length + result.Count > KookApi.MaxResponseBytes) throw new InvalidDataException("KOOK frame size exceeded.");
            buffer.Write(chunk, 0, result.Count);
        } while (!result.EndOfMessage);
        byte[] payload = buffer.ToArray();
        if (messageType == WebSocketMessageType.Binary)
        {
            using var input = new MemoryStream(payload);
            await using var decompressed = new ZLibStream(input, CompressionMode.Decompress);
            payload = await KookApi.ReadLimitedAsync(decompressed, KookApi.MaxResponseBytes, cancellationToken).ConfigureAwait(false);
        }
        using var json = JsonDocument.Parse(payload);
        return json.RootElement.Clone();
    }

    private static async Task<WebSocket> ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private static TaskCompletionSource NewPong() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
