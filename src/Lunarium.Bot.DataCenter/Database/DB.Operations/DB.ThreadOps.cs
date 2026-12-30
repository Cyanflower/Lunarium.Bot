using Npgsql;

using Dapper;

using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.DataCenter.Models.Database;
using Lunarium.Bot.Framework;
using Discord;

namespace Lunarium.Bot.DataCenter.Database;

public partial class DatabaseService
{
    public async Task InsertThreadAsync(NpgsqlTransaction transaction, ThreadData threadData)
    {
        const string SqlCommand = """
            -- 步骤 1: 插入新的帖子主数据
            -- 这里就是常规的 INSERT, 帖子的 ID 是主键, 不应该冲突。
            -- title 和 first_message_content 字段会被设计的触发器 T.2 自动处理成 tsvector, 插入原始内容就好。
            INSERT INTO posts_main (
                thread_id, first_message_id, author_id, channel_id, channel_name, 
                guild_id, guild_name, created_at, reaction_count, reply_count, 
                last_active_at, jump_url, attachment_urls, updated_at, 
                updated_jump_url, update_count, tags, is_valid, is_locked, is_deleted, in_forum, 
                title, first_message_content, title_tokenized, content_tokenized
            )
            VALUES (
                @ThreadId, @FirstMessageId, @AuthorId, @ChannelId, @ChannelName, 
                @GuildId, @GuildName, @CreatedAt, @ReactionCount, @ReplyCount, 
                @LastActiveAt, @JumpUrl, @AttachmentUrls::jsonb, @UpdatedAt, 
                @UpdatedJumpUrl, @UpdateCount, @Tags, @IsValid, @IsLocked, @IsDeleted, @InForum, 
                @Title, @FirstMessageContent, @TitleTokenized, @ContentTokenized
            );
            """;

        var threadDataDb = ThreadDataDb.FromDomain(threadData);

        var parameters = new
        {
            threadDataDb.ThreadId,
            threadDataDb.FirstMessageId,
            threadDataDb.AuthorId,
            threadDataDb.ChannelId,
            threadDataDb.ChannelName,
            threadDataDb.GuildId,
            threadDataDb.GuildName,
            threadDataDb.CreatedAt,
            threadDataDb.ReactionCount,
            threadDataDb.ReplyCount,
            threadDataDb.LastActiveAt,
            threadDataDb.JumpUrl,
            threadDataDb.AttachmentUrls,
            threadDataDb.UpdatedAt,
            threadDataDb.UpdatedJumpUrl,
            threadDataDb.UpdateCount,
            threadDataDb.Tags,
            threadDataDb.IsValid,
            threadDataDb.IsLocked,
            threadDataDb.IsDeleted,
            threadDataDb.InForum,
            threadDataDb.Title,
            threadDataDb.FirstMessageContent,
            threadDataDb.TitleTokenized,
            threadDataDb.ContentTokenized,
        };
        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SqlCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ InsertThreadAsync: 插入帖子 {ThreadName}({ThreadId}) 时数据库操作失败！", threadData.Title, threadData.ThreadId);
            throw;
        }
    }

    public async Task InsertTagsJunction(NpgsqlTransaction transaction, ThreadData threadData)
    {
        if (threadData.TagsId is null || threadData.TagsId.Count == 0) return;

        const string SqlCommand = """
            -- 批量插入帖子与应用标签的关系
            -- 使用 unnest, 将这个新帖子与它所拥有的标签ID一一对应并插入关系表。
            INSERT INTO post_tags_junction (thread_id, tag_id, channel_id, created_at)
            SELECT 
                @ThreadId,
                tag_id,
                @ChannelId,
                @CreatedAt
            FROM UNNEST(@AppliedTagIds) AS tag_id
            ON CONFLICT (thread_id, tag_id) DO NOTHING;
            """;

        var threadDataDb = ThreadDataDb.FromDomain(threadData);

        var parameters = new
        {
            threadDataDb.ThreadId,
            threadDataDb.ChannelId,
            threadDataDb.CreatedAt,
            AppliedTagIds = threadDataDb.TagsId.ToArray(),
        };
        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SqlCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ InsertTagsJunction: 插入帖子 {ThreadName}({ThreadId}) 的 Tags 关系时数据库操作失败！", threadData.Title, threadData.ThreadId);
            throw;
        }
    }

    public async Task UpdateThreadAsync(NpgsqlTransaction transaction, ThreadData threadData)
    {
        const string SQLCommand = """
            -- 更新帖子主数据
            -- 只更新特定字段：title, title_tokenized, is_valid, is_locked
            UPDATE posts_main 
            SET 
                tags = @Tags,
                title = @Title,
                title_tokenized = @TitleTokenized,
                is_valid = @IsValid,
                is_locked = @IsLocked
            WHERE 
                thread_id = @ThreadId;
            """;
        var threadDataDb = ThreadDataDb.FromDomain(threadData);

        var parameters = new
        {
            threadDataDb.ThreadId,
            threadDataDb.Tags,
            threadDataDb.Title,
            threadDataDb.TitleTokenized,
            threadDataDb.IsValid,
            threadDataDb.IsLocked
        };

        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SQLCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ UpsertThreadAsync: 更新帖子 {ThreadName}({ThreadId})  时数据库操作失败！", threadData.Title, threadData.ThreadId);
            throw;
        }
    }
    
    /// <summary>
    /// 批量更新扫描中发生元数据变化（标题/标签/锁定/有效性）的帖子。
    /// 只改这 5 个字段，不会覆盖回复数、反应数、正文等深度数据。
    /// </summary>
    public async Task UpdateThreadsMetadataAsync(NpgsqlTransaction transaction, IReadOnlyList<ThreadData> threads)
    {
        if (threads.Count == 0) return;

        const string SQLCommand = """
            -- 批量更新元数据（仅增量扫描中有变化的帖子）
            UPDATE posts_main AS p
            SET
                tags = t.tags,
                title = t.title,
                title_tokenized = t.title_tokenized,
                is_valid = t.is_valid,
                is_locked = t.is_locked
            FROM unnest(
                @ThreadIds, @Tags, @Titles, @TitleTokenizeds, @IsValids, @IsLockeds
            ) AS t(thread_id, tags, title, title_tokenized, is_valid, is_locked)
            WHERE p.thread_id = t.thread_id;
            """;

        var threadDataDbs = threads.Select(ThreadDataDb.FromDomain).ToList();

        var parameters = new
        {
            ThreadIds = threadDataDbs.Select(t => t.ThreadId).ToArray(),
            Tags = threadDataDbs.Select(t => t.Tags).ToArray(),
            Titles = threadDataDbs.Select(t => t.Title).ToArray(),
            TitleTokenizeds = threadDataDbs.Select(t => t.TitleTokenized).ToArray(),
            IsValids = threadDataDbs.Select(t => t.IsValid).ToArray(),
            IsLockeds = threadDataDbs.Select(t => t.IsLocked).ToArray()
        };

        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SQLCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ UpdateThreadsMetadataAsync: 批量更新帖子元数据失败，涉及数量: {Count}", threads.Count);
            throw;
        }
    }

    public async Task UpdateThreadContentAsync(NpgsqlTransaction transaction, ThreadData threadData)
    {
        const string SQLCommand = """
            -- 更新帖子主数据
            -- 同步首楼正文、分词与附件列表
            UPDATE posts_main 
            SET 
                first_message_content = @FirstMessageContent,
                content_tokenized = @ContentTokenized,
                attachment_urls = @AttachmentUrls::jsonb
            WHERE 
                thread_id = @ThreadId;
            """;

        var threadDataDb = ThreadDataDb.FromDomain(threadData);

        var parameters = new
        {
            threadDataDb.ThreadId,
            threadDataDb.FirstMessageContent,
            threadDataDb.ContentTokenized,
            threadDataDb.AttachmentUrls
        };

        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SQLCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ UpsertThreadAsync: 更新帖子 {ThreadName}({ThreadId})  的首楼消息内容时数据库操作失败！", threadData.Title, threadData.ThreadId);
            throw;
        }
    }

    public async Task UpdateThreadReplayCountAsync(NpgsqlTransaction transaction, ulong threadId, int replyCount, DateTimeOffset lastActiveAt)
    {
        const string SQLCommand = """
            -- 更新帖子主数据
            -- 只更新回复数与活跃时间（GREATEST 防止乱序事件导致时间回退）
            UPDATE posts_main 
            SET 
                reply_count = @ReplyCount,
                last_active_at = GREATEST(last_active_at, @LastActiveAt)
            WHERE 
                thread_id = @ThreadId;
            """;

        var parameters = new
        {
            ReplyCount = replyCount,
            LastActiveAt = lastActiveAt.ToUniversalTime(),
            ThreadId = threadId.ToDbId()
        };

        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SQLCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ UpsertThreadAsync: 更新帖子 {threadId} 的新回复数: {replyCount}  时数据库操作失败！", threadId);
            throw;
        }
    }

    public async Task ReplaceTagsJunction(NpgsqlTransaction transaction, ThreadData threadData)
    {
        if (threadData.TagsId is null) return;

        const string SqlCommand = """
            -- 删除旧标签关系
            DELETE FROM post_tags_junction
            WHERE thread_id = @ThreadId;

            -- 批量插入新的帖子与应用标签的关系
            -- 使用 unnest, 将这个新帖子与它所拥有的标签ID一一对应并插入关系表。
            INSERT INTO post_tags_junction (thread_id, tag_id, channel_id, created_at)
            SELECT 
                @ThreadId,
                tag_id,
                @ChannelId,
                @CreatedAt
            FROM UNNEST(@AppliedTagIds) AS tag_id
            ON CONFLICT (thread_id, tag_id) DO NOTHING;
            """;

        var threadDataDb = ThreadDataDb.FromDomain(threadData);

        var parameters = new
        {
            threadDataDb.ThreadId,
            threadDataDb.ChannelId,
            threadDataDb.CreatedAt,
            AppliedTagIds = threadDataDb.TagsId.ToArray(),
        };
        try
        {
            // 执行
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SqlCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ ForumThreadToDBAsync: 插入帖子 {ThreadName}({ThreadId}) 的 Tags 关系时数据库操作失败！", threadData.Title, threadData.ThreadId);
            throw;
        }
    }

    public async Task UpdateThreadReactionAsync(NpgsqlTransaction transaction, ulong threadId, NumericUpdateType reactionUpdateType)
    {
        const string UpdateReactionCountSqlCommand = """
            UPDATE posts_main
            SET 
                reaction_count = reaction_count + @Amount
            WHERE 
                thread_id = @ThreadId;
            """;
        try
        {
            int amount = reactionUpdateType switch
            {
                NumericUpdateType.Increase => 1,
                NumericUpdateType.Decrease => -1,
                _ => throw new ArgumentOutOfRangeException(nameof(reactionUpdateType), $"未知枚举类型: {reactionUpdateType}")
            };

            var parameters = new
            {
                ThreadId = threadId.ToDbId(),
                Amount = amount
            };

            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(UpdateReactionCountSqlCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ UpdateThreadReactionAsync: 更新帖子 {ThreadId} 反应记数时发生数据库错误。", threadId);
            throw;
        }
    }

    public async Task InsertThreadReactionAsync(NpgsqlTransaction transaction, ulong userId, ulong threadId, IEmote emote)
    {
        const string UpdateReactionCountSqlCommand = """
            INSERT INTO post_reactions (
                thread_id,
                user_id,
                emoji
            )
            VALUES (
                @ThreadId,
                @UserId,
                @Emoji
            )
            ON CONFLICT (user_id, thread_id, emoji) DO NOTHING;
            """;
        try
        {

            var parameters = new
            {
                UserId = userId.ToDbId(),
                ThreadId = threadId.ToDbId(),
                Emoji = emote.ToString()
            };

            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(UpdateReactionCountSqlCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ InsertThreadReactionAsync: 插入帖子 {ThreadId} 反应信息时发生数据库错误。", threadId);
            throw;
        }
    }

    public async Task DeleteThreadReactionAsync(NpgsqlTransaction transaction, ulong userId, ulong threadId, IEmote emote)
    {
        const string UpdateReactionCountSqlCommand = """
            DELETE FROM post_reactions 
            WHERE 
                thread_id = @ThreadId
                AND user_id = @UserId
                AND emoji = @Emoji;
            """;
        try
        {

            var parameters = new
            {
                UserId = userId.ToDbId(),
                ThreadId = threadId.ToDbId(),
                Emoji = emote.ToString()
            };

            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(UpdateReactionCountSqlCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ DeleteThreadReactionAsync: 删除帖子 {ThreadId} 反应信息时发生数据库错误。", threadId);
            throw;
        }
    }

    public async Task UpsertPostMemberAsync(NpgsqlTransaction transaction, PostMemberData postMemberData)
    {
        const string SqlCommand = """
            INSERT INTO post_members (
                user_id, thread_id, is_thread_owner, 
                first_join_at, last_join_at,
                message_count, is_leave,
                last_message_id, last_message_at
                -- `last_leave_at` 字段在插入时不提供，默认为 NULL
            )
            VALUES (
                @UserId, @ThreadId, @IsThreadOwner,
                @FirstJoinAt, @LastJoinAt,
                -- 首次加入，消息数为1，is_leave为false
                1, false, 
                @LastMessageId, @LastMessageAt
            )
            -- 冲突的目标是 (user_id, thread_id) 这个联合唯一键
            ON CONFLICT (user_id, thread_id) DO UPDATE 
            SET
                -- 无论如何都更新这些字段
                message_count = post_members.message_count +1,

                -- 使用 CASE 语句来处理不同情况

                -- 更新为最新的消息
                last_message_id = CASE
                                    WHEN EXCLUDED.last_message_id IS NOT NULL
                                    THEN EXCLUDED.last_message_id
                                    ELSE post_members.last_message_id
                                END,
                -- 更新为最新的消息时间
                last_message_at = CASE
                                    WHEN EXCLUDED.last_message_at IS NOT NULL
                                    THEN EXCLUDED.last_message_at
                                    ELSE post_members.last_message_at
                                END,
                
                -- 如果旧记录是“已离开”状态，那么这次就是“重新加入”
                -- 需要将 is_leave 设回 false，并更新 last_join_at
                is_leave = false,
                last_join_at = CASE 
                                WHEN post_members.is_leave = true -- 当之前是离开状态时
                                THEN EXCLUDED.last_join_at       -- 更新“最后加入时间”
                                ELSE post_members.last_join_at   -- 否则，保持原来的“最后加入时间”不变
                            END;
            """;

        var postMemberDataDb = PostMemberDataDb.FromDomain(postMemberData);

        var parameters = new
        {
            postMemberDataDb.UserId,
            postMemberDataDb.ThreadId,
            postMemberDataDb.IsThreadOwner,
            postMemberDataDb.FirstJoinAt,
            postMemberDataDb.LastJoinAt,
            // postMemberDataDb.LeaveAt,
            // postMemberDataDb.IsLeave,
            // postMemberDataDb.MessageCount,
            postMemberDataDb.LastMessageId,
            postMemberDataDb.LastMessageAt
        };
        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SqlCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ InsertTagsJunction: 为帖子 {ThreadId} 插入或更新用户 {UserId} 的数据时数据库操作失败！", postMemberData.ThreadId, postMemberData.UserId);
            throw;
        }
    }

    public async Task RemovePostMemberAsync(NpgsqlTransaction transaction, ulong userId, ulong threadId)
    {
        const string SqlCommand = """
            UPDATE post_members 
            SET
                is_leave = true,
                last_leave_at = NOW()
            WHERE 
                user_id = @UserId AND thread_id = @ThreadId;
            """;

        var parameters = new
        {
            UserId = userId.ToDbId(),
            ThreadId = threadId.ToDbId()
        };

        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SqlCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ InsertTagsJunction: 从帖子 {ThreadId} 软删除用户 {UserId} 时数据库操作失败！", threadId, userId);
            throw;
        }
    }

    public async Task UpdatePostMemberMsgCountAsync(NpgsqlTransaction transaction, ulong userId, ulong threadId, NumericUpdateType reactionUpdateType, int count = 1)
    {
        const string SqlCommand = """
            UPDATE post_members 
            SET
                message_count = message_count + @Amount
            WHERE 
                user_id = @UserId AND thread_id = @ThreadId;
            """;

        int amount = reactionUpdateType switch
        {
            NumericUpdateType.Increase => count,
            NumericUpdateType.Decrease => -count,
            _ => throw new ArgumentOutOfRangeException(nameof(reactionUpdateType), $"未知枚举类型: {reactionUpdateType}")
        };

        var parameters = new
        {
            UserId = userId.ToDbId(),
            ThreadId = threadId.ToDbId(),
            Amount = amount
        };

        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SqlCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ InsertTagsJunction: 为帖子 {ThreadId} 更新用户 {UserId} 发言记数时数据库操作失败！", threadId, userId);
            throw;
        }
    }

    public async Task UpdatePostWorkAsync(NpgsqlTransaction transaction, ulong threadId, string updatedJumpUrl, DateTimeOffset updatedAt)
    {
        const string SqlCommand = """
            UPDATE posts_main 
            SET
                updated_at = @UpdatedAt,
                updated_jump_url = @UpdatedJumpUrl,
                update_count = update_count + 1
            WHERE 
                thread_id = @ThreadId;
            """;

        var parameters = new
        {
            UpdatedAt = updatedAt,
            UpdatedJumpUrl = updatedJumpUrl,
            ThreadId = threadId.ToDbId()
        };

        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            await transaction.Connection.ExecuteAsync(SqlCommand, parameters, transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ UpdatePostWorkAsync: 为帖子 {ThreadId} 更新作品更新信息时数据库操作失败！", threadId);
            throw;
        }
    }

    /// <summary>
    /// 作品更新 RPC 读取并锁定目标帖子的最小快照。
    /// </summary>
    internal sealed record PostWorkUpdateTarget(
        ulong ThreadId,
        ulong AuthorId,
        ulong ChannelId,
        ulong GuildId,
        string JumpUrl,
        DateTimeOffset? UpdatedAt,
        string? UpdatedJumpUrl,
        int UpdateCount,
        bool IsDeleted);

    /// <summary>
    /// 在事务内以 <c>FOR UPDATE</c> 行锁读取指定帖子的作品更新目标信息。
    /// </summary>
    internal async Task<PostWorkUpdateTarget?> GetPostForWorkUpdateAsync(NpgsqlTransaction transaction, ulong threadId)
    {
        const string SqlCommand = """
            SELECT
                thread_id AS ThreadId,
                author_id AS AuthorId,
                channel_id AS ChannelId,
                guild_id AS GuildId,
                jump_url AS JumpUrl,
                updated_at AS UpdatedAt,
                updated_jump_url AS UpdatedJumpUrl,
                update_count AS UpdateCount,
                is_deleted AS IsDeleted
            FROM posts_main
            WHERE thread_id = @ThreadId
            FOR UPDATE;
            """;

        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            var row = await transaction.Connection.QuerySingleOrDefaultAsync<PostWorkUpdateTargetRow>(
                SqlCommand,
                new { ThreadId = threadId.ToDbId() },
                transaction);

            if (row is null)
            {
                return null;
            }

            return new PostWorkUpdateTarget(
                row.ThreadId.ToDiscordId(),
                row.AuthorId.ToDiscordId(),
                row.ChannelId.ToDiscordId(),
                row.GuildId.ToDiscordId(),
                row.JumpUrl,
                row.UpdatedAt,
                row.UpdatedJumpUrl,
                row.UpdateCount,
                row.IsDeleted);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ GetPostForWorkUpdateAsync: 读取并锁定帖子 {ThreadId} 失败！", threadId);
            throw;
        }
    }

    /// <summary>
    /// 在事务内记录一次作品更新并返回自增后的 <c>update_count</c>（帖子不存在或已软删除时返回 <c>null</c>）。
    /// 保留 <c>author_id</c> 不变，通过更新 <c>updated_at</c> 触发 PG 触发器 T.5 与 T.6。
    /// </summary>
    internal async Task<int?> RecordPostWorkUpdateAsync(
        NpgsqlTransaction transaction,
        ulong threadId,
        string updatedJumpUrl,
        DateTimeOffset updatedAt)
    {
        const string SqlCommand = """
            UPDATE posts_main
            SET
                updated_at = @UpdatedAt,
                updated_jump_url = @UpdatedJumpUrl,
                update_count = update_count + 1
            WHERE
                thread_id = @ThreadId
                AND is_deleted = FALSE
            RETURNING update_count;
            """;

        var parameters = new
        {
            UpdatedAt = updatedAt.ToUniversalTime(),
            UpdatedJumpUrl = updatedJumpUrl,
            ThreadId = threadId.ToDbId()
        };

        try
        {
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            return await transaction.Connection.QuerySingleOrDefaultAsync<int?>(
                SqlCommand,
                parameters,
                transaction);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ RecordPostWorkUpdateAsync: 为帖子 {ThreadId} 记录作品更新失败！", threadId);
            throw;
        }
    }

    /// <summary>Dapper 映射行（BIGINT -> long，避免无符号整型映射差异）。</summary>
    private sealed class PostWorkUpdateTargetRow
    {
        public long ThreadId { get; set; }
        public long AuthorId { get; set; }
        public long ChannelId { get; set; }
        public long GuildId { get; set; }
        public string JumpUrl { get; set; } = string.Empty;
        public DateTimeOffset? UpdatedAt { get; set; }
        public string? UpdatedJumpUrl { get; set; }
        public int UpdateCount { get; set; }
        public bool IsDeleted { get; set; }
    }

    /// <summary>
    /// 软删除一个帖子。
    /// 这将通过更新 is_deleted 标志来触发数据库中的 handle_post_soft_delete 触发器，
    /// 该触发器会处理所有相关的级联软删除和清理操作。
    /// </summary>
    /// <param name="threadId">要删除的帖子的ID</param>
    /// <returns>受影响的行数 (成功则为1, 否则为0)。</returns>
    public async Task<int> SoftDeleteThreadAsync(NpgsqlTransaction transaction, ulong threadId)
    {
        const string SQLCommand = """
            UPDATE posts_main
            SET 
                is_deleted = TRUE,
                delete_at = NOW() -- 记录删除时间
            WHERE 
                thread_id = @ThreadId AND is_deleted = FALSE;
            """;

        try
        {
            var parameters = new { ThreadId = threadId.ToDbId() };
            
            if (transaction.Connection is null) throw new InvalidOperationException("事务连接为 null");
            int affectedRows = await transaction.Connection.ExecuteAsync(SQLCommand, parameters, transaction);

            return affectedRows;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "软删除帖子 {ThreadId} 时发生数据库错误。", threadId);
            throw;
        }
    }
}