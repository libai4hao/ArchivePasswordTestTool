namespace ArchivePasswordTestTool.Core
{
    /// <summary>本项目可识别的归档格式（与 7z.dll 的 CLSID_CFormat* 一一对应）。</summary>
    internal enum ArchiveFormat
    {
        Unknown = 0,
        SevenZip = 1,
        Zip = 2,
        Rar4 = 3,
        Rar5 = 4,
    }

    /// <summary>原样字典阶段的快筛实现类型；<see cref="None"/> 表示该格式不支持快筛。</summary>
    internal enum FastFilterKind
    {
        None = 0,
        SevenZipStore = 1,
        Rar4Store = 2,
        ZipCrypto = 3,
    }

    /// <summary>默认 effort 档的判定规则（ZIP 需要额外探测是否 WinZip AES）。</summary>
    internal enum DefaultEffortRule
    {
        /// <summary>默认 quick（7z / RAR）。</summary>
        Quick = 0,

        /// <summary>非 AES 默认 standard；AES 按字典大小在 standard / quick 间切换（ZIP）。</summary>
        Zip = 1,
    }

    /// <summary>
    /// 单种归档格式的只读能力描述：快筛类型、hashcat 导出模式、截断检测 / 范围拷贝 / proof 材料、
    /// 多进程资格、GPU 规模阈值档与默认 effort 规则。
    /// <para>
    /// 只描述能力，不执行任何操作，也不决定 CPU/GPU 选择（执行路由在 <see cref="ExecutionRouter"/>）。
    /// 未知格式一律落到全不支持的默认项；新增格式时先在这里登记能力，
    /// 不再把格式能力判断散落回各业务模块。
    /// </para>
    /// </summary>
    internal sealed record FormatCapability(
        ArchiveFormat Format,
        string Name,
        FastFilterKind FastFilter,
        bool SupportsHashcatExport,
        IReadOnlyList<int> HashcatModes,
        bool SupportsTruncationCheck,
        bool SupportsRangeExtent,
        bool SupportsProofMaterial,
        bool SupportsMultiProcess,
        int GpuMinPasswords,
        DefaultEffortRule DefaultEffort)
    {
        public bool SupportsFastFilter => FastFilter != FastFilterKind.None;
    }

    /// <summary>四种受支持格式的能力表（单一真相源）。</summary>
    internal static class FormatCapabilities
    {
        /// <summary>GPU 规模阈值档：7z/RAR 与 ZIP 的实测回本点（绝对值见 docs/USER_GUIDE.md）。</summary>
        public const int GpuMinPasswords7z = 25_000;
        public const int GpuMinPasswordsZip = 500_000;

        public static readonly FormatCapability Unknown = new(
            ArchiveFormat.Unknown, "unknown", FastFilterKind.None, SupportsHashcatExport: false, [],
            SupportsTruncationCheck: false, SupportsRangeExtent: false, SupportsProofMaterial: false,
            SupportsMultiProcess: false, GpuMinPasswords7z, DefaultEffortRule.Quick);

        public static readonly FormatCapability SevenZip = new(
            ArchiveFormat.SevenZip, "7z", FastFilterKind.SevenZipStore, SupportsHashcatExport: true,
            [11600],
            SupportsTruncationCheck: true, SupportsRangeExtent: true, SupportsProofMaterial: true,
            SupportsMultiProcess: true, GpuMinPasswords7z, DefaultEffortRule.Quick);

        public static readonly FormatCapability Zip = new(
            ArchiveFormat.Zip, "zip", FastFilterKind.ZipCrypto, SupportsHashcatExport: true,
            [13600, 17200, 17210],
            SupportsTruncationCheck: true, SupportsRangeExtent: true, SupportsProofMaterial: true,
            SupportsMultiProcess: false, GpuMinPasswordsZip, DefaultEffortRule.Zip);

        public static readonly FormatCapability Rar4 = new(
            ArchiveFormat.Rar4, "rar", FastFilterKind.Rar4Store, SupportsHashcatExport: true,
            [12500, 23700, 23800],
            SupportsTruncationCheck: true, SupportsRangeExtent: false, SupportsProofMaterial: true,
            SupportsMultiProcess: false, GpuMinPasswords7z, DefaultEffortRule.Quick);

        public static readonly FormatCapability Rar5 = new(
            ArchiveFormat.Rar5, "rar5", FastFilterKind.None, SupportsHashcatExport: true,
            [13000],
            SupportsTruncationCheck: true, SupportsRangeExtent: false, SupportsProofMaterial: true,
            SupportsMultiProcess: false, GpuMinPasswords7z, DefaultEffortRule.Quick);

        /// <summary>按 7z.dll 的 CLSID 查能力表；未知或空 GUID 一律返回 <see cref="Unknown"/>（全部不支持）。</summary>
        public static FormatCapability For(Guid formatType)
        {
            if (formatType == SevenZipGuids.CLSID_CFormat7z) return SevenZip;
            if (formatType == SevenZipGuids.CLSID_CFormatZip) return Zip;
            if (formatType == SevenZipGuids.CLSID_CFormatRar) return Rar4;
            if (formatType == SevenZipGuids.CLSID_CFormatRar5) return Rar5;
            return Unknown;
        }
    }
}