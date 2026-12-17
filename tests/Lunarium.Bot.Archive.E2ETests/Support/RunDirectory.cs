namespace Lunarium.Bot.Archive.E2ETests.Support;

internal sealed class RunDirectory : IDisposable
{
    private static readonly HashSet<string> ExcludedTopLevelNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "JsonDocumentStore",
        "CacheStore",
        "Logs",
        "storage",
        "appsettings.json",
    };

    public RunDirectory(string repoRoot)
    {
        Root = Path.Combine(
            Path.GetTempPath(),
            "lunarium-e2e",
            $"archive-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}");

        BinDir = Path.Combine(Root, "bin");
        ConfigDir = Path.Combine(Root, "config");
        LogsDir = Path.Combine(Root, "logs");

        Directory.CreateDirectory(BinDir);
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(LogsDir);

        var outputDirectory = FindArchiveOutputDirectory(repoRoot);
        CopyOutputDirectory(outputDirectory, BinDir);
    }

    public string Root { get; }
    public string BinDir { get; }
    public string ConfigDir { get; }
    public string LogsDir { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string FindArchiveOutputDirectory(string repoRoot)
    {
        var artifactsDirectory = Path.Combine(repoRoot, "artifacts", "bin", "Lunarium.Bot.Archive");
        if (!Directory.Exists(artifactsDirectory))
        {
            throw new InvalidOperationException(
                $"找不到 Archive 构建输出目录: {artifactsDirectory}；请先构建 Lunarium.Bot.Archive。");
        }

        var dll = Directory
            .EnumerateFiles(artifactsDirectory, "Lunarium.Bot.Archive.dll", SearchOption.AllDirectories)
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault();

        if (dll?.DirectoryName is null)
        {
            throw new InvalidOperationException($"在 {artifactsDirectory} 下找不到 Lunarium.Bot.Archive.dll");
        }

        return dll.DirectoryName;
    }

    private static void CopyOutputDirectory(string sourceDirectory, string destinationDirectory)
    {
        foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDirectory, sourceFile);
            var firstSegment = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (ExcludedTopLevelNames.Contains(firstSegment))
            {
                continue;
            }

            var destinationFile = Path.Combine(destinationDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            File.Copy(sourceFile, destinationFile, overwrite: true);
        }
    }
}
