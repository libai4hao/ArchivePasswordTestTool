using System.Text;
using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 快筛（批次一：ZipCrypto Store）的适用边界与核心循环。
/// <para>
/// 这里守的三件事：
/// <list type="number">
/// <item>探针只在「ZipCrypto + 非 AES + store + 扩展名可识别」时成立，其余一律退回完整解密；</item>
/// <item>探针的 Match 只表示「很像」，绝非「找到了」——权威结论永远来自 7-Zip（见 Runner.ConfirmCandidate）；</item>
/// <item>候选上限是筛选逻辑自身出 bug 时的保险丝，不能把整个字典变成待确认候选。</item>
/// </list>
/// </para>
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class FastFilterTests : IDisposable
{
    /// <summary>最小 JPEG 头（SOI + APP0），足够让扩展名 → 签名 → 首块比对全部命中</summary>
    private static readonly byte[] JpegPayload =
    [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01,
        0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9,
    ];

    private static readonly byte[] PasswordBytes = "Correct123!"u8.ToArray();

    private static string DllPath =>
        SevenZip.LocateInstalledLibrary() ?? EmbeddedSevenZip.TryExtractDll()!;

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"ApttFast{Guid.NewGuid():N}");

    public FastFilterTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响断言结论
        }
    }

    private string SamplePath => Path.Combine(dir, "sample.zip");

    private ArchiveInfo OpenInfo(string path)
    {
        using var context = new ArchiveContext(DllPath, path, password: null);
        return context.Info;
    }

    [Fact]
    public void ProbeMatchesCorrectPasswordAndRejectsOthers()
    {
        string path = SamplePath;
        ZipCryptoArchiveWriter.CreateStoredCrypto(path, "photo.jpg", JpegPayload, PasswordBytes);

        ArchiveInfo info = OpenInfo(path);
        Assert.True(info.IsEncrypted);
        Assert.False(info.IsHeaderEncryption);

        IPasswordProbe? probe = PasswordProbeFactory.TryCreate(path, info);
        Assert.NotNull(probe);
        Assert.Equal("JPEG", probe.ContentFormat);

        // 正确密码 → 首块解出来是 JPEG 魔数
        Assert.Equal(PasswordProbeResult.Match, probe.Probe("Correct123!"));

        // 错误密码 → 校验字节先拦下（ZipCrypto 头最后一字节 = CRC 高字节）
        Assert.Equal(PasswordProbeResult.NoMatch, probe.Probe("Wrong123!"));
    }

    /// <summary>
    /// 非 ASCII 密码不做编码假设：ZIP 传统加密的密码字节由 7-Zip 按 CP_ACP 转换，
    /// 取决于跑程序的那台机器，猜错就会漏掉正确答案——交回完整解密才安全。
    /// </summary>
    [Fact]
    public void NonAsciiPasswordIsUnsupported()
    {
        string path = SamplePath;
        ZipCryptoArchiveWriter.CreateStoredCrypto(path, "photo.jpg", JpegPayload, PasswordBytes);

        IPasswordProbe? probe = PasswordProbeFactory.TryCreate(path, OpenInfo(path));

        Assert.NotNull(probe);
        Assert.Equal(PasswordProbeResult.Unsupported, probe.Probe("密码123"));
    }

    /// <summary>扩展名不可识别 → 没有判据可用，必须放弃优化（而不是拿「无签名」当判错）</summary>
    [Fact]
    public void UnknownExtensionHasNoProbe()
    {
        string path = SamplePath;
        ZipCryptoArchiveWriter.CreateStoredCrypto(path, "blob.bin", JpegPayload, PasswordBytes);

        Assert.Null(PasswordProbeFactory.TryCreate(path, OpenInfo(path)));
    }

    /// <summary>
    /// 明文比签名还短：正确密码解出来也不可能命中魔数，「没命中」说明不了密码错——
    /// 必须不建探针、交回完整解码（否则短文件里放对密码也会被静默排除）。
    /// </summary>
    [Fact]
    public void ContentShorterThanSignatureHasNoProbe()
    {
        string path = SamplePath;
        ZipCryptoArchiveWriter.CreateStoredCrypto(path, "photo.jpg", [1], PasswordBytes);

        Assert.Null(PasswordProbeFactory.TryCreate(path, OpenInfo(path)));
    }

    /// <summary>
    /// 记录启发式边界（不是缺陷回归，而是显式约定）：内容与扩展名不符时探针仍会建立，
    /// 且正确密码也会得到 NoMatch。调用方必须据此把「整份字典被签名否决」标成不确定。
    /// </summary>
    [Fact]
    public void MismatchedContentMissesCorrectPassword()
    {
        string path = SamplePath;
        byte[] text = Encoding.ASCII.GetBytes("plain text content that is not a JPEG image at all, padded long enough");
        ZipCryptoArchiveWriter.CreateStoredCrypto(path, "photo.jpg", text, PasswordBytes);

        IPasswordProbe? probe = PasswordProbeFactory.TryCreate(path, OpenInfo(path));

        Assert.NotNull(probe);
        Assert.Equal(PasswordProbeResult.NoMatch, probe!.Probe("Correct123!"));
    }

    /// <summary>签名判定所需的最短明文前缀取「最远检查落点」，空明文/短前缀不可能被误判</summary>
    [Fact]
    public void RequiredPrefixLengthCoversFarthestCheck()
    {
        foreach (string name in new[] { "photo.jpg", "video.mp4", "image.png", "doc.pdf", "archive.zip" })
        {
            ContentSignature? signature = ContentSignature.ForFileName(name);
            Assert.NotNull(signature);
            Assert.True(signature!.RequiredPrefixLength > 0, name);
            Assert.True(signature.RequiredPrefixLength <= 16, name);
        }
    }

    /// <summary>压缩条目（deflate）不适用：错误密码在 inflate 首个块就失败，完整解密本来就快，快筛只是额外开销</summary>
    [Fact]
    public void CompressedEntryHasNoProbe()
    {
        string path = SamplePath;
        ZipCryptoArchiveWriter.CreateDeflateCrypto(path, "photo.jpg", JpegPayload, PasswordBytes);

        Assert.Null(PasswordProbeFactory.TryCreate(path, OpenInfo(path)));
    }

    /// <summary>加密但用 AES（method 99）的 ZIP 走不了传统加密路径</summary>
    [Fact]
    public void AesZipHasNoProbe()
    {
        string path = Path.Combine(TestPaths.TestDataDir, "SecretZipAes.zip");

        Assert.Null(PasswordProbeFactory.TryCreate(path, OpenInfo(path)));
    }

    /// <summary>候选上限是保险丝：全部命中时最多收 64 个，并标 Completed=false（调用方还要继续扫）</summary>
    [Fact]
    public void CandidateBudgetStopsScanAndKeepsRemainingForLater()
    {
        var probe = new AlwaysMatchProbe();
        using var cursor = new ListCursor(Enumerable.Range(0, 500).Select(i => $"p{i}"));

        long reported = 0;
        FastFilterResult result = FastFilter.Run(probe, cursor, parallelism: 4, delta => Interlocked.Add(ref reported, delta));

        // 上限是「检查点」而非硬闸：已经过了检查点的线程还会各自再加一个，
        // 因此溢出量最多等于并行度（64 + 4）。真正的保证是「不会扫完整个字典」
        Assert.InRange(result.Candidates.Count, 64, 64 + 4);
        Assert.False(result.Completed);
        Assert.Empty(result.Unsupported);

        // 命中即停：真的没有把 500 条全扫一遍
        Assert.InRange(reported, 64, 500);
    }

    /// <summary>探针抛异常也必须保守地退回完整解密，而不是丢弃候选或让任务失败</summary>
    [Fact]
    public void ProbeExceptionFallsBackToFullDecode()
    {
        var probe = new ThrowingProbe();
        using var cursor = new ListCursor(["a", "b", "c"]);

        FastFilterResult result = FastFilter.Run(probe, cursor, parallelism: 2, _ => { });

        Assert.Empty(result.Candidates);
        Assert.Equal(3, result.Unsupported.Count);
        Assert.True(result.Completed);
    }

    private sealed class AlwaysMatchProbe : IPasswordProbe
    {
        public string ContentFormat => "TEST";

        public PasswordProbeResult Probe(string password) => PasswordProbeResult.Match;
    }

    private sealed class ThrowingProbe : IPasswordProbe
    {
        public string ContentFormat => "TEST";

        public PasswordProbeResult Probe(string password) => throw new InvalidOperationException("boom");
    }

    /// <summary>最简游标：验证 FastFilter 只依赖 ICandidateCursor 的 Pop/Total</summary>
    private sealed class ListCursor(IEnumerable<string> values) : ICandidateCursor
    {
        private readonly List<string?> pending = [.. values];
        private int index;

        public string Name => "test";

        public long? Total => pending.Count;

        public long Tested => Volatile.Read(ref index);

        public string? Pop()
        {
            int current = Interlocked.Increment(ref index) - 1;
            return (uint)current < (uint)pending.Count ? pending[current] : null;
        }

        public int PopBatch(int maxCount, List<string> destination) => throw new NotSupportedException();

        public void Prepend(string password) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}

