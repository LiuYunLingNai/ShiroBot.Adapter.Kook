using System.Text.Json;
using ShiroBot.SDK.Models;

namespace ShiroBot.Adapter.Kook;

public sealed partial class KookAdapter
{
    public MessageCapabilities GetMessageCapabilities(Channel channel) => new()
    {
        NativeFeatures = MessageFeatures.Text | MessageFeatures.Markdown | MessageFeatures.Card |
            MessageFeatures.Image | MessageFeatures.Audio | MessageFeatures.Video | MessageFeatures.File |
            MessageFeatures.Mention | MessageFeatures.MentionAll | MessageFeatures.Emoji | MessageFeatures.Quote | MessageFeatures.Raw,
        CanMixMarkdown = true,
        MaxMediaSegments = 50,
        MaxTextLength = 8000
    };

    public async Task<SentMessage> SendMessageAsync(Channel channel, IReadOnlyList<MessageSegment> segments,
        CancellationToken cancellationToken = default)
    {
        ValidateChannel(channel);
        var runtime = Runtime;
        var payload = await KookOutgoing.PrepareAsync(segments, runtime.Media.UploadAsync, cancellationToken).ConfigureAwait(false);
        var parameters = new Dictionary<string, object?>
        {
            ["type"] = payload.Type, ["target_id"] = channel.Id, ["content"] = payload.Content
        };
        if (payload.Quote is not null)
        {
            parameters["quote"] = payload.Quote;
            parameters["reply_msg_id"] = payload.Quote;
        }
        var result = await runtime.Api.RequestAsync(HttpMethod.Post,
            channel.Type == ChannelType.Direct ? "direct-message/create" : "message/create", parameters, cancellationToken).ConfigureAwait(false);
        var id = result.Text("msg_id");
        Json.RequireId(id);
        return new SentMessage(id) { Timestamp = Json.Time(result.Number("msg_timestamp")) };
    }

    public async Task DeleteMessageAsync(Channel channel, string messageId, CancellationToken cancellationToken = default)
    {
        ValidateChannel(channel);
        Json.RequireId(messageId);
        await RequestAsync(HttpMethod.Post, MessageEndpoint(channel, "delete"),
            new Dictionary<string, object?> { ["msg_id"] = messageId }, cancellationToken).ConfigureAwait(false);
    }

    public async Task EditMessageAsync(Channel channel, string messageId, OutgoingMessage message,
        CancellationToken cancellationToken = default)
    {
        ValidateChannel(channel);
        Json.RequireId(messageId);
        var prepared = MessagePreparation.Prepare(message, GetMessageCapabilities(channel));
        if (prepared.Message.Buttons is not null || prepared.Message.ReplyToInteraction is not null)
            throw new NotSupportedException("KOOK native button and interaction editing is unavailable.");
        var payload = await KookOutgoing.PrepareAsync(prepared.Message.Segments, Runtime.Media.UploadAsync, cancellationToken).ConfigureAwait(false);
        if (payload.Type is not (9 or 10)) throw new NotSupportedException("KOOK only edits KMarkdown and card messages.");
        if (payload.Quote is not null) throw new NotSupportedException("Changing a quote while editing is unavailable.");
        await RequestAsync(HttpMethod.Post, MessageEndpoint(channel, "update"),
            new Dictionary<string, object?> { ["msg_id"] = messageId, ["content"] = payload.Content }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MessageEvent?> GetMessageAsync(Channel channel, string messageId,
        CancellationToken cancellationToken = default)
    {
        ValidateChannel(channel);
        Json.RequireId(messageId);
        var parameters = new Dictionary<string, object?> { ["msg_id"] = messageId };
        if (channel.Type == ChannelType.Direct) parameters["chat_code"] = await GetChatCodeAsync(channel.Id, cancellationToken).ConfigureAwait(false);
        var data = await RequestAsync(HttpMethod.Get, MessageEndpoint(channel, "view"), parameters, cancellationToken).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Object || data.Text("id", data.Text("msg_id")) == "") return null;
        var result = KookMapper.Message(data, Runtime.Self.Id, channel);
        Runtime.Cache(result);
        return result;
    }

    public async Task<IReadOnlyList<MessageEvent>> GetHistoryMessagesAsync(Channel channel, string? beforeMessageId = null,
        int limit = 20, CancellationToken cancellationToken = default)
    {
        ValidateChannel(channel);
        if (limit is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(limit), "KOOK history limit must be 1 to 50.");
        var parameters = new Dictionary<string, object?> { ["page_size"] = limit };
        if (channel.Type == ChannelType.Direct) parameters["chat_code"] = await GetChatCodeAsync(channel.Id, cancellationToken).ConfigureAwait(false);
        else parameters["target_id"] = channel.Id;
        if (!string.IsNullOrEmpty(beforeMessageId))
        {
            parameters["msg_id"] = beforeMessageId;
            parameters["flag"] = "before";
        }
        var data = await RequestAsync(HttpMethod.Get, MessageEndpoint(channel, "list"), parameters, cancellationToken).ConfigureAwait(false);
        var messages = data.Field("items").Items().Take(limit).Select(item => KookMapper.Message(item, Runtime.Self.Id, channel))
            .OrderBy(message => message.Timestamp).ToArray();
        foreach (var message in messages) Runtime.Cache(message);
        return messages;
    }

    public Task<string> GetResourceUrlAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(resourceId, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("KOOK resource IDs must be attachment URLs.", nameof(resourceId));
        return Task.FromResult(resourceId);
    }

    public FileCapabilities GetFileCapabilities(Channel channel) => new() { CanUpload = channel.Type is ChannelType.Group or ChannelType.Direct, UploadPublishes = false };

    public async Task<FileUploadResult> UploadAsync(Channel channel, FileUploadRequest request, CancellationToken cancellationToken = default)
    {
        ValidateChannel(channel);
        var url = await Runtime.Media.UploadAsync(request.Uri, request.FileName, cancellationToken).ConfigureAwait(false);
        return new FileUploadResult { FileId = url, IsPublished = false };
    }

    private async Task<string> GetChatCodeAsync(string userId, CancellationToken cancellationToken)
    {
        var runtime = Runtime;
        lock (runtime.ChatLock) if (runtime.ChatCodes.TryGetValue(userId, out var code)) return code;
        var result = await runtime.Api.RequestAsync(HttpMethod.Post, "user-chat/create",
            new Dictionary<string, object?> { ["target_id"] = userId }, cancellationToken).ConfigureAwait(false);
        var chat = result.Text("code");
        Json.RequireId(chat);
        lock (runtime.ChatLock)
        {
            if (runtime.ChatCodes.Count >= 2048) runtime.ChatCodes.Clear();
            runtime.ChatCodes[userId] = chat;
        }
        return chat;
    }

    private static string MessageEndpoint(Channel channel, string action) =>
        (channel.Type == ChannelType.Direct ? "direct-message/" : "message/") + action;

    private static void ValidateChannel(Channel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        Json.RequireId(channel.Id);
        if (channel.Type is not (ChannelType.Group or ChannelType.Direct))
            throw new NotSupportedException("KOOK adapter supports text channels and direct messages.");
    }
}
