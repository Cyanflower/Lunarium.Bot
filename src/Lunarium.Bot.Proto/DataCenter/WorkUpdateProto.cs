namespace Lunarium.Bot.Proto.DataCenter;

/// <summary>
/// 外部作品 Bot 上报作品更新的请求体（<see cref="DataCenterProtoRoutes.WorkUpdated"/>）。
/// <para>
/// 字段名使用 camelCase 且反序列化大小写不敏感；<c>ulong</c> ID 字段同时兼容 JSON 整数与数字字符串。
/// 为便于源生成反序列化与返回中文 <c>400</c> 校验原因，所有属性均不标记 C# <c>required</c>。
/// </para>
/// </summary>
public sealed record WorkUpdatedRequest
{
    /// <summary>必填：作品所在论坛帖子 ID（必须大于 0）。</summary>
    public ulong ThreadId { get; init; }

    /// <summary>必填：发布本次更新的用户 Discord ID（兼容代理楼主，必须大于 0）。</summary>
    public ulong AuthorId { get; init; }

    /// <summary>必填：幂等序列号（非空且不超过 128 字符，服务端按精确字符串匹配 10 分钟）。</summary>
    public string SequenceId { get; init; } = string.Empty;

    /// <summary>可选：发布处消息 ID；提供时必须大于 0，服务端可据此拼装跳转链接并尝试标记 <c>message_main.is_update = TRUE</c>。</summary>
    public ulong? MessageId { get; init; }

    /// <summary>可选：自定义更新跳转链接（绝对 <c>http</c>/<c>https</c> URI，不超过 512 字符）；与 <see cref="MessageId"/> 同时提供时优先使用此字段。</summary>
    public string? UpdatedJumpUrl { get; init; }

    /// <summary>可选：更新发生时间（ISO 8601）；未传或为 <c>null</c> 时默认使用服务端当前 UTC 时间。</summary>
    public DateTimeOffset? UpdatedAt { get; init; }
}

/// <summary>
/// 作品更新通知的响应体。
/// <para>
/// 成功（<c>200 OK</c>）时返回业务字段且不设置 <see cref="Message"/>；
/// 失败（非 <c>200</c>）时仅设置 <see cref="Message"/>，其余字段为 <c>null</c> 并由 <c>WhenWritingNull</c> 省略。
/// </para>
/// </summary>
public sealed record WorkUpdatedResponse
{
    /// <summary>成功时固定为 <c>true</c>。</summary>
    public bool? Updated { get; init; }

    /// <summary>本次更新对应的论坛帖子 ID。</summary>
    public ulong? ThreadId { get; init; }

    /// <summary>本次计入更新次数的作者/代理楼主 ID。</summary>
    public ulong? AuthorId { get; init; }

    /// <summary>本次请求对应的幂等序列号。</summary>
    public string? SequenceId { get; init; }

    /// <summary>更新后的帖子累计更新次数。</summary>
    public int? UpdateCount { get; init; }

    /// <summary>实际写入的更新时间（UTC）。</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>实际写入的更新跳转链接。</summary>
    public string? UpdatedJumpUrl { get; init; }

    /// <summary>失败原因（仅非 <c>200</c> 响应设置）。</summary>
    public string? Message { get; init; }
}
