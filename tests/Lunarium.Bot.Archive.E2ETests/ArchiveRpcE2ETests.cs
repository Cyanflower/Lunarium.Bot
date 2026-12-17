using System.Net;

using Lunarium.Bot.Archive.E2ETests.Support;
using Lunarium.Bot.Proto.Archive;

namespace Lunarium.Bot.Archive.E2ETests;

[Collection(ArchiveE2ECollection.Name)]
public sealed class ArchiveRpcE2ETests
{
    private readonly ArchiveE2EFixture _fixture;

    public ArchiveRpcE2ETests(ArchiveE2EFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Health_IsUnauthenticated_AndRpcRejectsAuthAndInvalidInput()
    {
        var health = await _fixture.Rpc.GetHealthAsync();
        Assert.True(health.IsSuccess, health.ErrorMessage);
        Assert.Equal("ok", health.Status);

        var thread = await _fixture.CreateThreadAsync("auth");
        try
        {
            using var wrongTokenClient = new ArchiveRpcClient(_fixture.Bot.RpcPort, "wrong-token");
            var unauthorized = await wrongTokenClient.PostAsync(
                ArchiveProtoRoutes.PriorityAdd,
                NewAddRequest(thread.Id, NewSequenceId("auth")),
                ArchiveProtoJson.Context.PriorityArchiveAddRequest,
                ArchiveProtoJson.Context.PriorityArchiveAddResponse);

            Assert.False(unauthorized.IsSuccess);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            Assert.Equal("鉴权失败", unauthorized.ErrorMessage);

            var missingReason = NewAddRequest(thread.Id, NewSequenceId("invalid-reason")) with
            {
                Reason = string.Empty,
            };
            var badRequest = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.PriorityAdd,
                missingReason,
                ArchiveProtoJson.Context.PriorityArchiveAddRequest,
                ArchiveProtoJson.Context.PriorityArchiveAddResponse);

            Assert.False(badRequest.IsSuccess);
            Assert.Equal(HttpStatusCode.BadRequest, badRequest.StatusCode);
            Assert.Contains("原因", badRequest.ErrorMessage);

            var missingSequence = NewAddRequest(thread.Id, "   ");
            var sequenceBadRequest = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.PriorityAdd,
                missingSequence,
                ArchiveProtoJson.Context.PriorityArchiveAddRequest,
                ArchiveProtoJson.Context.PriorityArchiveAddResponse);

            Assert.False(sequenceBadRequest.IsSuccess);
            Assert.Equal(HttpStatusCode.BadRequest, sequenceBadRequest.StatusCode);
            Assert.Contains("SequenceId", sequenceBadRequest.ErrorMessage);

            var state = await _fixture.Agent.GetThreadAsync(thread.Id);
            Assert.False(state.IsArchived);
            Assert.False(state.IsLocked);
        }
        finally
        {
            await _fixture.Agent.TryDeleteThreadAsync(thread.Id);
        }
    }

    [Fact]
    public async Task PriorityAdd_ArchivesThread_SendsAuditCard_IsIdempotent_AndRemoveWorks()
    {
        var thread = await _fixture.CreateThreadAsync("priority");
        try
        {
            var request = NewAddRequest(thread.Id, NewSequenceId("priority"));
            var baseline = await _fixture.Agent.GetLatestMessageIdAsync(_fixture.AuditLogChannelId);

            var response = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.PriorityAdd,
                request,
                ArchiveProtoJson.Context.PriorityArchiveAddRequest,
                ArchiveProtoJson.Context.PriorityArchiveAddResponse);

            Assert.True(response.IsSuccess, response.ErrorMessage);
            Assert.False(response.Body.IsUpdated);
            Assert.Null(response.Body.EffectiveExpireAt);

            var state = await _fixture.Agent.WaitForThreadAsync(
                thread.Id,
                current => current.IsArchived,
                TimeSpan.FromSeconds(15));
            Assert.True(state.IsArchived);

            await _fixture.Agent.WaitForNewMessageAsync(
                _fixture.AuditLogChannelId,
                baseline,
                _fixture.BotUserId,
                message => DiscordAgent.MessageReferencesThread(message, thread),
                TimeSpan.FromSeconds(15));

            var latestAfterFirst = await _fixture.Agent.GetLatestMessageIdAsync(_fixture.AuditLogChannelId);
            var duplicate = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.PriorityAdd,
                request,
                ArchiveProtoJson.Context.PriorityArchiveAddRequest,
                ArchiveProtoJson.Context.PriorityArchiveAddResponse);

            Assert.True(duplicate.IsSuccess, duplicate.ErrorMessage);
            await Task.Delay(500);
            var messagesAfterDuplicate = await _fixture.Agent.GetMessagesAsync(_fixture.AuditLogChannelId, 50);
            Assert.DoesNotContain(
                messagesAfterDuplicate.Where(message => message.Id > latestAfterFirst),
                message => DiscordAgent.MessageReferencesThread(message, thread));

            var remove = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.PriorityRemove,
                NewRemoveRequest(thread.Id, NewSequenceId("priority-remove")),
                ArchiveProtoJson.Context.PriorityArchiveRemoveRequest,
                ArchiveProtoJson.Context.SimpleArchiveResponse);

            Assert.True(remove.IsSuccess, remove.ErrorMessage);

            var removeAgain = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.PriorityRemove,
                NewRemoveRequest(thread.Id, NewSequenceId("priority-remove-again")),
                ArchiveProtoJson.Context.PriorityArchiveRemoveRequest,
                ArchiveProtoJson.Context.SimpleArchiveResponse);

            Assert.False(removeAgain.IsSuccess);
            Assert.Equal(HttpStatusCode.NotFound, removeAgain.StatusCode);
            Assert.Contains("不在优先归档列表", removeAgain.ErrorMessage);
        }
        finally
        {
            await _fixture.Agent.TryDeleteThreadAsync(thread.Id);
        }
    }

    [Fact]
    public async Task LockUnlock_UpdatesThreadState_AndSendsAuditCards()
    {
        var thread = await _fixture.CreateThreadAsync("lock");
        try
        {
            var lockBaseline = await _fixture.Agent.GetLatestMessageIdAsync(_fixture.AuditLogChannelId);
            var lockResponse = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.ThreadLock,
                NewLockRequest(thread.Id, NewSequenceId("lock")),
                ArchiveProtoJson.Context.ThreadLockRequest,
                ArchiveProtoJson.Context.ThreadLockResponse);

            Assert.True(lockResponse.IsSuccess, lockResponse.ErrorMessage);
            Assert.False(lockResponse.Body.IsUpdated);
            Assert.Null(lockResponse.Body.EffectiveExpireAt);

            var lockedState = await _fixture.Agent.WaitForThreadAsync(
                thread.Id,
                current => current.IsArchived && current.IsLocked,
                TimeSpan.FromSeconds(15));
            Assert.True(lockedState.IsLocked);
            Assert.True(lockedState.IsArchived);

            await _fixture.Agent.WaitForNewMessageAsync(
                _fixture.AuditLogChannelId,
                lockBaseline,
                _fixture.BotUserId,
                message => DiscordAgent.MessageReferencesThread(message, thread),
                TimeSpan.FromSeconds(15));

            var unlockBaseline = await _fixture.Agent.GetLatestMessageIdAsync(_fixture.AuditLogChannelId);
            var unlockResponse = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.ThreadUnlock,
                NewUnlockRequest(thread.Id, NewSequenceId("unlock")),
                ArchiveProtoJson.Context.ThreadUnlockRequest,
                ArchiveProtoJson.Context.ThreadUnlockResponse);

            Assert.True(unlockResponse.IsSuccess, unlockResponse.ErrorMessage);
            Assert.True(unlockResponse.Body.WasLocked);

            var unlockedState = await _fixture.Agent.WaitForThreadAsync(
                thread.Id,
                current => !current.IsLocked && current.IsArchived,
                TimeSpan.FromSeconds(15));
            Assert.False(unlockedState.IsLocked);
            Assert.True(unlockedState.IsArchived);

            await _fixture.Agent.WaitForNewMessageAsync(
                _fixture.AuditLogChannelId,
                unlockBaseline,
                _fixture.BotUserId,
                message => DiscordAgent.MessageReferencesThread(message, thread),
                TimeSpan.FromSeconds(15));

            var unlockAgain = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.ThreadUnlock,
                NewUnlockRequest(thread.Id, NewSequenceId("unlock-again")),
                ArchiveProtoJson.Context.ThreadUnlockRequest,
                ArchiveProtoJson.Context.ThreadUnlockResponse);

            Assert.True(unlockAgain.IsSuccess, unlockAgain.ErrorMessage);
            Assert.False(unlockAgain.Body.WasLocked);
        }
        finally
        {
            await _fixture.Agent.TryDeleteThreadAsync(thread.Id);
        }
    }

    [Fact]
    public async Task Restart_PriorityRecordSurvives()
    {
        var thread = await _fixture.CreateThreadAsync("restart");
        try
        {
            var add = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.PriorityAdd,
                NewAddRequest(thread.Id, NewSequenceId("restart-add"), archiveImmediately: false),
                ArchiveProtoJson.Context.PriorityArchiveAddRequest,
                ArchiveProtoJson.Context.PriorityArchiveAddResponse);

            Assert.True(add.IsSuccess, add.ErrorMessage);

            await _fixture.RestartBotAsync();

            var remove = await _fixture.Rpc.PostAsync(
                ArchiveProtoRoutes.PriorityRemove,
                NewRemoveRequest(thread.Id, NewSequenceId("restart-remove")),
                ArchiveProtoJson.Context.PriorityArchiveRemoveRequest,
                ArchiveProtoJson.Context.SimpleArchiveResponse);

            Assert.True(remove.IsSuccess, remove.ErrorMessage);
        }
        finally
        {
            await _fixture.Agent.TryDeleteThreadAsync(thread.Id);
        }
    }

    private PriorityArchiveAddRequest NewAddRequest(
        ulong threadId,
        string sequenceId,
        bool archiveImmediately = true)
    {
        return new PriorityArchiveAddRequest
        {
            GuildId = _fixture.Environment.GuildId,
            ThreadId = threadId,
            OperatorId = _fixture.AgentUserId,
            Reason = "e2e 优先归档",
            ExpireAt = null,
            ArchiveImmediately = archiveImmediately,
            OnlyExtendExpiration = false,
            SequenceId = sequenceId,
        };
    }

    private PriorityArchiveRemoveRequest NewRemoveRequest(ulong threadId, string sequenceId)
    {
        return new PriorityArchiveRemoveRequest
        {
            GuildId = _fixture.Environment.GuildId,
            ThreadId = threadId,
            OperatorId = _fixture.AgentUserId,
            SequenceId = sequenceId,
        };
    }

    private ThreadLockRequest NewLockRequest(ulong threadId, string sequenceId)
    {
        return new ThreadLockRequest
        {
            GuildId = _fixture.Environment.GuildId,
            ThreadId = threadId,
            OperatorId = _fixture.AgentUserId,
            Reason = "e2e 锁帖",
            ExpireAt = null,
            OnlyExtendExpiration = false,
            SequenceId = sequenceId,
        };
    }

    private ThreadUnlockRequest NewUnlockRequest(ulong threadId, string sequenceId)
    {
        return new ThreadUnlockRequest
        {
            GuildId = _fixture.Environment.GuildId,
            ThreadId = threadId,
            OperatorId = _fixture.AgentUserId,
            KeepArchived = true,
            SequenceId = sequenceId,
        };
    }

    private string NewSequenceId(string label)
    {
        return $"e2e-{_fixture.RunId}-{label}-{Guid.NewGuid():N}";
    }
}
