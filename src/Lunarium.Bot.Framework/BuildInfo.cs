using System.Reflection;

namespace Lunarium.Bot.Framework;

/// <summary>开始运行时由 <c>build/Bot.props</c> 写入的 git commit（带 <c>-dirty</c> 时表示有未提交修改）。</summary>
public static class BuildInfo
{
    public static string Commit { get; } = ResolveCommit();

    private static string ResolveCommit()
    {
        var value = Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        return string.IsNullOrWhiteSpace(value) ? "unknown" : value;
    }
}
