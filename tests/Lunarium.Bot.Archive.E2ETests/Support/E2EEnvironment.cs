using System.Globalization;

namespace Lunarium.Bot.Archive.E2ETests.Support;

internal sealed class E2EEnvironment
{
    public required string RepoRoot { get; init; }
    public required ulong GuildId { get; init; }
    public required ulong SandboxCategoryId { get; init; }
    public required string AgentBotToken { get; init; }
    public required string ArchiveBotToken { get; init; }

    public static E2EEnvironment Load()
    {
        var repoRoot = FindRepoRoot();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var relativePath in new[]
                 {
                     "tests/agent/.env",
                     "tests/environment/guild.env",
                     "tests/environment/bot-env-config/archive.env",
                 })
        {
            LoadDotEnv(Path.Combine(repoRoot, relativePath), values);
        }

        foreach (var key in values.Keys.ToList())
        {
            var overrideValue = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(overrideValue))
            {
                values[key] = overrideValue;
            }
        }

        return new E2EEnvironment
        {
            RepoRoot = repoRoot,
            GuildId = ParseUlong(GetRequired(values, "TEST_GUILD"), "TEST_GUILD"),
            SandboxCategoryId = ParseUlong(
                GetRequired(values, "AGENT_SANDBOX_CATEGORY_ID"),
                "AGENT_SANDBOX_CATEGORY_ID"),
            AgentBotToken = GetRequired(values, "AGENT_BOT_TOKEN"),
            ArchiveBotToken = GetRequired(values, "ARCHIVE_BOT_TOKEN"),
        };
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Lunarium.Bot.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            $"找不到仓库根目录（从 {AppContext.BaseDirectory} 向上未找到 Lunarium.Bot.slnx）");
    }

    private static void LoadDotEnv(string path, Dictionary<string, string> values)
    {
        if (!File.Exists(path))
        {
            return;
        }

        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (value.Length >= 2
                && ((value[0] == '"' && value[^1] == '"')
                    || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }

            values[key] = value;
        }
    }

    private static string GetRequired(Dictionary<string, string> values, string key)
    {
        var environmentValue = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrWhiteSpace(environmentValue))
        {
            return environmentValue;
        }

        if (values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        throw new InvalidOperationException(
            $"缺少 E2E 配置 {key}；请准备 tests/agent/.env、tests/environment/guild.env、"
            + $"tests/environment/bot-env-config/archive.env，或通过进程环境变量提供。");
    }

    private static ulong ParseUlong(string value, string key)
    {
        if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new InvalidOperationException($"E2E 配置 {key} 不是有效的 snowflake ID: {value}");
        }

        return parsed;
    }
}
