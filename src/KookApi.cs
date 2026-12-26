using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShiroBot.Adapter.Kook;

public sealed class KookApiException(string endpoint, int httpStatus, long? code)
    : Exception($"KOOK {endpoint} failed (HTTP {httpStatus}, code {code?.ToString() ?? "unknown"}).")
{
    public int HttpStatus { get; } = httpStatus;
    public long? Code { get; } = code;
}

public interface IKookApi
{
    Task<JsonElement> RequestAsync(HttpMethod method, string endpoint,
        IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default);
}

internal sealed partial class KookApi : IKookApi, IDisposable
{
    private readonly HttpClient http;
    private readonly string token;
    private readonly TimeSpan timeout;
    private readonly SemaphoreSlim gate = new(1);
    private DateTimeOffset nextRequest;
    internal const int MaxResponseBytes = 8 * 1024 * 1024;

    internal KookApi(string token, int timeoutSeconds, HttpClient? http = null)
    {
        this.token = token;
        timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 120));
        this.http = http ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public Task<JsonElement> RequestAsync(HttpMethod method, string endpoint,
        IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
    {
        if (method != HttpMethod.Get && method != HttpMethod.Post)
            throw new NotSupportedException("KOOK requests support GET and POST.");
        if (!EndpointPattern().IsMatch(endpoint)) throw new ArgumentException("Invalid KOOK endpoint.", nameof(endpoint));
        var suffix = method == HttpMethod.Get && parameters is not null
            ? "?" + string.Join("&", parameters.Where(item => item.Value is not null).Select(item =>
                Uri.EscapeDataString(item.Key) + "=" + Uri.EscapeDataString(Convert.ToString(item.Value, CultureInfo.InvariantCulture)!))) : "";
        return ExecuteAsync(endpoint, () =>
        {
            var request = new HttpRequestMessage(method, "https://www.kookapp.cn/api/v3/" + endpoint + suffix);
            if (method == HttpMethod.Post)
                request.Content = new StringContent(JsonSerializer.Serialize(parameters ?? new Dictionary<string, object?>()), Encoding.UTF8, "application/json");
            return request;
        }, cancellationToken);
    }

    internal Task<JsonElement> UploadAsync(byte[] bytes, string fileName, CancellationToken cancellationToken) =>
        ExecuteAsync("asset/create", () =>
        {
            var multipart = new MultipartFormDataContent();
            multipart.Add(new ByteArrayContent(bytes), "file", fileName);
            return new HttpRequestMessage(HttpMethod.Post, "https://www.kookapp.cn/api/v3/asset/create") { Content = multipart };
        }, cancellationToken);

    private async Task<JsonElement> ExecuteAsync(string endpoint, Func<HttpRequestMessage> create, CancellationToken tokenCancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(tokenCancellation);
        deadline.CancelAfter(timeout);
        var cancellationToken = deadline.Token;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var wait = nextRequest - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                using var request = create();
                request.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);
                request.Headers.UserAgent.ParseAdd("ShiroBot-Kook/1.0.0");
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (response.Headers.TryGetValues("X-Rate-Limit-Remaining", out var remaining) && remaining.FirstOrDefault() == "0")
                    nextRequest = DateTimeOffset.UtcNow + RetryDelay(response);
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 2)
                {
                    nextRequest = DateTimeOffset.UtcNow + RetryDelay(response);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new KookApiException(endpoint, (int)response.StatusCode, null);
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var bytes = await ReadLimitedAsync(stream, MaxResponseBytes, cancellationToken).ConfigureAwait(false);
                using var json = JsonDocument.Parse(bytes);
                var root = json.RootElement;
                if (root.Field("code").ValueKind != JsonValueKind.Number || root.Number("code") != 0)
                    throw new KookApiException(endpoint, (int)response.StatusCode,
                        root.Field("code").ValueKind == JsonValueKind.Number ? root.Number("code") : null);
                return root.Field("data").Clone();
            }
        }
        finally { gate.Release(); }
    }

    internal static TimeSpan RetryDelay(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta) return delta > TimeSpan.Zero ? delta : TimeSpan.FromSeconds(1);
        if (response.Headers.TryGetValues("X-Rate-Limit-Reset", out var values) &&
            double.TryParse(values.FirstOrDefault(), CultureInfo.InvariantCulture, out var seconds) &&
            double.IsFinite(seconds) && seconds > 0) return TimeSpan.FromSeconds(Math.Min(seconds, 3600));
        return TimeSpan.FromSeconds(1);
    }

    internal static async Task<byte[]> ReadLimitedAsync(Stream stream, long limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit) throw new InvalidDataException("KOOK payload size limit exceeded.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public void Dispose()
    {
        http.Dispose();
        gate.Dispose();
    }

    [GeneratedRegex(@"^[a-z][a-z0-9-]*/[a-z][a-z0-9-]*$")]
    private static partial Regex EndpointPattern();
}
