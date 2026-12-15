using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Tests.TestSupport;
using Lunarium.Logging;

namespace Lunarium.Bot.Framework.Tests.Configuration;

public sealed class ConfigLoaderTests
{
    private const string ValidJson = """
        {
          "Name": "demo",
          "ChannelId": 1,
          "Nested": { "Limit": 5 }
        }
        """;

    [Fact]
    public void Constructor_LoadsAndValidatesConfig()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);

        var loader = new ConfigLoader<SampleConfig>(TestLoggers.Create(), path);

        Assert.Equal(path, loader.FilePath);
        Assert.Equal("demo", loader.Value.Name);
        Assert.Equal(5, loader.Value.Nested.Limit);
    }

    [Fact]
    public void Constructor_MissingFile_Throws()
    {
        using var temp = new TempDirectory();

        Assert.Throws<FileNotFoundException>(() =>
            new ConfigLoader<SampleConfig>(TestLoggers.Create(), temp.GetFilePath("missing.json")));
    }

    [Fact]
    public void Constructor_MalformedJson_ThrowsInvalidOperation()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", "{ not json");

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new ConfigLoader<SampleConfig>(TestLoggers.Create(), path));

        Assert.Contains("JSON 格式错误", exception.Message);
    }

    [Fact]
    public void Constructor_UnknownKey_ThrowsInvalidOperation()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile(
            "appsettings.json",
            """
            {
              "Name": "demo",
              "ChannelId": 1,
              "Nested": { "Limit": 5 },
              "Unknown": true
            }
            """);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new ConfigLoader<SampleConfig>(TestLoggers.Create(), path));

        Assert.Contains("JSON 格式错误", exception.Message);
    }

    [Fact]
    public void Constructor_ValidationFailure_ThrowsConfigValidationException()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile(
            "appsettings.json",
            """
            {
              "Name": "demo",
              "ChannelId": 0,
              "Nested": { "Limit": 5 }
            }
            """);

        var exception = Assert.Throws<ConfigValidationException>(() =>
            new ConfigLoader<SampleConfig>(TestLoggers.Create(), path));

        Assert.Contains(exception.Errors, error => error.Contains("ChannelId"));
    }

    [Fact]
    public void TryUpdate_Success_WritesFileAndReplacesSnapshot()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);
        var loader = new ConfigLoader<SampleConfig>(TestLoggers.Create(), path);

        var errors = loader.TryUpdate(config => config.Name = "new");

        Assert.Empty(errors);
        Assert.Equal("new", loader.Value.Name);
        Assert.Contains("\"Name\": \"new\"", File.ReadAllText(path));
    }

    [Fact]
    public void TryUpdate_ValidationFailure_LeavesFileAndSnapshotUnchanged()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);
        var original = File.ReadAllText(path);
        var loader = new ConfigLoader<SampleConfig>(TestLoggers.Create(), path);

        var errors = loader.TryUpdate(config => config.ChannelId = 0);

        Assert.NotEmpty(errors);
        Assert.Equal("demo", loader.Value.Name);
        Assert.Equal(1UL, loader.Value.ChannelId);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void TryUpdate_UsesCurrentDiskContentAsBaseline()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);
        var loader = new ConfigLoader<SampleConfig>(TestLoggers.Create(), path);

        // 模拟运行期手工改文件：下一次 TryUpdate 应以磁盘内容为基线。
        temp.WriteFile(
            "appsettings.json",
            """
            {
              "Name": "manual",
              "ChannelId": 1,
              "Nested": { "Limit": 5 }
            }
            """);

        var errors = loader.TryUpdate(config => config.Nested.Limit = 7);

        Assert.Empty(errors);
        Assert.Equal("manual", loader.Value.Name);
        Assert.Equal(7, loader.Value.Nested.Limit);
        Assert.Contains("\"Name\": \"manual\"", File.ReadAllText(path));
    }

    [Fact]
    public void TryUpdate_InvalidDiskFile_FailsWithoutChangingFile()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);
        var loader = new ConfigLoader<SampleConfig>(TestLoggers.Create(), path);

        temp.WriteFile("appsettings.json", "{ broken");
        var errors = loader.TryUpdate(config => config.Name = "new");

        Assert.NotEmpty(errors);
        Assert.Equal("demo", loader.Value.Name);
        Assert.Equal("{ broken", File.ReadAllText(path));
    }

    [Fact]
    public void TryUpdate_NullMutate_Throws()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);
        var loader = new ConfigLoader<SampleConfig>(TestLoggers.Create(), path);

        Assert.Throws<ArgumentNullException>(() => loader.TryUpdate(null!));
    }

    [Fact]
    public void TryReload_Success_ReplacesSnapshot()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);
        var loader = new ConfigLoader<SampleConfig>(TestLoggers.Create(), path);

        temp.WriteFile(
            "appsettings.json",
            """
            {
              "Name": "reloaded",
              "ChannelId": 2,
              "Nested": { "Limit": 9 }
            }
            """);

        Assert.True(loader.TryReload());
        Assert.Equal("reloaded", loader.Value.Name);
        Assert.Equal(9, loader.Value.Nested.Limit);
    }

    [Fact]
    public void TryReload_Failure_KeepsOldSnapshot()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);
        var loader = new ConfigLoader<SampleConfig>(TestLoggers.Create(), path);

        temp.WriteFile("appsettings.json", "{ broken");

        Assert.False(loader.TryReload());
        Assert.Equal("demo", loader.Value.Name);
    }

    [Fact]
    public void OnConfigApplied_IsCalledAfterUpdateAndReload()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);
        var loader = new RecordingConfigLoader(TestLoggers.Create(), path);

        Assert.Empty(loader.TryUpdate(config => config.Name = "updated"));
        Assert.Single(loader.Applied);
        Assert.Equal("updated", loader.Applied[0].Name);

        Assert.True(loader.TryReload());
        Assert.Equal(2, loader.Applied.Count);
    }

    [Fact]
    public void StaticValidate_ReturnsErrorsForCandidate()
    {
        var errors = ConfigLoader<SampleConfig>.Validate(new SampleConfig
        {
            Name = "ok",
            ChannelId = 0,
            Nested = new SampleNestedConfig { Limit = 5 },
        });

        Assert.Contains(errors, error => error.Contains("ChannelId"));
    }

    [Fact]
    public void TryUpdate_OnConfigAppliedThrows_StillAppliesAndReturnsSuccess()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);
        var loader = new ThrowingConfigLoader(TestLoggers.Create(), path);

        var errors = loader.TryUpdate(config => config.Name = "new");

        Assert.Empty(errors);
        Assert.Equal("new", loader.Value.Name);
        Assert.Contains("\"Name\": \"new\"", File.ReadAllText(path));
    }

    [Fact]
    public void TryReload_OnConfigAppliedThrows_StillAppliesAndReturnsTrue()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("appsettings.json", ValidJson);
        var loader = new ThrowingConfigLoader(TestLoggers.Create(), path);

        temp.WriteFile(
            "appsettings.json",
            """
            {
              "Name": "reloaded",
              "ChannelId": 1,
              "Nested": { "Limit": 5 }
            }
            """);

        Assert.True(loader.TryReload());
        Assert.Equal("reloaded", loader.Value.Name);
    }

    private sealed class ThrowingConfigLoader : ConfigLoader<SampleConfig>
    {
        public ThrowingConfigLoader(ILogger logger, string fileName)
            : base(logger, fileName)
        {
        }

        protected override void OnConfigApplied(SampleConfig config)
        {
            throw new InvalidOperationException("callback failed");
        }
    }

    private sealed class RecordingConfigLoader : ConfigLoader<SampleConfig>
    {
        public RecordingConfigLoader(ILogger logger, string fileName)
            : base(logger, fileName)
        {
        }

        public List<SampleConfig> Applied { get; } = [];

        protected override void OnConfigApplied(SampleConfig config)
        {
            Applied.Add(config);
        }
    }
}
