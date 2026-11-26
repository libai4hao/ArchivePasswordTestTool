namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 多值参数与拖放路径拆分（迭代 01）：重复 -D/-F 必须按出现顺序返回，
/// 一次拖入多个文件产生的带引号字符串必须拆成多个路径。
/// </summary>
public sealed class ArgumentsTests
{
    [Fact]
    public void GetParametersReturnsEveryOccurrenceInOrder()
    {
        string[] args = ["-D", "a.txt", "-D", "b.txt", "-F", "x.7z"];

        Assert.Equal(new[] {"a.txt", "b.txt"}, Arguments.GetParameters(args, "D"));
        Assert.Equal(new[] {"x.7z"}, Arguments.GetParameters(args, "F"));
    }

    [Fact]
    public void GetParametersIsCaseInsensitive()
    {
        Assert.Equal(new[] {"a.txt"}, Arguments.GetParameters(["-d", "a.txt"], "D"));
    }

    [Fact]
    public void GetParametersIgnoresTrailingFlagWithoutValue()
    {
        Assert.Equal(new[] {"a.txt"}, Arguments.GetParameters(["-D", "a.txt", "-D"], "D"));
    }

    [Fact]
    public void SplitPathsSplitsQuotedDragDrop()
    {
        Assert.Equal(
            new[] { @"C:\a 1.7z", @"C:\b.7z" },
            Arguments.SplitPaths("\"C:\\a 1.7z\" \"C:\\b.7z\""));
    }

    [Fact]
    public void SplitPathsSplitsUnquotedWhitespaceSeparatedPaths()
    {
        // 无空格路径拖入多个文件时，控制台不会加引号，只以空白分隔
        Assert.Equal(
            new[] { @"C:\a.7z", @"C:\b.7z" },
            Arguments.SplitPaths(@"C:\a.7z C:\b.7z"));
    }

    [Fact]
    public void ResolvePathsPrefersExistingWholePathWithSpaces()
    {
        // 手动输入/拖入单个含空格的路径：整串存在时不能按空白拆散
        Assert.Equal(
            new[] { @"C:\a b.7z" },
            Arguments.ResolvePaths(@"C:\a b.7z", path => path == @"C:\a b.7z"));
    }

    [Fact]
    public void ResolvePathsSplitsWhenWholeStringIsNotAPath()
    {
        Assert.Equal(
            new[] { @"C:\a.7z", @"C:\b.7z" },
            Arguments.ResolvePaths(@"C:\a.7z C:\b.7z", path => path != @"C:\a.7z C:\b.7z"));
    }

    [Fact]
    public void SplitPathsHandlesMixedQuotedAndUnquoted()
    {
        Assert.Equal(
            new[] { @"C:\a.7z", @"D:\folder" },
            Arguments.SplitPaths("\"C:\\a.7z\" D:\\folder"));
    }

    [Fact]
    public void SplitPathsReturnsEmptyForBlankInput()
    {
        Assert.Empty(Arguments.SplitPaths("   "));
    }

    /// <summary>
    /// 取值必须与开关判定同样忽略大小写：`-NoQuery` 能生效而 `-api` 被静默忽略，
    /// 会让用户以为参数已经改了、实际仍连默认地址（两套语义不一致时最难排查）
    /// </summary>
    [Fact]
    public void GetParameterIsCaseInsensitive()
    {
        Assert.Equal(
            "https://example.com/api",
            Arguments.GetParameter(new List<string> { "-API", "https://example.com/api" }, "Api", ""));

        Assert.Equal(
            "v.7z",
            Arguments.GetParameter(new List<string> { "-f", "v.7z" }, "F", ""));
    }

    [Fact]
    public void StartupParametersCheckIsCaseInsensitive()
    {
        // 大小写不同的 Flag 也要被认出来（且必须带非空值才算"已提供"）
        Assert.True(Arguments.StartupParametersCheck(new List<string> { "-API", "https://x" }, "Api"));
        Assert.False(Arguments.StartupParametersCheck(new List<string> { "-api" }, "Api"));
        Assert.False(Arguments.StartupParametersCheck(new List<string> { "-api" }, "NoQuery"));
    }

    [Fact]
    public void GetParameterReturnsDefaultWhenFlagOrValueMissing()
    {
        // 末尾只有 Flag 没有值：按缺值处理，返回默认而不是把 Flag 自己当值
        Assert.Equal("", Arguments.GetParameter(new List<string> { "-F" }, "F", ""));
        Assert.Equal("", Arguments.GetParameter(new List<string> { "-D", "a.txt" }, "F", ""));
    }
}
