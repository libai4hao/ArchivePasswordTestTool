using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Core;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 格式能力表守卫（M8）：四种格式的能力声明与既有行为一致，
/// hashcat 模式与导出目录一致，未知格式默认全不支持。
/// </summary>
public sealed class FormatCapabilitiesTests
{
    [Fact]
    public void MapsEachClsidToItsCapabilityAndUnknownIsUnsupported()
    {
        Assert.Equal(ArchiveFormat.SevenZip, FormatCapabilities.For(SevenZipGuids.CLSID_CFormat7z).Format);
        Assert.Equal(ArchiveFormat.Zip, FormatCapabilities.For(SevenZipGuids.CLSID_CFormatZip).Format);
        Assert.Equal(ArchiveFormat.Rar4, FormatCapabilities.For(SevenZipGuids.CLSID_CFormatRar).Format);
        Assert.Equal(ArchiveFormat.Rar5, FormatCapabilities.For(SevenZipGuids.CLSID_CFormatRar5).Format);

        FormatCapability unknown = FormatCapabilities.For(Guid.NewGuid());
        Assert.Equal(ArchiveFormat.Unknown, unknown.Format);
        Assert.False(unknown.SupportsFastFilter);
        Assert.False(unknown.SupportsHashcatExport);
        Assert.False(unknown.SupportsTruncationCheck);
        Assert.False(unknown.SupportsRangeExtent);
        Assert.False(unknown.SupportsProofMaterial);
        Assert.False(unknown.SupportsMultiProcess);
        Assert.Equal(FormatCapabilities.Unknown, FormatCapabilities.For(Guid.Empty));
    }

    [Fact]
    public void FastFilterCapabilityMatchesImplementedProbes()
    {
        Assert.Equal(FastFilterKind.SevenZipStore, FormatCapabilities.SevenZip.FastFilter);
        Assert.Equal(FastFilterKind.Rar4Store, FormatCapabilities.Rar4.FastFilter);
        Assert.Equal(FastFilterKind.ZipCrypto, FormatCapabilities.Zip.FastFilter);
        Assert.Equal(FastFilterKind.None, FormatCapabilities.Rar5.FastFilter);
        Assert.True(FormatCapabilities.SevenZip.SupportsFastFilter);
        Assert.True(FormatCapabilities.Rar4.SupportsFastFilter);
        Assert.True(FormatCapabilities.Zip.SupportsFastFilter);
        Assert.False(FormatCapabilities.Rar5.SupportsFastFilter);
    }

    [Fact]
    public void HashcatModesCoverEveryExportableModeExactlyOnce()
    {
        int[] declared =
        [
            .. FormatCapabilities.SevenZip.HashcatModes,
            .. FormatCapabilities.Zip.HashcatModes,
            .. FormatCapabilities.Rar4.HashcatModes,
            .. FormatCapabilities.Rar5.HashcatModes,
        ];
        int[] exportable = HashcatModeCatalog.Exportable.Select(mode => mode.Number()).ToArray();

        Assert.Equal(declared.Length, declared.Distinct().Count());
        Assert.Equal(exportable.OrderBy(n => n), declared.OrderBy(n => n));
        Assert.All(
            [FormatCapabilities.SevenZip, FormatCapabilities.Zip, FormatCapabilities.Rar4, FormatCapabilities.Rar5],
            capability => Assert.True(capability.SupportsHashcatExport));
    }

    [Fact]
    public void TruncationRangeProofAndMultiProcessScopesAreExplicit()
    {
        // 截断检测与 proof 材料：四格式都支持
        Assert.All(
            [FormatCapabilities.SevenZip, FormatCapabilities.Zip, FormatCapabilities.Rar4, FormatCapabilities.Rar5],
            capability =>
            {
                Assert.True(capability.SupportsTruncationCheck);
                Assert.True(capability.SupportsProofMaterial);
            });

        // 范围/clean 拷贝只支持 7z 与 ZIP
        Assert.True(FormatCapabilities.SevenZip.SupportsRangeExtent);
        Assert.True(FormatCapabilities.Zip.SupportsRangeExtent);
        Assert.False(FormatCapabilities.Rar4.SupportsRangeExtent);
        Assert.False(FormatCapabilities.Rar5.SupportsRangeExtent);

        // 多进程测密只支持 7z
        Assert.True(FormatCapabilities.SevenZip.SupportsMultiProcess);
        Assert.False(FormatCapabilities.Zip.SupportsMultiProcess);
        Assert.False(FormatCapabilities.Rar4.SupportsMultiProcess);
        Assert.False(FormatCapabilities.Rar5.SupportsMultiProcess);
    }

    [Fact]
    public void GpuThresholdAndDefaultEffortFollowFormat()
    {
        Assert.Equal(25_000, FormatCapabilities.SevenZip.GpuMinPasswords);
        Assert.Equal(25_000, FormatCapabilities.Rar4.GpuMinPasswords);
        Assert.Equal(25_000, FormatCapabilities.Rar5.GpuMinPasswords);
        Assert.Equal(500_000, FormatCapabilities.Zip.GpuMinPasswords);

        Assert.Equal(DefaultEffortRule.Zip, FormatCapabilities.Zip.DefaultEffort);
        Assert.Equal(DefaultEffortRule.Quick, FormatCapabilities.SevenZip.DefaultEffort);
        Assert.Equal(DefaultEffortRule.Quick, FormatCapabilities.Rar4.DefaultEffort);
        Assert.Equal(DefaultEffortRule.Quick, FormatCapabilities.Rar5.DefaultEffort);
    }
}