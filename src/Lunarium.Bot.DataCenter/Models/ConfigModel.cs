using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Logging;
using Npgsql;

namespace Lunarium.Bot.DataCenter.Models;

/// <summary>
/// <c>Lunarium.Bot.DataCenter</c> 主配置（对应单文件 <c>appsettings.json</c>；所有密钥仅走独立密钥文件或环境变量）。
/// </summary>
public sealed class DataCenterConfig : BotConfig<DataCenterGuildConfig>
{
    public const string DefaultBotTokenEnvVar = "DATACENTER_BOT_TOKEN";
    public const int DefaultRpcPort = 52003;
    public const string DefaultRpcAuthTokenEnvVar = "DATACENTER_RPC_TOKEN";

    public DataCenterConfig()
    {
        DeployerConfig.BotTokenEnvVar = DefaultBotTokenEnvVar;
    }

    /// <summary>PostgreSQL 连接配置（密码仅从 <see cref="DatabaseConfig.PasswordFile"/> 或环境变量读取）。</summary>
    public DatabaseConfig Database { get; set; } = new();

    /// <summary>全局扫描排除过滤规则。</summary>
    public ScanFilterConfig ScanFilters { get; set; } = new();

    /// <summary>可选：定时任务报告线程频道 ID（为 <c>0</c> 时回落 <c>DeployerConfig.LogChannelId</c>）。</summary>
    public ulong LogThreadId { get; set; }

    /// <summary>
    /// 是否启用 24 小时 Discord 附件签名 URL 定时刷新任务（<c>UrlSignedInfoCacheSyncAsyncJob</c> 与 <c>UrlSignedInfoCacheCheckAsyncJob</c>）。
    /// 当 StarHopping R2 全量迁移完成且旧消费端下线后，可设为 <see langword="false"/> 以卸载每日 Discord REST 续签请求。
    /// </summary>
    public bool EnableUrlRefreshJob { get; set; } = true;

    /// <summary>积分计算参数配置。</summary>
    public CreditConfig CreditConfig { get; set; } = new();

    /// <summary>分析报告频道展示排序（键为分类名称，值越小越靠前）。</summary>
    public Dictionary<string, int> ChannelOrder { get; set; } = new();

    /// <summary>解析任务报告目标频道 ID（优先 <see cref="LogThreadId"/>，为 <c>0</c> 回落 <c>DeployerConfig.LogChannelId</c>）。</summary>
    public ulong ResolveJobLogChannelId() =>
        LogThreadId != 0 ? LogThreadId : DeployerConfig.LogChannelId;

    protected override IEnumerable<ValidationResult> ValidateAdditional(ValidationContext validationContext)
    {
        foreach (var r in ConfigValidation.Check(Database, nameof(Database)))
        {
            yield return r;
        }

        foreach (var r in ConfigValidation.Check(ScanFilters, nameof(ScanFilters)))
        {
            yield return r;
        }

        foreach (var r in ConfigValidation.Check(CreditConfig, nameof(CreditConfig)))
        {
            yield return r;
        }

        if (GuildConfigs.Count == 0)
        {
            yield return new ValidationResult("至少需要配置一个服务器", [nameof(GuildConfigs)]);
        }
    }
}

/// <summary>结构化 PostgreSQL 连接配置（禁止在配置文件中写入明文密码）。</summary>
public sealed class DatabaseConfig : IValidatableObject
{
    public const string DefaultPasswordEnvVar = "DATACENTER_DB_PASSWORD";

    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 52001;
    public string Database { get; set; } = "LunariumBot.NET.DB";
    public string Username { get; set; } = "LunariumBot.NET";
    public string? PasswordFile { get; set; }
    public string? PasswordEnvVar { get; set; } = DefaultPasswordEnvVar;
    public string SslMode { get; set; } = "Require";
    public bool IncludeErrorDetail { get; set; } = true;
    public int CommandTimeoutSeconds { get; set; } = 30;
    public int ConnectTimeoutSeconds { get; set; } = 15;
    public int MaxPoolSize { get; set; } = 100;

