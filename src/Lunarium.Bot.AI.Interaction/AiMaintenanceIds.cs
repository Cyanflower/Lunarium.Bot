using Lunarium.Bot.Framework.Interaction;

namespace Lunarium.Bot.AI.Interaction;

/// <summary>
/// <c>Lunarium.Bot.AI.Interaction</c> 统一的组件与模态窗 CustomId 常量。
/// </summary>
public static class AiMaintenanceIds
{
    /// <summary>顶层斜杠命令组名（Discord 强制拉丁字母全小写）。</summary>
    public const string SlashGroupName = "llm配置";

    /// <summary>配置编辑会话的 CustomId 前缀。</summary>
    public const string ConfigEditorScope = "aicfg";

    /// <summary>运维日志频道缺 Key 入口按钮标识（<c>scope:action:session</c>）。</summary>
    public const string KeyEntryButtonCustomIdString = "ai:key:entry";

    public static CustomId KeyEntryButtonCustomId => new("ai", "key", "entry");

    /// <summary>设置运行期内存 API Key 的模态窗 CustomId。</summary>
    public const string KeySetModalCustomId = "ai-key-set";

    /// <summary>原子覆写磁盘密钥文件的模态窗 CustomId。</summary>
    public const string KeyOverwriteModalCustomId = "ai-key-overwrite";

    /// <summary>密钥输入模态窗字段 CustomId。</summary>
    public const string KeyFieldCustomId = "key";
}
