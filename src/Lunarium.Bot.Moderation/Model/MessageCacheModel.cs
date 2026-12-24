using Discord;

namespace Lunarium.Bot.Moderation.Model;

/// <summary>缓存中的单条论坛帖子消息（用于规则检测、2 分钟连发合并、幽灵顶帖与 AI 调查工具）。</summary>
public sealed class CachedForumMessage
{
    public ulong MessageId { get; init; }
    public ulong GuildId { get; init; }
    public ulong ForumChannelId { get; init; }
    public ulong ThreadId { get; init; }
    public ulong AuthorId { get; init; }
    public string AuthorDisplayName { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>截断后的消息正文快照（上限 500 字符），供证据卡片与 AI 调查阅读。</summary>
    public string Content { get; init; } = string.Empty;

    /// <summary>原始去噪后的可见有效字数。</summary>
    public int VisibleCharCount { get; init; }

    /// <summary>是否包含非 GIF 附件或转发消息快照（视为实质内容）。</summary>
    public bool HasSubstantiveMedia { get; init; }

    /// <summary>附件/贴纸/转发的简短摘要（如 <c>图片x2</c>、<c>贴纸x1</c>）。</summary>
    public string? MediaSummary { get; init; }

    /// <summary>单条是否判定为低信息量。</summary>
    public bool IsLowInformation { get; init; }

    /// <summary>
    /// 2 分钟内同帖连续拆分发言合并后达到实质字数（或补发实质附件）时置为 <c>true</c>，撤销本条的低信息量标记。
    /// </summary>
    public bool IsLowInfoRevokedByBurst { get; set; }

    /// <summary>精确重复键（含自定义表情/纯贴纸归一化；含实质附件/转发时为 <c>null</c>）。</summary>
    public string? StrictKey { get; init; }

    /// <summary>是否使用 Reply 功能回复了他人消息（自己回复自己为 <c>false</c>）。</summary>
    public bool IsReplyToOther { get; init; }

    public ulong? ReferencedMessageId { get; init; }
    public ulong? ReferencedAuthorId { get; init; }

    /// <summary>发言时作者是否属于管理或豁免身份组（入缓存保留上下文与对话插话判据，但永不触发规则与幽灵顶帖）。</summary>
    public bool IsExemptAuthor { get; init; }

    public DateTimeOffset? DeletedAt { get; set; }
    public DeleteActorKind DeleteActorKind { get; set; } = DeleteActorKind.Unknown;

    /// <summary>当前实际是否仍按低信息量计数。</summary>
    public bool IsEffectiveLowInfo => IsLowInformation && !IsLowInfoRevokedByBurst;

    public CachedForumMessage Clone() => new()
    {
        MessageId = MessageId,
        GuildId = GuildId,
        ForumChannelId = ForumChannelId,
        ThreadId = ThreadId,
        AuthorId = AuthorId,
        AuthorDisplayName = AuthorDisplayName,
        CreatedAt = CreatedAt,
        Content = Content,
        VisibleCharCount = VisibleCharCount,
        HasSubstantiveMedia = HasSubstantiveMedia,
        MediaSummary = MediaSummary,
        IsLowInformation = IsLowInformation,
        IsLowInfoRevokedByBurst = IsLowInfoRevokedByBurst,
        StrictKey = StrictKey,
        IsReplyToOther = IsReplyToOther,
        ReferencedMessageId = ReferencedMessageId,
        ReferencedAuthorId = ReferencedAuthorId,
        IsExemptAuthor = IsExemptAuthor,
        DeletedAt = DeletedAt,
        DeleteActorKind = DeleteActorKind,
    };
}

/// <summary>缓存中的论坛帖子元数据。</summary>
public sealed class CachedThreadMeta
{
    public ulong ThreadId { get; init; }
    public ulong GuildId { get; init; }
    public ulong ForumChannelId { get; init; }

    /// <summary>所属大分区（Discord Category）ID；0 表示未分类或旧缓存尚未补齐。</summary>
    public ulong CategoryId { get; set; }

    public string ForumName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public ulong OwnerId { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// 获取有效的帖子创建时间：优先采用非默认的 <see cref="CreatedAt"/>，
    /// 若缺失则对真实 Discord Snowflake 离线反推时间戳。
    /// </summary>
    public DateTimeOffset GetEffectiveCreatedAt()
    {
        if (CreatedAt > DateTimeOffset.UnixEpoch)
        {
            return CreatedAt;
        }

        // Discord Snowflake 左移 22 位为时间戳偏移，小于 2^22 的 ID 视为测试伪 ID。
        if (ThreadId >= (1UL << 22))
        {
            return SnowflakeUtils.FromSnowflake(ThreadId);
        }

        return DateTimeOffset.MinValue;
    }

    public CachedThreadMeta Clone() => new()
    {
        ThreadId = ThreadId,
        GuildId = GuildId,
        ForumChannelId = ForumChannelId,
        CategoryId = CategoryId,
        ForumName = ForumName,
        Title = Title,
        OwnerId = OwnerId,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
    };
}

/// <summary>单个服务器的 24h 缓存持久化快照。</summary>
public sealed class MessageWindowGuildBucket
{
    public ulong GuildId { get; set; }
    public List<CachedThreadMeta> Threads { get; set; } = [];
    public List<CachedForumMessage> Messages { get; set; } = [];
}

/// <summary>24h 滑动消息窗口的持久化根文档（<c>DocumentStore</c>）。</summary>
public sealed class MessageWindowDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<MessageWindowGuildBucket> Guilds { get; set; } = [];
}
