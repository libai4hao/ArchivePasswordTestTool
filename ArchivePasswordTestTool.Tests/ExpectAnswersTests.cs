using System.Globalization;
using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// <c>-ExpectFile</c> 的解析与「无预期值」语义：
/// 文件里一行可用的行都没有时必须在启动阶段报错（否则每个包都静默跳过校验），
/// 文件有行但没有本包条目时必须在结果旁提示，且退出码仍由真实校验决定。
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class ExpectAnswersTests(TestDataFixture fx, ITestOutputHelper output)
{
    [Fact]
    public void ParsesLinesAndIgnoresUnusableOnes()
    {
        string path = WriteExpectFile(
            "Secret.7z Correct123!",
            "",
            "   ",
            "NoSeparatorHere",
            "Other.7z  ",
            "Tabbed.7z\tTabbed Pass With Spaces");

        Assert.True(ExpectAnswers.TryLoad(path, out ExpectAnswers answers));
        Assert.Equal(2, answers.Count);
        Assert.Equal("Correct123!", answers.Find("Secret.7z"));
        Assert.Equal("Tabbed Pass With Spaces", answers.Find("Tabbed.7z"));

        // 名字按文件名不区分大小写比较
        Assert.Equal("Correct123!", answers.Find("secret.7z"));

        // 只比名字，不比路径
        Assert.Null(answers.Find("sub/Secret.7z"));
        output.WriteLine($"可用条目 {answers.Count} 条");
    }

    [Fact]
    public void MissingFileLoadsNothing()
    {
        Assert.False(ExpectAnswers.TryLoad(
            Path.Combine(Path.GetTempPath(), $"ApttNoExpect{Guid.NewGuid():N}.txt"),
            out _));
    }

    [Fact]
    public void ExpectFileWithoutUsableLinesFailsStartup()
    {
        string path = WriteExpectFile("", "  ", "NoSeparatorHere");

        var (exitCode, _) = TestProcessRunner.RunTool(
            $"-p {TestDataFixture.CorrectPassword} -F \"{fx.Archive("Secret.7z")}\" -ExpectFile \"{path}\" -NoFallback -NoQuery -NoExtract",
            new SilentTestOutput());

        // 参数错误统一走 exit 1；关键是不能「跑完并给出正常结果」
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public void ExpectFileWithoutEntryForArchiveWarnsButStillReportsPassword()
    {
        string path = WriteExpectFile("SomeOtherArchive.7z Whatever123!");

        var (exitCode, text) = TestProcessRunner.RunTool(
            $"-p {TestDataFixture.CorrectPassword} -F \"{fx.Archive("Secret.7z")}\" -ExpectFile \"{path}\" -NoFallback -NoQuery -NoExtract",
            new SilentTestOutput());

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, text);

        // 提示文案随界面语言变化：五种语言任一命中即可（断言不得与当前系统语言耦合）
        string compact = string.Concat(StripAnsi(text).Where(character => !char.IsWhiteSpace(character)));
        string[] expected = new[] { "en", "zh-CN", "ja", "fr", "ru" }
            .Select(culture => string.Format(
                EmbeddedResourceManager.GetString("ExpectFileEntryMissing", new CultureInfo(culture))!,
                Path.GetFileName(fx.Archive("Secret.7z"))))
            .Select(message => string.Concat(message.Where(character => !char.IsWhiteSpace(character))))
            .ToArray();

        Assert.True(
            expected.Any(message => compact.Contains(message, StringComparison.Ordinal)),
            "输出里应有「本包在期望文件里没有条目」的提示：" +
            string.Join(" | ", expected));
    }

    private static string StripAnsi(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, "\u001b\\[[0-9;]*[A-Za-z]", string.Empty);

    private static string WriteExpectFile(params string[] lines)
    {
        string path = Path.Combine(Path.GetTempPath(), $"ApttExpect{Guid.NewGuid():N}.txt");
        File.WriteAllLines(path, lines);
        return path;
    }
}
