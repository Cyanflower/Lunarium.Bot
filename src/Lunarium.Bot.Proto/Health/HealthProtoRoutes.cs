namespace Lunarium.Bot.Proto.Health;

/// <summary>
/// <c>Lunarium.Bot.HealthMonitor</c> 内部 HTTP 上报路由常量（全部使用 <c>POST</c> + <c>application/json</c>）。
/// <para>
/// HTTP 状态码统一约定：
/// <list type="bullet">
///   <item><c>200 OK</c>：正常接收；或 <c>RunId</c> 已失效时返回 <c>{ Accepted = false, NeedReRegister = true }</c>。</item>
///   <item><c>400 BadRequest</c>：JSON 非法、必填字段缺失或数值越界。</item>
///   <item><c>401 Unauthorized</c>：<c>X-Internal-Token</c> 鉴权失败。</item>
///   <item><c>413 RequestEntityTooLarge</c>：请求体超过服务端上限。</item>
///   <item><c>500 InternalServerError</c>：服务端内部未捕获异常。</item>
/// </list>
/// </para>
/// </summary>
public static class HealthProtoRoutes
{
    /// <summary>注册运行实例并获取 <c>AllocRunId</c> 与上报策略。</summary>
    public const string Register = "/api/health/register";

    /// <summary>高频进程与网关存活心跳。</summary>
    public const string Heartbeat = "/api/health/heartbeat";

    /// <summary>定时/后台任务开始执行上报。</summary>
    public const string JobStart = "/api/health/job/start";

    /// <summary>任务执行结束上报（含结果、摘要与下次预期时间）。</summary>
    public const string JobFinish = "/api/health/job/finish";

    /// <summary>非 Job 类运行期故障上报或恢复闭环。</summary>
    public const string Incident = "/api/health/incident";

    /// <summary>优雅停机报备。</summary>
    public const string Shutdown = "/api/health/shutdown";

    /// <summary>通用附属监控面板快照上报。</summary>
    public const string Panel = "/api/health/panel";
}

/// <summary>
/// 健康上报协议字段长度与集合上限（客户端发送前截断，服务端接收时二次兜底截断）。
/// </summary>
public static class HealthProtoLimits
{
    /// <summary>标识/名称类字段上限（<c>BotId</c> / <c>BinName</c> / <c>JobId</c> / <c>Category</c> / <c>DedupeKey</c> 等）。</summary>
    public const int MaxKeyLength = 128;

    /// <summary>短文案上限（<c>Title</c> / <c>StartMessage</c> / <c>Reason</c>）。</summary>
    public const int MaxTitleLength = 200;

    /// <summary>预格式化任务摘要上限（<c>FormatInfo</c>）。</summary>
    public const int MaxFormatInfoLength = 400;

    /// <summary>详细描述与错误摘要上限（<c>ErrorMessage</c> / <c>Detail</c>）。</summary>
    public const int MaxDetailLength = 1000;

    /// <summary>注册时随附的 <c>InitialJobs</c> 最大条数。</summary>
    public const int MaxInitialJobs = 64;

    /// <summary>附属面板描述上限。</summary>
    public const int MaxPanelDescriptionLength = 2000;

    /// <summary>单个附属面板字段数量上限。</summary>
    public const int MaxPanelFields = 12;

    /// <summary>附属面板字段名上限。</summary>
    public const int MaxPanelFieldNameLength = 128;

    /// <summary>附属面板字段值上限。</summary>
    public const int MaxPanelFieldValueLength = 512;

    /// <summary>单个 Bot 允许注册的附属面板上限。</summary>
    public const int MaxPanelsPerBot = 8;

    /// <summary>
    /// 按字符上限安全截断字符串；超限时保留末尾省略号 <c>…</c> 且总长度严格不超过 <paramref name="maxLength"/>。
    /// </summary>
    public static string? Truncate(string? value, int maxLength)
    {
        if (value is null || value.Length <= maxLength)
        {
            return value;
        }

        if (maxLength <= 0)
        {
            return string.Empty;
        }

        if (maxLength == 1)
        {
            return "…";
        }

        return string.Concat(value.AsSpan(0, maxLength - 1), "…");
    }
}
