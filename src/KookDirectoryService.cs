using System.Globalization;
using System.Text.Json;
using ShiroBot.SDK.Models;

namespace ShiroBot.Adapter.Kook;

public sealed partial class KookAdapter
{
    public Task<User> GetSelfAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Runtime.Self);
    }

    public async Task<User?> GetUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        Json.RequireId(userId);
        var data = await RequestAsync(HttpMethod.Get, "user/view", new Dictionary<string, object?> { ["user_id"] = userId }, cancellationToken).ConfigureAwait(false);
        return KookMapper.User(data, userId);
    }

    public async Task<IReadOnlyList<User>> GetFriendsAsync(CancellationToken cancellationToken = default)
    {
        var data = await ListAllAsync("user-chat/list", [], cancellationToken).ConfigureAwait(false);
        return data.Select(item => KookMapper.User(item.Field("target_info"), item.Text("target_id")))
            .Where(user => user.Id.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<Channel>> GetChannelsAsync(CancellationToken cancellationToken = default)
    {
        var guilds = await ListAllAsync("guild/list", [], cancellationToken).ConfigureAwait(false);
        var channels = new List<Channel>();
        foreach (var guild in guilds)
        {
            var guildId = guild.Text("id");
            Json.RequireId(guildId);
            var items = await ListAllAsync("channel/list", new Dictionary<string, object?> { ["guild_id"] = guildId, ["type"] = 1 }, cancellationToken).ConfigureAwait(false);
            channels.AddRange(items.Where(item => item.Number("type", 1) == 1 && !item.Flag("is_category"))
                .Select(item => KookMapper.Channel(item, guildId)));
        }
        return channels;
    }

    public async Task<Channel?> GetChannelAsync(string channelId, CancellationToken cancellationToken = default)
    {
        Json.RequireId(channelId);
        var data = await RequestAsync(HttpMethod.Get, "channel/view", new Dictionary<string, object?> { ["target_id"] = channelId }, cancellationToken).ConfigureAwait(false);
        if (data.Number("type", 1) != 1 || data.Flag("is_category")) return null;
        return KookMapper.Channel(data);
    }

    public async Task<IReadOnlyList<Member>> GetMembersAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var channel = await GetChannelAsync(channelId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("KOOK text channel not found.");
        Json.RequireId(channel.GuildId!);
        var data = await ListAllAsync("guild/user-list",
            new Dictionary<string, object?> { ["guild_id"] = channel.GuildId, ["channel_id"] = channelId }, cancellationToken).ConfigureAwait(false);
        return data.Select(ToMember).ToArray();
    }

    public async Task<Member?> GetMemberAsync(string channelId, string userId, CancellationToken cancellationToken = default)
    {
        Json.RequireId(userId);
        var channel = await GetChannelAsync(channelId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("KOOK text channel not found.");
        Json.RequireId(channel.GuildId!);
        var data = await RequestAsync(HttpMethod.Get, "user/view",
            new Dictionary<string, object?> { ["guild_id"] = channel.GuildId, ["user_id"] = userId }, cancellationToken).ConfigureAwait(false);
        return ToMember(data);
    }

    public async Task SetChannelNameAsync(string channelId, string name, CancellationToken cancellationToken = default)
    {
        Json.RequireId(channelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await RequestAsync(HttpMethod.Post, "channel/update",
            new Dictionary<string, object?> { ["channel_id"] = channelId, ["name"] = name }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<JsonElement>> ListAllAsync(string endpoint, Dictionary<string, object?> parameters, CancellationToken cancellationToken)
    {
        var results = new List<JsonElement>();
        for (var page = 1; ; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            parameters["page"] = page;
            parameters["page_size"] = 50;
            var data = await RequestAsync(HttpMethod.Get, endpoint, parameters, cancellationToken).ConfigureAwait(false);
            var items = data.Field("items").Items().ToArray();
            results.AddRange(items);
            var total = data.Field("meta").Number("page_total");
            if (items.Length == 0 || (total > 0 ? page >= total : items.Length < 50)) return results;
        }
    }

    private static Member ToMember(JsonElement data) => new(KookMapper.User(data))
    {
        Nick = data.Text("nickname"),
        Role = data.Flag("is_master") ? MemberRole.Owner : MemberRole.Unknown,
        JoinedAt = data.Number("joined_at") > 0 ? Json.Time(data.Number("joined_at")) : null
    };
}
