namespace Lunarium.Bot.Framework.AuthRuleEngine;

/// <summary>
/// 维护者鉴权身份集合：部署者 ID 列表 + 单值维护者 ID。
/// 各 Bot 的 <c>DeployerConfig</c> 类型各自独立，但鉴权语义统一走这里。
/// </summary>
public static class MaintainerIds
{
    /// <summary>合并部署者 ID 列表与维护者 ID，并忽略未配置的 0。</summary>
    public static HashSet<ulong> Build(IEnumerable<ulong> deployerIds, ulong maintainerId)
    {
        ArgumentNullException.ThrowIfNull(deployerIds);

        var ids = deployerIds.ToHashSet();
        if (maintainerId != 0)
        {
            ids.Add(maintainerId);
        }

        return ids;
    }
}
