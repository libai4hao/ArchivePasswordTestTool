using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// RAR4 快速判错：RAR4 没有密码校验字段，7-Zip 遇到错误密码必须解完整个文件
/// 才能靠文件尾 CRC 判错（1.2GB 单文件 → 每候选 0.5s，250 万字典约 100 小时）。
/// 存储模式下密文即明文，只要派生 RAR4 密钥、解首块并校验文件格式签名即可排除错误密码。
/// <para>
/// 本文件的断言分两层：<br/>
/// ① 单元层：合成的 RAR4 存档能被探测器正确识别、正确密码命中、错误密码不命中；<br/>
/// ② 端到端层：真实启动主程序，快速筛选找到的密码仍必须由 7-Zip 完整确认；
///    且关闭快速筛选后同一存档也能被破解——这一条反向验证了 KDF 实现与真实 RAR4 一致
///    （合成的密文由生产代码的 KDF 生成，7-Zip 只有算出同样的密钥才解得开）。
/// </para>
/// </summary>
public sealed class Rar4FastFilterTests
{
    private const string CorrectPassword = "Correct123!";
    private const string EntryName = "Sample.mp4";

    private static readonly byte[] FixedSalt = [0x90, 0xBB, 0xAE, 0xF8, 0xD1, 0xC9, 0x0B, 0xC2];

    private static string DllPath =>
        SevenZip.LocateInstalledLibrary() ?? EmbeddedSevenZip.TryExtractDll()!;

    /// <summary>
    /// 物理核数必须落在 (0, 逻辑核数] 区间；探测失败时退回逻辑核数也不能是 0
    /// </summary>
    [Fact]
    public void PhysicalCoreCountIsSane()
    {
        int physical = CpuTopology.PhysicalCoreCount;

        Assert.InRange(physical, 1, Math.Max(1, Environment.ProcessorCount));
    }

    /// <summary>
    /// 并行度取「物理核」与「亲和性掩码内可用逻辑核」的较小值。
    /// 这两个 API 都不看进程亲和性（实测限制到 2 个核后仍返回 16 / 8），
    /// 因此这个合并规则是防止超订的唯一保障。
    /// </summary>
    [Theory]
    [InlineData(8, 16, 8)]   // 常见 8 物理核 16 线程默认亲和性
    [InlineData(8, 2, 2)]    // 用户把进程限制到 2 个逻辑核
    [InlineData(8, 8, 8)]    // 掩码恰好覆盖 8 个逻辑核
    [InlineData(16, 24, 16)] // 12 物理核 24 线程之类：物理核少于可用逻辑核
    [InlineData(16, 1, 1)]   // 单核运行
    public void ParallelismCombinesPhysicalAndAffinityCores(int physical, int available, int expected)
    {
        Assert.Equal(expected, CpuTopology.Combine(physical, available));
    }

    /// <summary>探测异常（0/负数）不能让并行度变成 0，否则 Parallel.For 直接抛异常</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 8)]
    [InlineData(8, 0)]
    [InlineData(-1, -1)]
    public void ParallelismNeverDropsToZero(int physical, int available)
    {
        Assert.True(CpuTopology.Combine(physical, available) >= 1);
    }

    /// <summary>正确密码命中签名，错误密码不命中（固定盐 → 结果可重复）</summary>
    [Fact]
    public void ProbeMatchesCorrectPasswordAndRejectsWrongOne()
    {
        using var sample = new SyntheticRar4(EntryName, Rar4ArchiveWriter.CreateMp4LikePlaintext(), CorrectPassword, FixedSalt);

        var probe = Rar4StoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal("MP4", probe!.ContentFormat);
        Assert.Equal(PasswordProbeResult.Match, probe.Probe(CorrectPassword));
        Assert.Equal(PasswordProbeResult.NoMatch, probe.Probe("WrongPassword123"));
    }