    public string? ResolvePassword(ILogger? logger = null)
    {
        var envVar = string.IsNullOrWhiteSpace(PasswordEnvVar) ? DefaultPasswordEnvVar : PasswordEnvVar.Trim();
        return SecretFileReader.ReadSecret(PasswordFile, envVar, logger, "Database.PasswordFile");
    }

    public SslMode ParseSslMode()
    {
        if (Enum.TryParse<SslMode>(SslMode?.Trim(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        return Npgsql.SslMode.Require;
    }

    public string BuildConnectionString(ILogger? logger = null)
    {
        var password = ResolvePassword(logger);
        if (string.IsNullOrEmpty(password))
        {
            var envVar = string.IsNullOrWhiteSpace(PasswordEnvVar) ? DefaultPasswordEnvVar : PasswordEnvVar.Trim();
            throw new InvalidOperationException(
                $"未找到数据库密码，请配置 Database.PasswordFile 或设置环境变量 {envVar}。");
        }

        // Npgsql 11 不允许 TrustServerCertificate 与部分 SslMode 混用；自签证书场景直接使用 SslMode.Require。
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = Host.Trim(),
            Port = Port,
            Database = Database.Trim(),
            Username = Username.Trim(),
            Password = password,
            SslMode = ParseSslMode(),
            IncludeErrorDetail = IncludeErrorDetail,
            CommandTimeout = CommandTimeoutSeconds,
            Timeout = ConnectTimeoutSeconds,
            MaxPoolSize = MaxPoolSize,
            ClientEncoding = "UTF8",
            ApplicationName = "Lunarium.Bot.DataCenter",
        };

        return builder.ConnectionString;
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Host))
        {
            yield return new ValidationResult("Host 不能为空", [nameof(Host)]);
        }

        if (Port is < 1 or > 65535)
        {
            yield return new ValidationResult($"Port 必须在 1..65535 之间，当前值为 {Port}", [nameof(Port)]);
        }

        if (string.IsNullOrWhiteSpace(Database))
        {
            yield return new ValidationResult("Database 不能为空", [nameof(Database)]);
        }

        if (string.IsNullOrWhiteSpace(Username))
        {
            yield return new ValidationResult("Username 不能为空", [nameof(Username)]);
        }

        if (!Enum.TryParse<SslMode>(SslMode?.Trim(), ignoreCase: true, out var mode) || !Enum.IsDefined(mode))
        {
            yield return new ValidationResult($"不支持的 SslMode: '{SslMode}'", [nameof(SslMode)]);
        }

        if (CommandTimeoutSeconds is < 1 or > 300)
        {
            yield return new ValidationResult("CommandTimeoutSeconds 必须在 1..300 之间", [nameof(CommandTimeoutSeconds)]);
        }

        if (ConnectTimeoutSeconds is < 1 or > 120)
        {
            yield return new ValidationResult("ConnectTimeoutSeconds 必须在 1..120 之间", [nameof(ConnectTimeoutSeconds)]);
        }

        if (MaxPoolSize is < 1 or > 500)
        {
            yield return new ValidationResult("MaxPoolSize 必须在 1..500 之间", [nameof(MaxPoolSize)]);
        }
    }
}

/// <summary>全局扫描排除过滤配置。</summary>
public sealed class ScanFilterConfig : IValidatableObject
{
    public List<ulong> ExcludeGuildIds { get; set; } = new();
    public List<ulong> ExcludeChannelIds { get; set; } = new();
    public List<ulong> ExcludeCategoryIds { get; set; } = new();

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var r in ConfigValidation.CheckIdList(ExcludeGuildIds, nameof(ExcludeGuildIds)))
        {
            yield return r;
        }

        foreach (var r in ConfigValidation.CheckIdList(ExcludeChannelIds, nameof(ExcludeChannelIds)))
        {
            yield return r;
        }

        foreach (var r in ConfigValidation.CheckIdList(ExcludeCategoryIds, nameof(ExcludeCategoryIds)))
        {
            yield return r;
        }
    }
}

/// <summary>单个服务器的 DataCenter 专属配置。</summary>
public sealed class DataCenterGuildConfig : IValidatableObject
{
    /// <summary>本服务器允许执行管理维护命令的身份组 ID（允许为空列表）。</summary>
    public List<ulong> AdminRoleIds { get; set; } = new();

