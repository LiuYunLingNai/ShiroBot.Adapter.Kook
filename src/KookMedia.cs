using System.Text.RegularExpressions;

namespace ShiroBot.Adapter.Kook;

internal sealed class KookMedia(KookApi api, int maxMegabytes, HttpClient? downloadClient = null) : IDisposable
{
    private readonly HttpClient downloads = downloadClient ?? new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly HashSet<string> ownedAssets = [];
    private readonly Lock assetsLock = new();
    private readonly long limit = Math.Clamp(maxMegabytes, 1, 100) * 1024L * 1024;

    internal async Task<string> UploadAsync(string source, string? suggestedName, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        cancellationToken = deadline.Token;
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        lock (assetsLock) if (ownedAssets.Contains(source)) return source;
        byte[] bytes;
        string fileName = suggestedName ?? "upload.bin";
        if (source.StartsWith("base64://", StringComparison.Ordinal) || source.StartsWith("data:", StringComparison.Ordinal))
        {
            if (source.StartsWith("data:", StringComparison.Ordinal) &&
                (source.IndexOf(',') < 0 || !source[..source.IndexOf(',')].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Data URIs must use base64 encoding.");
            var base64 = source.StartsWith("base64://", StringComparison.Ordinal) ? source[9..] : source[(source.IndexOf(',') + 1)..];
            if (base64.Length > (limit + 2) / 3 * 4) throw new InvalidDataException("KOOK upload size limit exceeded.");
            bytes = Convert.FromBase64String(base64);
        }
        else if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
        {
            using var response = await downloads.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("KOOK upload size limit exceeded.");
            if (suggestedName is null) fileName = Path.GetFileName(uri.LocalPath);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            bytes = await KookApi.ReadLimitedAsync(stream, limit, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var path = Uri.TryCreate(source, UriKind.Absolute, out var file) && file.IsFile ? file.LocalPath : source;
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Media requires an absolute path, HTTP(S), file or base64 URI.");
            if (suggestedName is null) fileName = Path.GetFileName(path);
            await using var stream = File.OpenRead(path);
            bytes = await KookApi.ReadLimitedAsync(stream, limit, cancellationToken).ConfigureAwait(false);
        }
        if (bytes.Length > limit) throw new InvalidDataException("KOOK upload size limit exceeded.");
        fileName = Regex.Replace(Path.GetFileName(fileName), "[\r\n\x00\"]", "_");
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "upload.bin";
        var result = await api.UploadAsync(bytes, fileName, cancellationToken).ConfigureAwait(false);
        var url = result.Text("url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != "https")
            throw new InvalidDataException("KOOK did not return an asset URL.");
        lock (assetsLock)
        {
            if (ownedAssets.Count >= 2048) ownedAssets.Clear();
            ownedAssets.Add(url);
        }
        return url;
    }

    public void Dispose() => downloads.Dispose();
}
