namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// <see cref="ArchiveInfo"/> 的展示属性。
/// <para>
/// <see cref="ArchiveInfo.Type"/> 是公开可写属性，测试与未来扩展可以写入未登记 GUID：
/// 此时「格式未知」不能升级成 <see cref="KeyNotFoundException"/> —— 展示层不该成为崩溃点。
/// </para>
/// </summary>
public sealed class ArchiveInfoTests
{
    [Fact]
    public void FormatFallsBackToUnknownForUnregisteredGuid()
    {
        var unknown = new ArchiveInfo { Type = Guid.Parse("11111111-2222-3333-4444-555555555555") };

        Assert.Equal("unknown", unknown.Format);
    }

    [Fact]
    public void FormatUsesRegisteredName()
    {
        var sevenZip = new ArchiveInfo { Type = SevenZipGuids.CLSID_CFormat7z };

        Assert.Equal("7z", sevenZip.Format);
    }

    [Fact]
    public void FormatFallsBackToUnknownForEmptyGuid()
    {
        // 识别失败时 Type 保持 Guid.Empty，展示为 unknown 而不是抛异常
        Assert.Equal("unknown", new ArchiveInfo().Format);
    }
}
