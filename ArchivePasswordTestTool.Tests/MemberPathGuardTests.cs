namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 解压成员路径护栏：基础逃逸规则 + Windows 特有规则（ADS / 设备名 / 尾点尾空格）。
/// 纯算法，不依赖 7z.dll 与样本。
/// </summary>
public sealed class MemberPathGuardTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "ApttGuardRoot");

    [Theory]
    [InlineData("file.txt")]
    [InlineData("sub/file.txt")]
    [InlineData("sub\\file.txt")]      // 反斜杠统一为 /
    [InlineData("./file.txt")]         // 单点段忽略
    [InlineData("a/b/c/deep.bin")]
    [InlineData(".hidden")]            // 普通点文件不是设备名
    public void SafeMemberResolvesUnderRoot(string member)
    {
        Assert.True(MemberPathGuard.TryResolve(member, Root, out string full));
        string rootFull = Path.GetFullPath(Root);
        Assert.StartsWith(rootFull, full, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../evil.txt")]        // 路径穿越
    [InlineData("sub/../../evil.txt")] // 嵌套穿越
    [InlineData("/etc/passwd")]        // Unix 绝对路径
    [InlineData("C:\\evil.txt")]       // Windows 盘符
    [InlineData("c:/evil.txt")]
    [InlineData("file.txt:stream")]    // ADS 交换数据流
    [InlineData("sub/file:ads")]
    [InlineData("CON")]                // 保留设备名
    [InlineData("CON.txt")]            // 带扩展名的设备名
    [InlineData("aux.log")]
    [InlineData("COM1")]
    [InlineData("LPT9.dat")]
    [InlineData("file.")]              // 尾点
    [InlineData("file ")]              // 尾空格
    [InlineData("sub/file.")]
    [InlineData("")]                   // 空名
    public void UnsafeMemberIsRejected(string member)
    {
        Assert.False(MemberPathGuard.TryResolve(member, Root, out _));
    }
}