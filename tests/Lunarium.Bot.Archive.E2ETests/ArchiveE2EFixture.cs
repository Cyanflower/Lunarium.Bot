using Discord.Rest;

namespace Lunarium.Bot.Archive.E2ETests.Support;

public sealed class ArchiveE2EFixture : IAsyncLifetime
{
    internal E2EEnvironment Environment { get; private set; } = null!;
    internal DiscordAgent Agent { get; private set; } = null!;
    internal RunDirectory RunDirectory { get; private set; } = null!;
    internal ArchiveProcess Bot { get; private set; } = null!;
    internal ArchiveRpcClient Rpc { get; private set; } = null!;

    internal ulong ForumChannelId { get; private set; }
    internal ulong StaffChannelId { get; private set; }
    internal ulong AuditLogChannelId { get; private set; }
    internal ulong BotUserId { get; private set; }
    internal ulong AgentUserId => Agent.UserId;
    internal string RunId { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        try
        {
            Environment = E2EEnvironment.Load();
            Agent = await DiscordAgent.LoginAsync(Environment);

            RunId = $"{DateTime.UtcNow:MMddHHmmss}-{Guid.NewGuid():N}"[..20];

            var channels = await Agent.CreateRunChannelsAsync(Environment.SandboxCategoryId, RunId);
            ForumChannelId = channels.Forum.Id;
            StaffChannelId = channels.Staff.Id;
            AuditLogChannelId = channels.AuditLog.Id;

            RunDirectory = new RunDirectory(Environment.RepoRoot);
            var ownerId = Agent.OwnerId != 0 ? Agent.OwnerId : Agent.UserId;
            Bot = new ArchiveProcess(Environment, RunDirectory, StaffChannelId, AuditLogChannelId, ownerId);
            await Bot.StartAsync();

            Rpc = new ArchiveRpcClient(Bot.RpcPort, Bot.RpcToken);

            var loginMessage = await Agent.WaitForNewMessageAsync(
                StaffChannelId,
                0,
                authorId: null,
                message => DiscordAgent.GetMessageText(message)
                    .Contains("服务已启动", StringComparison.Ordinal),
                TimeSpan.FromSeconds(45));
            BotUserId = loginMessage.Author.Id;
        }
        catch
        {
            await CleanupAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        await CleanupAsync();
    }

    internal async Task<RestThreadChannel> CreateThreadAsync(string label)
    {
        return await Agent.CreatePostAsync(ForumChannelId, $"e2e-{RunId}-{label}");
    }

    internal async Task RestartBotAsync()
    {
        var baseline = await Agent.GetLatestMessageIdAsync(StaffChannelId);

        Rpc.Dispose();
        await Bot.RestartAsync();
        Rpc = new ArchiveRpcClient(Bot.RpcPort, Bot.RpcToken);

        await Agent.WaitForNewMessageAsync(
            StaffChannelId,
            baseline,
            BotUserId,
            message => DiscordAgent.GetMessageText(message)
                .Contains("服务已启动", StringComparison.Ordinal),
            TimeSpan.FromSeconds(45));
    }

    private async Task CleanupAsync()
    {
        try
        {
            Rpc?.Dispose();
        }
        catch (Exception)
        {
        }

        if (Bot is not null)
        {
            try
            {
                await Bot.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }

        if (Agent is not null)
        {
            try
            {
                if (ForumChannelId != 0)
                {
                    await Agent.TryDeleteChannelAsync(ForumChannelId);
                }

                if (AuditLogChannelId != 0)
                {
                    await Agent.TryDeleteChannelAsync(AuditLogChannelId);
                }

                if (StaffChannelId != 0)
                {
                    await Agent.TryDeleteChannelAsync(StaffChannelId);
                }
            }
            finally
            {
                Agent.Dispose();
            }
        }

        RunDirectory?.Dispose();
    }
}
