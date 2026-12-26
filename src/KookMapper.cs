using System.Text.Json;
using System.Text.RegularExpressions;
using ShiroBot.SDK.Models;

namespace ShiroBot.Adapter.Kook;

internal static partial class KookMapper
{
    internal const string Platform = "kook";

    internal static User User(JsonElement data, string fallback = "") => new(data.Text("id", fallback))
    {
        Name = data.Text("username", data.Text("nickname", fallback)),
        AvatarUrl = data.Text("avatar") is { Length: > 0 } avatar ? avatar : null,
        IsBot = data.Flag("bot")
    };

    internal static Channel Channel(JsonElement data, string? guildId = null) =>
        new(data.Text("id"), ChannelType.Group)
        {
            Name = data.Text("name"),
            GuildId = data.Text("guild_id", guildId ?? "")
        };

    internal static MessageEvent Message(JsonElement data, string selfId, Channel? knownChannel = null)
    {
        var extra = data.Field("extra");
        var author = extra.Field("author");
        if (author.ValueKind != JsonValueKind.Object) author = data.Field("author");
        var user = User(author, data.Text("author_id"));
        Json.RequireId(user.Id);
        var direct = knownChannel?.Type == ChannelType.Direct || data.Text("channel_type") == "PERSON";
        var channel = knownChannel ?? (direct
            ? new Channel(user.Id == selfId ? data.Text("target_id") : user.Id, ChannelType.Direct)
            : new Channel(data.Text("target_id"), ChannelType.Group)
            {
                GuildId = extra.Text("guild_id"),
                Name = extra.Text("channel_name")
            });
        var id = data.Text("msg_id", data.Text("id"));
        Json.RequireId(id);
        Json.RequireId(channel.Id);
        return new MessageEvent
        {
            Platform = Platform,
            SelfId = selfId,
            MessageId = id,
            Channel = channel,
            Sender = user,
            Member = direct ? null : new Member(user) { Nick = author.Text("nickname") },
            Timestamp = Json.Time(data.Number("msg_timestamp", data.Number("create_at"))),
            Segments = Segments((int)data.Number("type", 1), data.Text("content"), extra, data),
            Raw = data.Clone()
        };
    }

    internal static IReadOnlyList<MessageSegment> Segments(int type, string content, JsonElement extra, JsonElement root)
    {
        var result = new List<MessageSegment>();
        var quote = extra.Field("quote");
        if (quote.ValueKind != JsonValueKind.Object) quote = root.Field("quote");
        if (quote.Text("id", quote.Text("msg_id")) is { Length: > 0 } quoteId)
            result.Add(new QuoteSegment(quoteId) { Preview = quote.Text("content") });
        var attachments = extra.Field("attachments");
        if (attachments.ValueKind != JsonValueKind.Object) attachments = root.Field("attachments");
        var fileName = attachments.Text("name", extra.Text("file_name"));
        switch (type)
        {
            case 1:
                result.Add(new TextSegment(content));
                break;
            case 9:
                ParseKMarkdown(content, result);
                break;
            case 2:
                result.Add(new ImageSegment(content) { ResourceId = content, FileName = fileName,
                    Width = attachments.Number("width") is > 0 and <= int.MaxValue ? (int)attachments.Number("width") : null,
                    Height = attachments.Number("height") is > 0 and <= int.MaxValue ? (int)attachments.Number("height") : null });
                break;
            case 3:
                result.Add(new VideoSegment(content) { ResourceId = content, FileName = fileName });
                break;
            case 4:
                result.Add(new FileSegment(content) { ResourceId = content, FileName = fileName,
                    FileSize = attachments.Number("size") > 0 ? attachments.Number("size") : null });
                break;
            case 8:
                result.Add(new AudioSegment(content) { ResourceId = content, FileName = fileName });
                break;
            default:
                result.Add(new RawSegment(Platform, type == 10 ? "card" : $"message.{type}",
                    type == 10 || root.ValueKind == JsonValueKind.Undefined ? content : root.Clone()));
                break;
        }
        return result;
    }

    private static void ParseKMarkdown(string content, List<MessageSegment> output)
    {
        var position = 0;
        foreach (Match match in MentionPattern().Matches(content))
        {
            var slashes = 0;
            for (var index = match.Index - 1; index >= 0 && content[index] == '\\'; index--) slashes++;
            if (slashes % 2 != 0) continue;
            if (match.Index > position) output.Add(new TextSegment(content[position..match.Index]));
            var id = match.Groups[1].Value;
            output.Add(id switch
            {
                "all" => new MentionAllSegment(),
                "here" => new RawSegment(Platform, "mention.here", "here"),
                _ => new MentionSegment(id)
            });
            position = match.Index + match.Length;
        }
        if (position < content.Length) output.Add(new TextSegment(content[position..]));
        if (output.Count == 0) output.Add(new TextSegment(""));
    }

    internal static BotEvent? SystemEvent(JsonElement data, string selfId, Func<string, string, MessageEvent?> find)
    {
        var extra = data.Field("extra");
        var body = extra.Field("body");
        var type = extra.Text("type");
        var direct = data.Text("channel_type") == "PERSON";
        var peer = direct ? body.Text("author_id", data.Text("author_id")) : body.Text("channel_id");
        if (direct && (peer == "1" || peer == selfId)) peer = body.Text("target_id");
        Channel? channel = string.IsNullOrEmpty(peer) ? null : new Channel(peer, direct ? ChannelType.Direct : ChannelType.Group)
        { GuildId = direct ? null : data.Text("target_id") };
        var id = body.Text("msg_id");
        if (type is "deleted_message" or "deleted_private_message" && id.Length > 0 && channel is not null)
            return new MessageDeletedEvent
            {
                Platform = Platform, SelfId = selfId, MessageId = id, Channel = channel,
                OperatorId = body.Text("operator_id") is { Length: > 0 } actor ? actor : null, Raw = data.Clone()
            };
        if (type is "updated_message" or "updated_private_message" && id.Length > 0 && channel is not null)
        {
            var previous = find(channel.Id, id);
            var sender = previous?.Sender ?? User(body.Field("author"), body.Text("author_id", direct ? peer : ""));
            if (sender.Id.Length > 0)
                return new MessageEditedEvent
                {
                    Platform = Platform, SelfId = selfId, MessageId = id, Channel = channel,
                    Sender = sender, Member = previous?.Member,
                    Segments = Segments((int)body.Number("type", 9), body.Text("content"), body, body),
                    EditedAt = Json.Time(body.Number("updated_at", data.Number("msg_timestamp"))), Raw = data.Clone()
                };
        }
        if (type.Length == 0) return null;
        return new PlatformEvent { Platform = Platform, SelfId = selfId, Kind = type, Channel = channel, Raw = data.Clone() };
    }

    internal static string EscapeText(string text) =>
        EscapePattern().Replace(text, @"\$0");

    [GeneratedRegex(@"\(met\)(\d+|all|here)\(met\)", RegexOptions.CultureInvariant)]
    private static partial Regex MentionPattern();

    [GeneratedRegex(@"[\\*~`\[\]()#>_:\-]")]
    private static partial Regex EscapePattern();
}
