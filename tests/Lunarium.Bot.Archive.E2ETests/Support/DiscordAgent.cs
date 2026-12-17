using System.Globalization;
using System.Net;
using System.Text;

using Discord;
using Discord.Net.Rest;
using Discord.Rest;

namespace Lunarium.Bot.Archive.E2ETests.Support;

internal sealed class DiscordAgent : IDisposable
{
    private readonly DiscordRestClient _client;
    private readonly RestGuild _guild;

    private DiscordAgent(DiscordRestClient client, RestGuild guild)
    {
        _client = client;
        _guild = guild;
    }

    public ulong UserId => _client.CurrentUser.Id;
    public ulong OwnerId => _guild.OwnerId;
    public RestGuild Guild => _guild;

    public static async Task<DiscordAgent> LoginAsync(E2EEnvironment environment)
    {
        var client = new DiscordRestClient(CreateConfig());
        try
        {
            await client.LoginAsync(TokenType.Bot, environment.AgentBotToken);
            var guild = await client.GetGuildAsync(environment.GuildId);
            return new DiscordAgent(client, guild);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task<(RestForumChannel Forum, RestTextChannel Staff, RestTextChannel AuditLog)> CreateRunChannelsAsync(
        ulong categoryId,
        string runId)
    {
        var forum = await _guild.CreateForumChannelAsync(
            $"e2e-forum-{runId}",
            properties =>
            {
                properties.CategoryId = (ulong?)categoryId;
                properties.PermissionOverwrites = CreateChannelOverwrites();
            });

        RestTextChannel? staff = null;
        RestTextChannel? auditLog = null;

        try
        {
            staff = await _guild.CreateTextChannelAsync(
                $"e2e-staff-{runId}",
                properties =>
                {
                    properties.CategoryId = (ulong?)categoryId;
                    properties.PermissionOverwrites = CreateChannelOverwrites();
                });

            auditLog = await _guild.CreateTextChannelAsync(
                $"e2e-audit-{runId}",
                properties =>
                {
                    properties.CategoryId = (ulong?)categoryId;
                    properties.PermissionOverwrites = CreateChannelOverwrites();
                });

            return (forum, staff, auditLog);
        }
        catch
        {
            if (auditLog is not null)
            {
                await TryDeleteChannelAsync(auditLog.Id);
            }

            if (staff is not null)
            {
                await TryDeleteChannelAsync(staff.Id);
            }

            await TryDeleteChannelAsync(forum.Id);
            throw;
        }
    }

    public async Task<RestThreadChannel> CreatePostAsync(ulong forumChannelId, string title)
    {
        var channel = await _client.GetChannelAsync(forumChannelId);
        if (channel is not RestForumChannel forum)
        {
            throw new InvalidOperationException($"频道 {forumChannelId} 不是论坛频道。");
        }

        return await forum.CreatePostAsync(title, text: "lunarium e2e");
    }

    public async Task<RestThreadChannel> GetThreadAsync(ulong threadId)
    {
        var channel = await _client.GetChannelAsync(threadId);
        if (channel is not RestThreadChannel thread)
        {
            throw new InvalidOperationException($"频道 {threadId} 不是帖子（线程）。");
        }

        return thread;
    }

    public async Task<RestThreadChannel> WaitForThreadAsync(
        ulong threadId,
        Func<RestThreadChannel, bool> predicate,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        RestThreadChannel? last = null;

        while (DateTime.UtcNow < deadline)
        {
            last = await GetThreadAsync(threadId);
            if (predicate(last))
            {
                return last;
            }

            await Task.Delay(300);
        }

        throw new TimeoutException(
            $"帖子 {threadId} 状态未在 {timeout.TotalSeconds}s 内满足条件；"
            + $"当前 archived={last?.IsArchived}, locked={last?.IsLocked}, flags={last?.Flags}");
    }

    public async Task<IReadOnlyList<RestMessage>> GetMessagesAsync(ulong channelId, int limit = 50)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel is not RestTextChannel textChannel)
        {
            throw new InvalidOperationException($"频道 {channelId} 不是文本频道。");
        }

        var messages = new List<RestMessage>();
        await foreach (var batch in textChannel.GetMessagesAsync(limit))
        {
            messages.AddRange(batch);
            if (messages.Count >= limit)
            {
                break;
            }
        }

        return messages;
    }

    public async Task<ulong> GetLatestMessageIdAsync(ulong channelId)
    {
        var messages = await GetMessagesAsync(channelId, 20);
        return messages.Count == 0 ? 0UL : messages.Max(message => message.Id);
    }

