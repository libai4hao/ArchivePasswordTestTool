using System.Text;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// -Config：JSON 读取、相对路径解析与「CLI 压过配置」的优先级。
/// 配置文件是显式指定的，拼错键名必须报错——静默忽略会让用户以为策略生效了。
/// </summary>
public sealed class ConfigFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttCfg{Guid.NewGuid():N}");

    public ConfigFileTests()
    {
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(Path.GetDirectoryName(DictA)!);
        File.WriteAllText(Archive, "not a real archive");
        File.WriteAllText(DictA, "pw1\npw2");
        File.WriteAllText(DictB, "pw3");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Archive => Path.Combine(_dir, "a.7z");

    private string DictA => Path.Combine(_dir, "dicts", "a.txt");

    private string DictB => Path.Combine(_dir, "dicts", "b.txt");

    private string WriteConfig(string json, string name = "aptt.json")
    {
        string path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static Options ParseWithEmbedded(params string[] args)
    {
        string? prior = Environment.GetEnvironmentVariable("APTT_FORCE_EMBEDDED_7Z");
        Environment.SetEnvironmentVariable("APTT_FORCE_EMBEDDED_7Z", "1");
        try
        {
            return Options.Parse(args);
        }
        finally
        {
            Environment.SetEnvironmentVariable("APTT_FORCE_EMBEDDED_7Z", prior);
        }
    }

    // ---- 读取 ----

    [Fact]
    public void LoadParsesCamelCaseAndResolvesRelativePaths()
    {
        string config = WriteConfig("""
            {
              // 允许注释
              "dict": ["dicts"],
              "dictOrder": "name",
              "exclude": ["*.bak"],
              "ext": "7z,zip",
              "log": "out/run.log",
              "json": "out/ledger.json",
              "strictExitCodes": true,
            }
            """);

        LoadedConfig loaded = ConfigFile.Load(config);

        Assert.Equal("name", loaded.Document.DictOrder);
        Assert.Equal("7z,zip", loaded.Document.Ext);
        Assert.True(loaded.Document.StrictExitCodes);
        Assert.Equal(Path.Combine(_dir, "out", "run.log"), loaded.Resolve(loaded.Document.Log));
        Assert.Equal([Path.Combine(_dir, "dicts")], loaded.ResolveList(loaded.Document.Dict));
    }

    [Fact]
    public void UnknownKeyThrows()
    {
        string config = WriteConfig("""{ "dictOrdre": "name" }""");

        var ex = Assert.Throws<ArgumentException>(() => ConfigFile.Load(config));
        Assert.Contains("dictOrdre", ex.Message);
    }

    [Fact]
    public void InvalidJsonThrows()
    {
        string config = WriteConfig("{ not json");

        Assert.Throws<ArgumentException>(() => ConfigFile.Load(config));
    }

    [Fact]
    public void MissingFileThrows()
    {
        Assert.Throws<FileNotFoundException>(
            () => ConfigFile.Load(Path.Combine(_dir, "none.json")));
    }

    // ---- 与命令行合并 ----

    [Fact]
    public void ConfigSuppliesDictionaryJsonEffortAndStrictExitCodes()
    {
        string config = WriteConfig("""
            {
              "dict": ["dicts"],
              "json": "out/ledger.json",
              "effort": "quick",
              "strictExitCodes": true
            }
            """);

        Options options = ParseWithEmbedded("-F", Archive, "-Config", config);

        Assert.Equal([Path.GetFullPath(DictA), Path.GetFullPath(DictB)], options.DictionaryPaths);
        Assert.Equal(Path.Combine(_dir, "out", "ledger.json"), options.JsonPath);
        Assert.Equal(Effort.Quick, options.Effort);
        Assert.True(options.StrictExitCodes);
    }

    [Fact]
    public void CliDictionaryOverridesConfig()
    {
        string config = WriteConfig("""{ "dict": ["dicts"] }""");

        Options options = ParseWithEmbedded("-F", Archive, "-Config", config, "-D", DictB);

        Assert.Equal([Path.GetFullPath(DictB)], options.DictionaryPaths);
    }

    [Fact]
    public void CliDictOrderOverridesConfig()
    {
        string config = WriteConfig("""{ "dict": ["dicts"], "dictOrder": "name" }""");

        Options options = ParseWithEmbedded("-F", Archive, "-Config", config, "-DictOrder", "size");

        Assert.Equal(DictionaryOrder.Size, options.DictionaryOrder);
    }

    [Fact]
    public void ConfigExtAndExcludeReachOptions()
    {
        string config = WriteConfig("""
            { "dict": ["dicts"], "ext": "zip", "exclude": ["*.bak"], "json": "l.json" }
            """);

        Options options = ParseWithEmbedded("-F", Archive, "-Config", config);

        Assert.Equal([".zip"], options.Extensions);
        Assert.Equal(["*.bak"], options.ExcludePatterns);
        Assert.True(options.Selection.IsExcluded("x.bak"));
    }

    [Fact]
    public void ConfigFileListSuppliesArchiveInputs()
    {
        string list = Path.Combine(_dir, "list.txt");
        File.WriteAllLines(list, ["a.7z"]);

        string config = WriteConfig("""{ "dict": ["dicts"], "fileList": "list.txt" }""");

        Options options = ParseWithEmbedded("-Config", config, "-D", DictA);

        Assert.Equal([Path.GetFullPath(Archive)], options.ArchiveInputs);
    }

    [Fact]
    public void ConfigFlagWithoutValueThrows()
    {
        Assert.ThrowsAny<ArgumentException>(() => ParseWithEmbedded("-F", Archive, "-D", DictA, "-Config"));
    }
}
