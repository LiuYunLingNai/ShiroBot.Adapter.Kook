using System.Text;
using System.Text.Json;
using ShiroBot.SDK.Models;

namespace ShiroBot.Adapter.Kook;

internal sealed record KookPayload(int Type, string Content, string? Quote);

internal static class KookOutgoing
{
    internal static async Task<KookPayload> PrepareAsync(IReadOnlyList<MessageSegment> segments,
        Func<string, string?, CancellationToken, Task<string>> upload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0) throw new ArgumentException("Cannot send an empty KOOK message.");
        foreach (var segment in segments)
            if (segment is not (TextSegment or MarkdownSegment or MentionSegment or MentionAllSegment or
                QuoteSegment or EmojiSegment or ResourceSegment or CardSegment) &&
                segment is not RawSegment { Platform: "kook", Kind: "card" })
                throw new NotSupportedException("Unsupported KOOK message segment.");
        var quotes = segments.OfType<QuoteSegment>().ToArray();
        if (quotes.Length > 1) throw new ArgumentException("Only one quoted message is supported.");
        if (quotes.Length == 1) Json.RequireId(quotes[0].MessageId);
        var quote = quotes.FirstOrDefault()?.MessageId;
        var body = segments.Where(segment => segment is not QuoteSegment).ToArray();
        if (body.Length == 0) throw new ArgumentException("A quote requires message content.");
        if (body.Length == 1 && body[0] is RawSegment raw)
        {
            var content = raw.Payload is string text ? text : JsonSerializer.Serialize(raw.Payload);
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Array ||
                document.RootElement.GetArrayLength() is < 1 or > 5)
                throw new ArgumentException("KOOK card payload must contain one to five cards.");
            return Validate(new KookPayload(10, content, quote));
        }
        if (body.Any(segment => segment is RawSegment)) throw new NotSupportedException("Raw cards cannot be mixed with other segments.");
        if (body.All(IsText))
            return Validate(new KookPayload(9, string.Concat(body.Select(RenderText)), quote));
        if (body.Length == 1 && body[0] is ImageSegment or VideoSegment or FileSegment)
        {
            var resource = (ResourceSegment)body[0];
            var url = await upload(resource.Uri, resource.FileName, cancellationToken).ConfigureAwait(false);
            return new KookPayload(resource is ImageSegment ? 2 : resource is VideoSegment ? 3 : 4, url, quote);
        }
        var modules = new List<object>();
        var textBuffer = new StringBuilder();
        void Flush()
        {
            if (textBuffer.Length == 0) return;
            modules.Add(new { type = "section", text = new { type = "kmarkdown", content = textBuffer.ToString() } });
            textBuffer.Clear();
        }
        foreach (var segment in body)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsText(segment)) { textBuffer.Append(RenderText(segment)); continue; }
            Flush();
            if (segment is ResourceSegment resource)
            {
                var url = await upload(resource.Uri, resource.FileName, cancellationToken).ConfigureAwait(false);
                modules.Add(resource is ImageSegment
                    ? new { type = "image-group", elements = new[] { new { type = "image", src = url } } }
                    : (object)new { type = resource is AudioSegment ? "audio" : resource is VideoSegment ? "video" : "file",
                        src = url, title = resource.FileName ?? "attachment" });
            }
            else if (segment is CardSegment card)
            {
                if (!string.IsNullOrEmpty(card.Title))
                    modules.Add(new { type = "header", text = new { type = "plain-text", content = card.Title } });
                if (!string.IsNullOrEmpty(card.Description))
                    modules.Add(new { type = "section", text = new { type = "kmarkdown", content = card.Description } });
                foreach (var field in card.Fields)
                    modules.Add(new { type = "section", text = new { type = "plain-text", content = field.Name + "\n" + field.Value } });
                if (card.ImageUrl is { Length: > 0 } image)
                {
                    var url = await upload(image, null, cancellationToken).ConfigureAwait(false);
                    modules.Add(new { type = "image-group", elements = new[] { new { type = "image", src = url } } });
                }
                if (card.Url is { Length: > 0 } link)
                {
                    if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                        throw new ArgumentException("Card link requires HTTP(S).");
                    modules.Add(new { type = "section", text = new { type = "plain-text", content = link } });
                }
            }
        }
        Flush();
        if (modules.Count is < 1 or > 50) throw new ArgumentException("A KOOK card must contain one to fifty modules.");
        return Validate(new KookPayload(10, JsonSerializer.Serialize(new[] { new { type = "card", theme = "secondary", size = "lg", modules } }), quote));
    }

    private static KookPayload Validate(KookPayload payload)
    {
        if (string.IsNullOrWhiteSpace(payload.Content) || payload.Content.Length > 8000)
            throw new ArgumentException("KOOK message content must contain 1 to 8000 characters.");
        return payload;
    }

    private static bool IsText(MessageSegment segment) =>
        segment is TextSegment or MarkdownSegment or MentionSegment or MentionAllSegment or EmojiSegment;

    private static string RenderText(MessageSegment segment) => segment switch
    {
        TextSegment text => KookMapper.EscapeText(text.Text),
        MarkdownSegment markdown => markdown.Content,
        MentionSegment mention when mention.UserId.Length > 0 && mention.UserId.All(char.IsAsciiDigit) =>
            "(met)" + mention.UserId + "(met)",
        MentionAllSegment => "(met)all(met)",
        EmojiSegment emoji when emoji.Id.Length > 0 && emoji.Id.All(char.IsAsciiDigit) =>
            "(emj)" + KookMapper.EscapeText(emoji.Name ?? "emoji") + "(emj)[" + emoji.Id + "]",
        EmojiSegment emoji when (emoji.Name ?? emoji.Id) is { Length: > 2 } code &&
            code[0] == ':' && code[^1] == ':' && code[1..^1].All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '+' or '-') => code,
        EmojiSegment emoji => KookMapper.EscapeText(emoji.Name ?? emoji.Id),
        _ => throw new ArgumentException("KOOK mentions require a numeric user ID.")
    };
}