    /// <summary>是否启用本服务器的数据扫描与活跃帖轮询。</summary>
    public bool EnableScan { get; set; } = true;

    /// <summary>有效作品频道映射（决定数据库 <c>is_valid</c> 字段与实时监控范围）。</summary>
    public Dictionary<string, ulong> ValidChannels { get; set; } = new();

    /// <summary>可选：本服务器的数据分析报告配置。</summary>
    public GuildAnalysisConfig? Analysis { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var r in ConfigValidation.CheckIdList(AdminRoleIds, nameof(AdminRoleIds)))
        {
            yield return r;
        }

        if (ValidChannels is null)
        {
            yield return new ValidationResult("ValidChannels 不能为空", [nameof(ValidChannels)]);
        }
        else
        {
            foreach (var (name, channelId) in ValidChannels)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    yield return new ValidationResult("ValidChannels 中存在空白频道名称", [nameof(ValidChannels)]);
                }

                if (channelId == 0)
                {
                    yield return new ValidationResult($"ValidChannels[{name}] 不能为 0", [nameof(ValidChannels)]);
                }
            }
        }

        if (Analysis is not null)
        {
            foreach (var r in ConfigValidation.Check(Analysis, nameof(Analysis)))
            {
                yield return r;
            }
        }
    }
}

/// <summary>单个服务器的数据分析报告配置。</summary>
public sealed class GuildAnalysisConfig : IValidatableObject
{
    /// <summary>接收数据分析报告的 Dashboard 频道 ID。</summary>
    [SnowflakeId]
    public ulong DashboardChannelId { get; set; }

    /// <summary>分类名称到频道 ID 的映射（例如："男性向": 123...）。</summary>
    public Dictionary<string, ulong> CategoryChannels { get; set; } = new();

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (CategoryChannels is null)
        {
            yield return new ValidationResult("CategoryChannels 不能为空", [nameof(CategoryChannels)]);
            yield break;
        }

        foreach (var (category, channelId) in CategoryChannels)
        {
            if (string.IsNullOrWhiteSpace(category))
            {
                yield return new ValidationResult("CategoryChannels 中存在空白分类名称", [nameof(CategoryChannels)]);
            }

            if (channelId == 0)
            {
                yield return new ValidationResult($"CategoryChannels[{category}] 不能为 0", [nameof(CategoryChannels)]);
            }
        }
    }
}

/// <summary>积分计算参数配置。</summary>
public sealed class CreditConfig : IValidatableObject
{
    /// <summary>发送消息所获得的积分设置。</summary>
    public CreditLevelSettings ForMessage { get; set; } = new();

    /// <summary>创建主题（帖子）所获得的积分设置。</summary>
    public CreditLevelSettings ForThread { get; set; } = new();

    /// <summary>更新内容所获得的积分设置。</summary>
    public CreditLevelSettings ForUpdate { get; set; } = new();

    /// <summary>所在频道积分因数。</summary>
    public Dictionary<ulong, int> ChannelFactor { get; set; } = new();

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ForMessage is null)
        {
            yield return new ValidationResult("ForMessage 不能为空", [nameof(ForMessage)]);
        }

        if (ForThread is null)
        {
            yield return new ValidationResult("ForThread 不能为空", [nameof(ForThread)]);
        }

        if (ForUpdate is null)
        {
            yield return new ValidationResult("ForUpdate 不能为空", [nameof(ForUpdate)]);
        }

        if (ChannelFactor is null)
        {
            yield return new ValidationResult("ChannelFactor 不能为空", [nameof(ChannelFactor)]);
            yield break;
        }

        if (ChannelFactor.ContainsKey(0))
        {
            yield return new ValidationResult("ChannelFactor 中存在为 0 的频道 ID", [nameof(ChannelFactor)]);
        }
    }
}

public sealed class CreditLevelSettings
{
    public int Level1 { get; set; }
    public int Level2 { get; set; }
    public int Level3 { get; set; }
}

public enum CreditLevel
{
    Level1 = 1,
    Level2 = 2,
    Level3 = 3
}
