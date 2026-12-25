using System.Globalization;
using System.Text.Json;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Enforcement;

/// <summary>
/// 风控单据本地文件存储层：每张单据一个独立 JSON 文件，活跃与归档分目录存放。
/// <para>
/// 目录结构（默认相对程序目录）：</para>
/// <code>
/// storage/ModerationCases/
/// ├── CaseId.json              发号器（由 ModerationCaseStore 维护）
/// ├── cases/mod-00001.json     活跃单据
/// └── archive/mod-00001.json   归档单据
/// </code>
/// <para>写入一律使用同目录 .tmp + 原子改名；归档使用同盘 File.Move。</para>
/// </summary>
public sealed class ModerationCaseLocalData
{
    private const string ActiveDirectoryName = "cases";
    private const string ArchiveDirectoryName = "archive";
    private const string CaseFilePrefix = "mod-";
    private const string CaseFileSuffix = ".json";

    private readonly ILogger _logger;
    private readonly IModerationHealthReporter _healthReporter;
    private readonly string _root;
    private readonly string _activeRoot;
    private readonly string _archiveRoot;

    public ModerationCaseLocalData(ILogger logger)
        : this(logger, null, healthReporter: null)
    {
    }

    public ModerationCaseLocalData(ILogger logger, string? storageDirectory)
        : this(logger, storageDirectory, healthReporter: null)
    {
    }

    internal ModerationCaseLocalData(
        ILogger logger,
        string? storageDirectory,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Enforcement.ModerationCaseLocalData");
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;

        var defaultRoot = Path.Combine(AppContext.BaseDirectory, "storage", "ModerationCases");
        _root = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(string.IsNullOrWhiteSpace(storageDirectory) ? defaultRoot : storageDirectory));
        _activeRoot = Path.Combine(_root, ActiveDirectoryName);
        _archiveRoot = Path.Combine(_root, ArchiveDirectoryName);
    }

    public string RootDirectory => _root;

    public string ActiveRoot => _activeRoot;

    public string ArchiveRoot => _archiveRoot;

    /// <summary>读取全部活跃单据。单个文件损坏只记录日志并跳过，不阻断启动。</summary>
    public IReadOnlyList<ModerationCase> LoadAllActive()
    {
        if (!Directory.Exists(_activeRoot))
        {
            return [];
        }

        var cases = new List<ModerationCase>();
        foreach (var path in Directory.EnumerateFiles(_activeRoot, $"{CaseFilePrefix}*{CaseFileSuffix}", SearchOption.TopDirectoryOnly))
        {
            var modCase = TryLoad(path);
            if (modCase is not null)
            {
                cases.Add(modCase);
            }
        }

        return cases.OrderBy(c => c.CaseId).ToList();
    }

    /// <summary>按 CaseId 读取（先活跃目录，再归档目录）。</summary>
    public ModerationCase? Load(int caseId)
    {
        var active = TryLoad(ActivePath(caseId));
        return active ?? TryLoad(ArchivePath(caseId));
    }

    /// <summary>原子保存单据：活跃目录已有则写活跃，归档目录已有则写归档，否则写入活跃目录。</summary>
    public void Save(ModerationCase modCase)
    {
        var directory = ResolveDirectory(modCase.CaseId);
        Directory.CreateDirectory(directory);

        var path = Path.Combine(directory, CaseFileName(modCase.CaseId));
        var tempPath = path + ".tmp";

        // 先在内存完成序列化，再动文件，避免留下半截内容。
        var json = JsonSerializer.Serialize(modCase, ModerationJsonContext.CaseFile.ModerationCase);

        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public bool ExistsActive(int caseId) => File.Exists(ActivePath(caseId));

    public bool ExistsArchived(int caseId) => File.Exists(ArchivePath(caseId));

    /// <summary>将活跃单据移动到归档目录（同盘 rename，幂等）。</summary>
    public void MoveToArchive(int caseId)
    {
        var source = ActivePath(caseId);
        if (!File.Exists(source))
        {
            return;
        }

        Directory.CreateDirectory(_archiveRoot);
        var destination = ArchivePath(caseId);
        if (File.Exists(destination))
        {
            throw new IOException($"归档单据文件已存在，拒绝覆盖: {destination}");
        }

        File.Move(source, destination);
        _logger.Info("风控单据已移入归档目录: Case={Case}, Destination={Destination}", ModerationCase.FormatId(caseId), destination);
    }

    /// <summary>将归档单据移动回活跃目录（同盘 rename，幂等）。</summary>
    public void MoveToActive(int caseId)
    {
        var source = ArchivePath(caseId);
        if (!File.Exists(source))
        {
            return;
        }

        Directory.CreateDirectory(_activeRoot);
        var destination = ActivePath(caseId);
        if (File.Exists(destination))
        {
            throw new IOException($"活跃单据文件已存在，拒绝覆盖: {destination}");
        }

        File.Move(source, destination);
        _logger.Info("风控单据已移回活跃目录: Case={Case}, Destination={Destination}", ModerationCase.FormatId(caseId), destination);
    }

    /// <summary>扫描活跃与归档目录中出现过的最大 CaseId，用于发号器对账。</summary>
    public int GetMaxCaseId()
    {
        var max = 0;
        max = Math.Max(max, GetMaxCaseIdIn(_activeRoot));
        max = Math.Max(max, GetMaxCaseIdIn(_archiveRoot));
        return max;
    }

    private static int GetMaxCaseIdIn(string root)
    {
        if (!Directory.Exists(root))
        {
            return 0;
        }

        var max = 0;
        foreach (var path in Directory.EnumerateFiles(root, $"{CaseFilePrefix}*{CaseFileSuffix}", SearchOption.TopDirectoryOnly))
        {
            if (TryParseCaseId(Path.GetFileName(path), out var id))
            {
                max = Math.Max(max, id);
            }
        }

        return max;
    }

    private string ResolveDirectory(int caseId)
    {
        if (File.Exists(ActivePath(caseId)))
        {
            return _activeRoot;
        }

        if (File.Exists(ArchivePath(caseId)))
        {
            return _archiveRoot;
        }

        return _activeRoot;
    }

    private string ActivePath(int caseId) => Path.Combine(_activeRoot, CaseFileName(caseId));

    private string ArchivePath(int caseId) => Path.Combine(_archiveRoot, CaseFileName(caseId));

    private static string CaseFileName(int caseId) =>
        string.Concat(CaseFilePrefix, caseId.ToString("D5", CultureInfo.InvariantCulture), CaseFileSuffix);

    private static bool TryParseCaseId(string fileName, out int caseId)
    {
        caseId = 0;
        if (!fileName.StartsWith(CaseFilePrefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(CaseFileSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var numberLength = fileName.Length - CaseFilePrefix.Length - CaseFileSuffix.Length;
        return numberLength > 0
               && int.TryParse(
                   fileName.AsSpan(CaseFilePrefix.Length, numberLength),
                   NumberStyles.None,
                   CultureInfo.InvariantCulture,
                   out caseId)
               && caseId > 0;
    }

    private ModerationCase? TryLoad(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path), ModerationJsonContext.CaseFile.ModerationCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.Error(ex, "加载风控单据文件失败，已跳过: {Path}", path);
            _healthReporter.ReportIncident(
                "Storage",
                IncidentSeverity.Warning,
                "风控单据文件读取失败",
                $"文件 {Path.GetFileName(path)}: {ex.GetType().Name}: {ex.Message}",
                "case-file-load");
            return null;
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warning(ex, "清理单据临时文件失败: {Path}", path);
        }
    }
}