    /// <summary>
    /// 密码超过 28 个字符时记录超过 64 字节，会触发 7-Zip 的 RAR 3.5 兼容分支，
    /// 本实现不支持 → 必须明确返回 Unsupported，由调用方退回完整测密（绝不静默漏测）
    /// </summary>
    [Fact]
    public void LongPasswordIsReportedUnsupported()
    {
        using var sample = new SyntheticRar4(EntryName, Rar4ArchiveWriter.CreateMp4LikePlaintext(), CorrectPassword, FixedSalt);

        var probe = Rar4StoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal(PasswordProbeResult.Unsupported, probe!.Probe(new string('a', Rar4KeyDerivation.MaxPasswordChars + 1)));
    }

    /// <summary>压缩模式（method != 0x30）的 RAR4 不在快速判错范围内</summary>
    [Fact]
    public void CompressedArchiveIsNotEligible()
    {
        // 压缩样本必须真的能被 deflate 压小，否则合成器直接拒绝
        byte[] compressible = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("rar4-compressible-payload-", 32)));
        using var sample = new SyntheticRar4(EntryName, compressible, CorrectPassword, FixedSalt, compressed: true);

        Assert.Null(Rar4StoreProbe.TryCreate(sample.Path, sample.Info));
    }

    /// <summary>
    /// 多文件 RAR4：首个条目的数据区就在它自己头后，签名判据不受后续条目影响。
    /// 旧实现按「仅 1 个文件」整档放弃，等于把打包目录的存档全部排除在快筛之外。
    /// </summary>
    [Fact]
    public void MultiFileArchiveUsesFirstEntry()
    {
        using var sample = new SyntheticRar4(
            EntryName,
            Rar4ArchiveWriter.CreateMp4LikePlaintext(),
            CorrectPassword,
            FixedSalt,
            appendEntryName: "readme.txt");

        var probe = Rar4StoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal(EntryName, probe!.FileName);
        Assert.Equal(PasswordProbeResult.Match, probe.Probe(CorrectPassword));
        Assert.Equal(PasswordProbeResult.NoMatch, probe.Probe("WrongPassword123"));
    }

    /// <summary>多文件但首个条目不是可识别容器时，不做猜测（退回完整测密）</summary>
    [Fact]
    public void MultiFileWithUnknownFirstEntryIsNotEligible()
    {
        using var sample = new SyntheticRar4(
            "readme.txt",
            Encoding.ASCII.GetBytes("not a container"),
            CorrectPassword,
            FixedSalt,
            appendEntryName: EntryName);

        Assert.Null(Rar4StoreProbe.TryCreate(sample.Path, sample.Info));
    }

    /// <summary>明文比签名还短：正确密码也不可能命中，「没命中」不能判错 → 不建探针</summary>
    [Fact]
    public void PayloadShorterThanSignatureIsNotEligible()
    {
        using var sample = new SyntheticRar4(EntryName, [1, 2, 3], CorrectPassword, FixedSalt);

        Assert.Null(Rar4StoreProbe.TryCreate(sample.Path, sample.Info));
    }

    /// <summary>
    /// 记录启发式边界：内容与扩展名不符（文本冒名 .mp4）时探针仍建立，正确密码也得到 NoMatch。
    /// 调用方必须把「整份字典被签名否决」标成不确定，而不是确认未找到。
    /// </summary>
    [Fact]
    public void MismatchedContentMissesCorrectPassword()
    {
        using var sample = new SyntheticRar4(
            EntryName,
            Encoding.ASCII.GetBytes("plain text masquerading as an mp4 file, long enough to cover the header"),
            CorrectPassword,
            FixedSalt);

        var probe = Rar4StoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal(PasswordProbeResult.NoMatch, probe!.Probe(CorrectPassword));
    }

    /// <summary>非 RAR4 格式（如 7z）不被误判为可快速判错</summary>
    [Fact]
    public void OtherFormatsAreNotEligible()
    {
        using var sample = new SyntheticRar4(EntryName, Rar4ArchiveWriter.CreateMp4LikePlaintext(), CorrectPassword, FixedSalt);
        sample.Info.Type = SevenZipGuids.CLSID_CFormat7z;

        Assert.Null(Rar4StoreProbe.TryCreate(sample.Path, sample.Info));
    }

    /// <summary>
    /// 部分加密（加密条目 + 明文条目）不建探针：7-Zip 只需测那个小的加密条目，
    /// 完整路径本来就不贵。用真实 <see cref="ArchiveContext"/> 取 <c>SupportsQuickTest</c>，
    /// 而不是手写 Info——否则测的只是「赋值」而不是「计算口径」。
    /// </summary>
    [Fact]
    public void PartiallyEncryptedArchiveIsNotEligible()
    {
        using var sample = new SyntheticRar4(
            EntryName,
            Rar4ArchiveWriter.CreateMp4LikePlaintext(),
            CorrectPassword,
            FixedSalt,
            appendPlainEntry: true);

        using var context = new ArchiveContext(DllPath, sample.Path, password: null);

        Assert.True(context.Info.IsEncrypted);
        Assert.True(context.Info.SupportsQuickTest);
        Assert.Null(Rar4StoreProbe.TryCreate(sample.Path, context.Info));
    }

    /// <summary>
    /// 端到端：快速筛选命中后仍由 7-Zip 完整确认，结果与直接完整测密一致。
    /// 关闭快速筛选的那一次同时验证了 KDF 实现（见类注释）。
    /// </summary>
    [Fact]
    public void EndToEndFindsPasswordWithAndWithoutFastFilter()
    {
        using var sample = new SyntheticRar4(EntryName, Rar4ArchiveWriter.CreateMp4LikePlaintext(), CorrectPassword, FixedSalt);

        string dictPath = Path.ChangeExtension(sample.Path, ".txt");
        File.WriteAllLines(dictPath, ["wrong1", "wrong2", CorrectPassword, "wrong3"]);

        try
        {
            var (ExitCode, Output) = ToolRunner.Run(dictPath, sample.Path);
            Assert.Equal(0, ExitCode);
            Assert.Contains(CorrectPassword, Output);

            // 断言快筛提示已出现：用格式名（ASCII）而不是中文文案——
            // FastFilterActive 在所有语言下都含 {0}（内容格式名），这个断言才能跨 UI 语言成立
            Assert.Contains("MP4", Output);

            // 关闭快速筛选：走 7-Zip 完整测密。若 KDF/加密实现与真实 RAR4 有偏差，
            // 这里会解不开存档 → 找不到密码
            var slow = ToolRunner.Run(dictPath, sample.Path, ("APTT_NO_FAST_FILTER", "1"));
            Assert.Equal(0, slow.ExitCode);
            Assert.Contains(CorrectPassword, slow.Output);
        }
        finally
        {
            File.Delete(dictPath);
        }
    }

    /// <summary>
    /// 端到端负例：字典里没有正确密码时，快速筛选必须报告未找到（不能出现假阳性）
    /// </summary>
    [Fact]
    public void EndToEndReportsNotFoundForAllWrongPasswords()
    {
        using var sample = new SyntheticRar4(EntryName, Rar4ArchiveWriter.CreateMp4LikePlaintext(), CorrectPassword, FixedSalt);

        string dictPath = Path.ChangeExtension(sample.Path, ".txt");
        File.WriteAllLines(dictPath, ["wrong1", "wrong2", "wrong3"]);

        try
        {
            var (ExitCode, Output) = ToolRunner.Run(dictPath, sample.Path);

            Assert.Equal(0, ExitCode);
            Assert.DoesNotContain(CorrectPassword, Output);
        }
        finally
        {
            File.Delete(dictPath);
        }
    }

    /// <summary>
    /// 端到端假阴性回归（RAR4 变体）：文本内容冒名 Sample.mp4，正确密码在字典里。
    /// 默认快筛否决 → 结果标成不确定；-FallbackFullDecode 走完整解码后由 7-Zip 真正解出密码。
    /// </summary>
    [Fact]
    public void EndToEndMismatchedContentIsInconclusiveByDefaultAndFoundWithFallback()
    {
        using var sample = new SyntheticRar4(
            EntryName,
            Encoding.ASCII.GetBytes("plain text masquerading as an mp4 file, long enough to cover the header"),
            CorrectPassword,
            FixedSalt);

        string dictPath = Path.ChangeExtension(sample.Path, ".txt");
        File.WriteAllLines(dictPath, ["wrong1", "wrong2", CorrectPassword, "wrong3"]);
        string dir = Path.GetDirectoryName(sample.Path)!;
        string defaultLedger = Path.Combine(dir, "rar4-mismatch-default.json");
        string fallbackLedger = Path.Combine(dir, "rar4-mismatch-fallback.json");

        try
        {
            var (defaultExit, defaultText) = TestProcessRunner.RunTool(
                $"-D \"{dictPath}\" -F \"{sample.Path}\" -NoQuery -NoReport -NoExtract -NoFallback -Json \"{defaultLedger}\"");
            Assert.Equal(0, defaultExit);
            Assert.DoesNotContain(CorrectPassword, defaultText);
            using (JsonDocument ledger = JsonDocument.Parse(File.ReadAllText(defaultLedger)))
            {
                JsonElement target = ledger.RootElement.GetProperty("targets")[0];
                Assert.Equal("not-found", target.GetProperty("status").GetString());
                Assert.True(target.GetProperty("inconclusive").GetBoolean());
                Assert.Equal("ExhaustedBySignature", target.GetProperty("stages")[0].GetProperty("status").GetString());
                Assert.Equal(1, ledger.RootElement.GetProperty("counts").GetProperty("inconclusive").GetInt32());
            }

            var (fallbackExit, fallbackText) = TestProcessRunner.RunTool(
                $"-D \"{dictPath}\" -F \"{sample.Path}\" -NoQuery -NoReport -NoExtract -NoFallback -Json \"{fallbackLedger}\" -FallbackFullDecode");
            Assert.Equal(0, fallbackExit);
            Assert.Contains(CorrectPassword, fallbackText);
            using (JsonDocument ledger = JsonDocument.Parse(File.ReadAllText(fallbackLedger)))
            {
                JsonElement target = ledger.RootElement.GetProperty("targets")[0];
                Assert.Equal("found", target.GetProperty("status").GetString());
                Assert.True(target.GetProperty("stages")[0].GetProperty("fastFilterFallback").GetBoolean());
            }
        }
        finally
        {
            foreach (string path in new[] { dictPath, defaultLedger, fallbackLedger })
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    /// <summary>合成 RAR4 存档 + 与之匹配的 <see cref="ArchiveInfo"/>（跳过真实打开，便于单元测试）</summary>
    private sealed class SyntheticRar4 : IDisposable
    {
        /// <summary>追加条目的盐（与首条目不同，避免共用密钥材料掩盖问题）</summary>
        private static readonly byte[] SecondSalt = [0x3C, 0x5E, 0x71, 0x0F, 0x28, 0xA6, 0xD4, 0x9B];

        public SyntheticRar4(
            string entryName,
            byte[] plaintext,
            string password,
            byte[] salt,
            bool compressed = false,
            string? appendEntryName = null,
            bool appendPlainEntry = false)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ApttRar4{Guid.NewGuid():N}.rar");

            if (compressed)
            {
                Rar4ArchiveWriter.CreateCompressedProbeEncrypted(Path, entryName, plaintext, password, salt);
            }
            else
            {
                Rar4ArchiveWriter.CreateStoredEncrypted(Path, entryName, plaintext, password, salt);
            }

            if (appendEntryName is not null)
            {
                Rar4ArchiveWriter.AppendStoredEncrypted(
                    Path, appendEntryName, Encoding.ASCII.GetBytes("second entry"), password, SecondSalt);
                Info.FileCount = 2;
            }

            if (appendPlainEntry)
            {
                Rar4ArchiveWriter.AppendStored(Path, "readme.txt", Encoding.ASCII.GetBytes("plain entry"));
                Info.FileCount = 2;
            }
        }

        public string Path { get; }

        public ArchiveInfo Info { get; } = new()
        {
            Type = SevenZipGuids.CLSID_CFormatRar,
            FileCount = 1,
            IsEncrypted = true,
            IsHeaderEncryption = false,
            SupportsQuickTest = false,
        };

        public void Dispose()
        {
            try
            {
                File.Delete(Path);
            }
            catch (IOException)
            {
                // 临时文件清理失败不影响断言
            }
        }
    }
}
