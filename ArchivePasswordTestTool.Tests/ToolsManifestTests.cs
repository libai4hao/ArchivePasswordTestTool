using System.Text.Json;
using System.Text.RegularExpressions;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// M11 构建工具清单：tools/manifest.json 是版本与 SHA-256 的单一真相源。
/// 本地默认构建（BuildTasks）与 CI/Release 工作流共用它，工作流不再重复硬编码版本与摘要。
/// </summary>
public sealed class ToolsManifestTests
{
    private static string ManifestPath => Path.Combine(TestPaths.RepoRoot, "tools", "manifest.json");

    [Fact]
    public void ManifestPinsAllToolsWithValidSha256()
    {
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(ManifestPath));
        JsonElement root = manifest.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());

        var digestPattern = new Regex("^[0-9a-fA-F]{64}$");
        string[] digestKeys =
        [
            AssertDigest(root.GetProperty("sevenZip"), "sha256_7zr", digestPattern),
            AssertDigest(root.GetProperty("sevenZip"), "sha256_installer", digestPattern),
            AssertDigest(root.GetProperty("upx"), "sha256", digestPattern),
            AssertDigest(root.GetProperty("resvg"), "sha256", digestPattern),
        ];

        Assert.Equal(4, digestKeys.Length);
        Assert.Equal(4, digestKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (string section in new[] { "sevenZip", "upx", "resvg" })
        {
            string version = root.GetProperty(section).GetProperty("version").GetString() ?? string.Empty;
            Assert.False(string.IsNullOrWhiteSpace(version));
            Assert.False(string.Equals(version, "latest", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void WorkflowsReadManifestInsteadOfDuplicatingTools()
    {
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(ManifestPath));
        JsonElement root = manifest.RootElement;
        string[] pinnedValues =
        [
            root.GetProperty("sevenZip").GetProperty("version").GetString()!,
            root.GetProperty("sevenZip").GetProperty("sha256_7zr").GetString()!,
            root.GetProperty("sevenZip").GetProperty("sha256_installer").GetString()!,
            root.GetProperty("upx").GetProperty("version").GetString()!,
            root.GetProperty("upx").GetProperty("sha256").GetString()!,
            root.GetProperty("resvg").GetProperty("version").GetString()!,
            root.GetProperty("resvg").GetProperty("sha256").GetString()!,
        ];

        foreach (string workflow in new[] { "ci.yml", "release.yml" })
        {
            string text = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, ".github", "workflows", workflow));
            Assert.Contains("hashFiles('tools/manifest.json')", text);
            foreach (string value in pinnedValues)
            {
                Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void LocalBuildTasksReadManifestByDefault()
    {
        string csproj = File.ReadAllText(
            Path.Combine(TestPaths.RepoRoot, "ArchivePasswordTestTool", "ArchivePasswordTestTool.csproj"));
        Assert.Contains("ToolsManifestPath", csproj);
        Assert.Contains(@"..\tools\manifest.json", csproj);

        int wiringCount = Regex.Matches(csproj, @"ManifestPath=""\$\(ToolsManifestPath\)""").Count;
        Assert.Equal(3, wiringCount);

        string buildTasks = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "build", "BuildTasks.cs"));
        Assert.Contains("ReadManifestVersion(ManifestPath, \"sevenZip\")", buildTasks);
        Assert.Contains("ReadManifestVersion(ManifestPath, \"upx\")", buildTasks);
        Assert.Contains("ReadManifestVersion(ManifestPath, \"resvg\")", buildTasks);
        Assert.Contains("EnforceDigest(payload, \"RESVG\", ManifestPath", buildTasks);
    }

    private static string AssertDigest(JsonElement section, string key, Regex digestPattern)
    {
        string digest = section.GetProperty(key).GetString() ?? string.Empty;
        Assert.True(digestPattern.IsMatch(digest), $"{key} 不是 64 位十六进制 SHA-256：{digest}");
        return digest;
    }
}