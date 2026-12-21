using System.Text.Json;
using ArchivePasswordTestTool.Properties;
using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 快筛的端到端接线：真实进程跑「ZipCrypto Store + 可识别扩展名」的合成包，
/// 对照 APTT_NO_FAST_FILTER（完整解密）与默认（快筛）两条路径。
/// <para>
/// 这里守的是接线而不是算法：探针有没有被建立、字典阶段有没有被替换、
/// -FallbackFullDecode 与 APTT_NO_FAST_FILTER 两个开关是否真的生效。
/// 算法本身的边界见 <see cref="FastFilterTests"/>。
/// </para>
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class FastFilterEndToEndTests : IDisposable
{
    private readonly ITestOutputHelper output;
    /// <summary>最小 JPEG 头，足够让扩展名 → 签名 → 首块比对命中</summary>
    private static readonly byte[] JpegPayload =
    [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01,
        0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9,
    ];

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"ApttFastE2E{Guid.NewGuid():N}");

    private string ArchivePath => Path.Combine(dir, "fast.zip");

    private string HitDict => Path.Combine(dir, "hit.txt");

    private string MissDict => Path.Combine(dir, "miss.txt");

    private string LedgerPath => Path.Combine(dir, "ledger.json");

    public FastFilterEndToEndTests(ITestOutputHelper output)
    {
        this.output = output;
        Directory.CreateDirectory(dir);

        ZipCryptoArchiveWriter.CreateStoredCrypto(
            ArchivePath, "photo.jpg", JpegPayload, "Correct123!"u8);

        // 正确密码放最后：快筛必须真的扫过前面的错误项才算「找到」
        var lines = Enumerable.Range(0, 40).Select(i => $"wrongpass{i}").ToList();
        lines.Add("Correct123!");
        File.WriteAllLines(HitDict, lines);

        File.WriteAllLines(MissDict, lines.Take(40));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 清理失败不影响断言
        }
    }

    /// <summary>
    /// 去掉所有空白后比对。控制台输出会按窗口宽度折行（<c>-FallbackFullDecode</c>
    /// 这种连字符词几乎必然被切开），直接比对整句会假失败。
    /// 取 20 个字符足够唯一，又不至于跨到折行处。
    /// </summary>
    private static bool Mentions(string output, string resourceText)
    {
        static string Squash(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));

        string needle = Squash(resourceText);
        return Squash(output).Contains(needle[..Math.Min(needle.Length, 20)], StringComparison.Ordinal);
    }

    private (int ExitCode, string Output) Run(string arguments, params (string, string)[] env) =>
        TestProcessRunner.RunTool(arguments, output, timeoutMs: 180_000, env);

    [Fact]
    public void FastFilterPathFindsPassword()
    {
        var (exitCode, text) = Run($"-F \"{ArchivePath}\" -D \"{HitDict}\" -NoExtract");

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, text);
        Assert.True(Mentions(text, Resources.FastFilterStarting), "缺少快筛启动提示");
    }

    /// <summary>
    /// A/B 对照：关掉快筛后走完整解密，结论必须完全一致——快筛只能是加速，不能改变答案。
    /// </summary>
    [Fact]
    public void DisabledFastFilterStillFindsSamePassword()
    {
        var (exitCode, text) = Run(
            $"-F \"{ArchivePath}\" -D \"{HitDict}\" -NoExtract",
            ("APTT_NO_FAST_FILTER", "1"));

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, text);
        Assert.False(Mentions(text, Resources.FastFilterStarting), "关掉快筛后不应出现快筛提示");
    }

    /// <summary>
    /// 签名否决整个字典时默认不做逐条完整解密，并且必须明说这一点——
    /// 否则用户会把「按签名排除」误读成「真的每条都解过」。
    /// </summary>
    [Fact]
    public void ExhaustedFastFilterSaysSoAndStops()
    {
        var (exitCode, text) = Run($"-F \"{ArchivePath}\" -D \"{MissDict}\" -NoExtract -NoFallback");

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, text);
        Assert.True(Mentions(text, Resources.FastFilterExhausted), "缺少「按签名排除」的说明");
    }

    /// <summary>
    /// -FallbackFullDecode 只在「快筛否决了整个字典」之后才意味着完整解密复核，
    /// 因此这里必须用无命中字典：用命中字典时快筛会先找到候选，根本走不到复核。
    /// </summary>
    [Fact]
    public void FallbackFullDecodeRunsFullSweepAfterExhaustion()
    {
        var (exitCode, text) = Run($"-F \"{ArchivePath}\" -D \"{MissDict}\" -Json \"{LedgerPath}\" -NoExtract -NoFallback -FallbackFullDecode");

        Assert.Equal(0, exitCode);
        Assert.True(Mentions(text, Resources.FastFilterFallback), "缺少「完整复核」的说明");
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, text);

        // 尝试数口径：快筛 40 条 + 完整解码 40 条 = 80 次物理尝试（回退不覆盖前一段的计数）
        using JsonDocument ledger = JsonDocument.Parse(File.ReadAllText(LedgerPath));
        JsonElement target = ledger.RootElement.GetProperty("targets")[0];
        Assert.Equal("not-found", target.GetProperty("status").GetString());
        Assert.Equal(80, target.GetProperty("attempts").GetInt64());

        // 完整解码回退过：账本可区分「快筛 40 + 完整解码 40」与纯快筛否决
        JsonElement stage = target.GetProperty("stages")[0];
        Assert.True(stage.GetProperty("fastFilterFallback").GetBoolean());
        Assert.Equal(40, stage.GetProperty("fastFilterTested").GetInt64());
        Assert.Equal(40, stage.GetProperty("fullDecodeTested").GetInt64());
        Assert.False(target.TryGetProperty("inconclusive", out _));
    }

    /// <summary>
    /// 假阴性链路的端到端回归：文本内容冒名 photo.jpg，正确密码在字典里。
    /// 默认路径快筛会把整份字典判掉——结果必须显式标成「不确定」而不是普通的「未找到」，
    /// 账本（inconclusive / ExhaustedBySignature / 快筛与完整解码计数）要能区分，
    /// 而 -FallbackFullDecode 才能真正跑完整解码把密码找回来。
    /// </summary>
    [Fact]
    public void MismatchedContentIsInconclusiveByDefaultAndFoundWithFallback()
    {
        string mismatched = Path.Combine(dir, "mismatched.zip");
        ZipCryptoArchiveWriter.CreateStoredCrypto(
            mismatched, "photo.jpg", System.Text.Encoding.ASCII.GetBytes("plain text, not a real JPEG, padded long enough for a block"), "Correct123!"u8);

        string defaultLedger = Path.Combine(dir, "mismatched-default.json");
        string fallbackLedger = Path.Combine(dir, "mismatched-fallback.json");

        // ① 默认：快筛否决整份字典 → 退出码仍 0，但不是「确认没有」而是不确定结论
        var (exitCode, text) = Run(
            $"-F \"{mismatched}\" -D \"{HitDict}\" -NoExtract -NoFallback -NoQuery -NoReport -Json \"{defaultLedger}\"");

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, text);
        Assert.True(Mentions(text, Resources.PasswordNotFoundInconclusive), "缺少「结论不确定」的文案");
        Assert.True(Mentions(text, Resources.FastFilterExhausted), "缺少「按签名排除」的说明");

        using (JsonDocument ledger = JsonDocument.Parse(File.ReadAllText(defaultLedger)))
        {
            JsonElement root = ledger.RootElement;
            Assert.Equal(1, root.GetProperty("counts").GetProperty("notFound").GetInt32());
            Assert.Equal(1, root.GetProperty("counts").GetProperty("inconclusive").GetInt32());
            JsonElement target = root.GetProperty("targets")[0];
            Assert.Equal("not-found", target.GetProperty("status").GetString());
            Assert.True(target.GetProperty("inconclusive").GetBoolean());
            JsonElement stage = target.GetProperty("stages")[0];
            Assert.Equal("ExhaustedBySignature", stage.GetProperty("status").GetString());
            Assert.Equal("fastfilter", stage.GetProperty("engine").GetString());
            Assert.Equal(41, stage.GetProperty("fastFilterTested").GetInt64());
            Assert.False(stage.TryGetProperty("fullDecodeTested", out _));
            Assert.False(stage.TryGetProperty("fastFilterFallback", out _));
        }

        // ② -FallbackFullDecode：快筛否决后真正逐条完整解码，把正确密码找回来
        var (fallbackExit, fallbackText) = Run(
            $"-F \"{mismatched}\" -D \"{HitDict}\" -NoExtract -NoFallback -NoQuery -NoReport -Json \"{fallbackLedger}\" -FallbackFullDecode");

        Assert.Equal(0, fallbackExit);
        Assert.Contains(TestDataFixture.CorrectPassword, fallbackText);

        using (JsonDocument ledger = JsonDocument.Parse(File.ReadAllText(fallbackLedger)))
        {
            JsonElement root = ledger.RootElement;
            Assert.Equal(0, root.GetProperty("counts").GetProperty("notFound").GetInt32());
            Assert.False(root.GetProperty("counts").TryGetProperty("inconclusive", out _));
            JsonElement target = root.GetProperty("targets")[0];
            Assert.Equal("found", target.GetProperty("status").GetString());
            Assert.Equal("Correct123!", target.GetProperty("password").GetString());
            Assert.False(target.TryGetProperty("inconclusive", out _));
            JsonElement stage = target.GetProperty("stages")[0];
            Assert.Equal("Found", stage.GetProperty("status").GetString());
            Assert.Equal(41, stage.GetProperty("fastFilterTested").GetInt64());
            Assert.True(stage.GetProperty("fastFilterFallback").GetBoolean());
            Assert.InRange(stage.GetProperty("fullDecodeTested").GetInt64(), 1, 41);
            Assert.Equal(
                target.GetProperty("attempts").GetInt64(),
                stage.GetProperty("fastFilterTested").GetInt64() + stage.GetProperty("fullDecodeTested").GetInt64());
        }
    }

    /// <summary>内容比签名短时不建探针：默认路径直接走完整解码，不会出现快筛提示，也不会假阴性</summary>
    [Fact]
    public void ShortContentSkipsFastFilterAndFindsPassword()
    {
        string tiny = Path.Combine(dir, "tiny.zip");
        ZipCryptoArchiveWriter.CreateStoredCrypto(tiny, "tiny.jpg", [1], "Correct123!"u8);
        string dict = Path.Combine(dir, "tiny-dict.txt");
        File.WriteAllLines(dict, ["wrongpass0", "Correct123!", "wrongpass1"]);

        var (exitCode, text) = Run($"-F \"{tiny}\" -D \"{dict}\" -NoExtract -NoQuery -NoReport");

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, text);
        Assert.False(Mentions(text, Resources.FastFilterStarting), "短内容不应建立快筛探针");
    }
}

