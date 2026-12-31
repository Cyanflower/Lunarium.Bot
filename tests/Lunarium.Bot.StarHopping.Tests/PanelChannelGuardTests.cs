using Discord;
using Lunarium.Bot.StarHopping.Services;

namespace Lunarium.Bot.StarHopping.Tests;

public sealed class PanelChannelGuardTests
{
    [Theory]
    [InlineData(MessageType.Default, true)]
    [InlineData(MessageType.Reply, true)]
    [InlineData(MessageType.ApplicationCommand, true)]
    [InlineData(MessageType.ContextMenuCommand, true)]
    [InlineData(MessageType.ChannelPinnedMessage, false)]
    [InlineData(MessageType.GuildMemberJoin, false)]
    [InlineData(MessageType.ThreadCreated, false)]
    [InlineData(MessageType.ThreadStarterMessage, false)]
    [InlineData(MessageType.UserPremiumGuildSubscription, false)]
    [InlineData(MessageType.AutoModerationAction, false)]
    public void IsEligibleMessageType_OnlyDeletesRegularUserMessages(MessageType type, bool expected)
    {
        Assert.Equal(expected, PanelChannelGuard.IsEligibleMessageType(type));
    }
}