    public Task<RestMessage> WaitForNewMessageAsync(
        ulong channelId,
        ulong afterMessageId,
        ulong? authorId,
        TimeSpan timeout)
    {
        return WaitForNewMessageAsync(channelId, afterMessageId, authorId, predicate: null, timeout);
    }

    public async Task<RestMessage> WaitForNewMessageAsync(
        ulong channelId,
        ulong afterMessageId,
        ulong? authorId,
        Func<RestMessage, bool>? predicate,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            var messages = await GetMessagesAsync(channelId, 50);
            var found = messages
                .Where(message => message.Id > afterMessageId)
                .Where(message => authorId is null || message.Author.Id == authorId.Value)
                .Where(message => predicate is null || predicate(message))
                .OrderBy(message => message.Id)
                .FirstOrDefault();

            if (found is not null)
            {
                return found;
            }

            await Task.Delay(300);
        }

        throw new TimeoutException(
            $"频道 {channelId} 未在 {timeout.TotalSeconds}s 内收到满足条件的新消息（after={afterMessageId}, author={authorId}）。");
    }

    public static string GetMessageText(RestMessage message)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            builder.AppendLine(message.Content);
        }

        foreach (var embed in message.Embeds)
        {
            builder.AppendLine(embed.Title);
            builder.AppendLine(embed.Description);
            foreach (var field in embed.Fields)
            {
                builder.AppendLine(field.Name);
                builder.AppendLine(field.Value);
            }

            builder.AppendLine(embed.Footer?.Text);
        }

        foreach (var component in message.Components)
        {
            CollectComponentText(component, builder);
        }

        return builder.ToString();
    }

    public static bool MessageReferencesThread(RestMessage message, RestThreadChannel thread)
    {
        var text = GetMessageText(message);
        return text.Contains(thread.Id.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            || text.Contains(thread.Name, StringComparison.Ordinal);
    }

    public async Task TryDeleteThreadAsync(ulong threadId)
    {
        try
        {
            var channel = await _client.GetChannelAsync(threadId);
            if (channel is not RestThreadChannel thread)
            {
                return;
            }

            if (thread.IsArchived || thread.IsLocked)
            {
                await thread.ModifyAsync(properties =>
                {
                    properties.Archived = false;
                    properties.Locked = false;
                });
            }

            await thread.DeleteAsync();
        }
        catch (Exception)
        {
        }
    }

    public async Task TryDeleteChannelAsync(ulong channelId)
    {
        try
        {
            var channel = await _client.GetChannelAsync(channelId);
            if (channel is RestGuildChannel guildChannel)
            {
                await guildChannel.DeleteAsync();
            }
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    private static void CollectComponentText(IMessageComponent component, StringBuilder builder)
    {
        switch (component)
        {
            case TextDisplayComponent textDisplay:
                builder.AppendLine(textDisplay.Content);
                break;
            case ContainerComponent container:
                foreach (var child in container.Components)
                {
                    CollectComponentText(child, builder);
                }
                break;
            case ActionRowComponent actionRow:
                foreach (var child in actionRow.Components)
                {
                    CollectComponentText(child, builder);
                }
                break;
            case SectionComponent section:
                foreach (var child in section.Components)
                {
                    CollectComponentText(child, builder);
                }
                break;
            case ButtonComponent button:
                builder.AppendLine(button.Label);
                break;
        }
    }

    private Overwrite[] CreateChannelOverwrites()
    {
        // 沙箱分类默认拒绝 @everyone；测试频道显式放开，确保被测 bot 能读写并管理线程。
        var permissions = new OverwritePermissions(
            addReactions: PermValue.Allow,
            viewChannel: PermValue.Allow,
            sendMessages: PermValue.Allow,
            manageMessages: PermValue.Allow,
            embedLinks: PermValue.Allow,
            attachFiles: PermValue.Allow,
            readMessageHistory: PermValue.Allow,
            manageThreads: PermValue.Allow,
            sendMessagesInThreads: PermValue.Allow);

        return
        [
            new Overwrite(_guild.Id, PermissionTarget.Role, permissions),
        ];
    }

    private static DiscordRestConfig CreateConfig()
    {
        var config = new DiscordRestConfig();
        var proxyValue = Environment.GetEnvironmentVariable("HTTPS_PROXY")
            ?? Environment.GetEnvironmentVariable("https_proxy")
            ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
            ?? Environment.GetEnvironmentVariable("http_proxy");

        if (!string.IsNullOrWhiteSpace(proxyValue)
            && Uri.TryCreate(proxyValue, UriKind.Absolute, out var proxyUri))
        {
            config.RestClientProvider = DefaultRestClientProvider.Create(
                useProxy: true,
                webProxy: new WebProxy(proxyUri));
        }

        return config;
    }
}
