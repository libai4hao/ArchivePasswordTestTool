using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 7z「存储模式」的快速判错（单文件与多文件 store 包）。
/// <para>
/// 背景：7z 的加密头里没有密码校验值，Copy（不压缩）编码的密文也没有任何可自校验结构，
/// 错误密码必须解到文件尾靠 CRC 判错。实测 100MB 单文件 64 个/秒，且加线程与加进程
/// 都无效（瓶颈是内存带宽）。本探测器自己派生 7zAES 密钥、只解首块比对格式签名。
/// </para>
/// <para>
/// 样本一律用 7z.exe 真实生成（不用手写合成）：7zAES 的 coder properties 布局、
/// 密码编码、CBC 补齐这些细节必须以真实实现为准——开发时凭记忆写的 24 种参数组合全错，
/// 对照 7-Zip 源码后才解出明文。这类偏差只有「真实样本 + 7-Zip 能解开」才能兜住。
/// </para>
/// </summary>
// 必须进 TestData 集合：本类自带 Lazy<TestDataFixture>，而夹具构造会把 TestData 下的
// RAR 样本整体重写一遍（TestDataFixture.CreateRarFixtureFiles 刻意覆盖）。夹具侧已改成
// 「暂存后原子替换」，读者不会再拷到半成品；仍留在集合里是为了不重复付出构造开销。
[Collection(TestDataCollection.Name)]
public sealed class SevenZipStoreProbeTests
{
    private const string CorrectPassword = "Correct123!";

    private static readonly Lazy<TestDataFixture> Fixture = new(() => new TestDataFixture());

    private static string SevenZipExe => Fixture.Value.SevenZipExe;

    private static string DllPath =>
        SevenZip.LocateInstalledLibrary() ?? EmbeddedSevenZip.TryExtractDll()!;

    /// <summary>正确密码必须命中，错误密码必须不命中</summary>
    [Fact]
    public void ProbeMatchesCorrectPasswordAndRejectsWrongOne()
    {
        using var sample = new SevenZipStoreSample(4096);

        var probe = SevenZipStoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal("MP4", probe!.ContentFormat);
        Assert.Equal("Sample.mp4", probe.EntryName);
        Assert.Equal(PasswordProbeResult.Match, probe.Probe(CorrectPassword));
        Assert.Equal(PasswordProbeResult.NoMatch, probe.Probe("WrongPassword123"));
    }

    /// <summary>
    /// 密码字节是 UTF-16LE（7-Zip 内部就是宽字符串）。非 ASCII 密码必须同样命中——
    /// 若这里失败，说明编码假设错了，而错误假设会静默漏掉正确答案。
    /// </summary>
    [Theory]
    [InlineData("密码123")]
    [InlineData("pässwort")]
    [InlineData("пароль")]
    public void NonAsciiPasswordMatches(string password)
    {
        using var sample = new SevenZipStoreSample(1024, password);

        var probe = SevenZipStoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal(PasswordProbeResult.Match, probe!.Probe(password));
        Assert.Equal(PasswordProbeResult.NoMatch, probe.Probe(password + "x"));
    }

    /// <summary>明文大小不是 16 的倍数时，打包流会被补齐——必须仍能定位首块</summary>
    [Theory]
    [InlineData(25)]
    [InlineData(31)]
    [InlineData(1000)]
    [InlineData(4097)]
    public void NonBlockAlignedSizeIsSupported(int size)
    {
        using var sample = new SevenZipStoreSample(size);

        var probe = SevenZipStoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal(PasswordProbeResult.Match, probe!.Probe(CorrectPassword));
    }

    /// <summary>
    /// 明文比格式签名还短（MP4 签名需要 8 字节）：正确密码解出来也不可能命中，
    /// 「没命中」不能说明密码错——必须不建探针、交回完整解码。
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(7)]
    public void PayloadShorterThanSignatureIsNotEligible(int size)
    {
        using var sample = new SevenZipStoreSample(size);

        Assert.Null(SevenZipStoreProbe.TryCreate(sample.Path, sample.Info));
    }

    /// <summary>
    /// 大于签名所需长度、但小于一个 AES 块（16 字节）的载荷：首块含 CBC 补齐的零字节，
    /// 不可能命中 MP4 签名。探针可以建立，但必须如实返回 NoMatch 且不崩。
    /// </summary>
    [Theory]
    [InlineData(8)]
    [InlineData(15)]
    public void PayloadSmallerThanBlockButCoveringSignatureReturnsNoMatch(int size)
    {
        using var sample = new SevenZipStoreSample(size);

        var probe = SevenZipStoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal(PasswordProbeResult.NoMatch, probe!.Probe(CorrectPassword));
    }

    /// <summary>
    /// 记录启发式边界：内容与扩展名不符（文本冒名 .mp4）时探针仍建立，正确密码也得到 NoMatch。
    /// 端到端必须把这种「整份字典被签名否决」标成不确定，而不是当作确认未找到。
    /// </summary>
    [Fact]
    public void MismatchedContentMissesCorrectPassword()
    {
        using var sample = new SevenZipStoreSample(
            payloadSize: 0,
            payloadFactory: _ => Encoding.ASCII.GetBytes("plain text masquerading as an mp4 file, long enough to cover the header"));

        var probe = SevenZipStoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal(PasswordProbeResult.NoMatch, probe!.Probe(CorrectPassword));
    }

    /// <summary>压缩编码（LZMA）的密文有内部结构，7-Zip 首块即判错，不需要也不应该走这条路</summary>
    [Fact]
    public void CompressedArchiveIsNotEligible()
    {
        using var sample = new SevenZipStoreSample(4096, method: "-mx=5");

        Assert.Null(SevenZipStoreProbe.TryCreate(sample.Path, sample.Info));
    }

    /// <summary>header 加密时 Open 阶段就验证密码，快速判错没有意义</summary>
    [Fact]
    public void HeaderEncryptedArchiveIsNotEligible()
    {
        using var sample = new SevenZipStoreSample(4096, extraArguments: ["-mhe=on"]);

        Assert.Null(SevenZipStoreProbe.TryCreate(sample.Path, sample.Info));
    }

    /// <summary>
    /// 部分加密（同一包里既有明文条目又有加密条目）不建探针：7-Zip 只需测那个小的加密条目，
    /// 完整路径本来就不贵。这里用真实 7z.exe 造混合包、再走真实 <see cref="ArchiveContext"/>
    /// 取 <c>SupportsQuickTest</c>——手写 Info 会把「这个门槛到底有没有生效」测成假象。
    /// </summary>
    [Fact]
    public void PartiallyEncryptedArchiveIsNotEligible()
    {
        using var sample = new SevenZipStoreSample(4096, partialEncryption: true);

        using var context = new ArchiveContext(DllPath, sample.Path, password: null);

        Assert.True(context.Info.IsEncrypted);
        Assert.True(context.Info.SupportsQuickTest);
        Assert.Null(SevenZipStoreProbe.TryCreate(sample.Path, context.Info));
    }

    /// <summary>
    /// 多文件 store 包：7z 对 store 多文件默认「一文件一个 folder」（非固实），头部再被
    /// LZMA 编码。映射按「有流条目顺序 → 子流顺序」找到具体文件，签名判据不变。
    /// </summary>
    [Fact]
    public void MultiFileStoreArchiveUsesFirstEntry()
    {
        using var sample = new SevenZipStoreSample(4096, additionalFile: true);
        sample.Info.FileCount = 2;

        var probe = SevenZipStoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal("Sample.mp4", probe!.EntryName);
        Assert.Equal(PasswordProbeResult.Match, probe.Probe(CorrectPassword));
        Assert.Equal(PasswordProbeResult.NoMatch, probe.Probe("WrongPassword123"));
    }

    /// <summary>多文件 + 明文头（<c>-mhc=off</c>）：不经过编码头展开也能识别</summary>
    [Fact]
    public void MultiFilePlainHeaderArchiveUsesFirstEntry()
    {
        using var sample = new SevenZipStoreSample(4096, additionalFile: true, extraArguments: ["-mhc=off"]);
        sample.Info.FileCount = 2;

        var probe = SevenZipStoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal(PasswordProbeResult.Match, probe!.Probe(CorrectPassword));
    }

    /// <summary>
    /// 首个条目是空文件（KEmptyStream）：它不占用固实流的字节，
    /// 映射要跳过它、落到真正的第一个有流条目上，且签名判据仍然成立
    /// </summary>
    [Fact]
    public void MultiFileWithEmptyFirstEntrySkipsIt()
    {
        using var sample = new SevenZipStoreSample(4096, additionalFile: true, emptyFirstFile: true);
        sample.Info.FileCount = 3;

        var probe = SevenZipStoreProbe.TryCreate(sample.Path, sample.Info);

        Assert.NotNull(probe);
        Assert.Equal("Sample.mp4", probe!.EntryName);
        Assert.Equal(PasswordProbeResult.Match, probe.Probe(CorrectPassword));
        Assert.Equal(PasswordProbeResult.NoMatch, probe.Probe("WrongPassword123"));
    }

    /// <summary>扩展名不在签名表内时无法判断「解密结果像不像真实文件」，必须放弃</summary>
    [Fact]
    public void UnknownExtensionIsNotEligible()
    {
        using var sample = new SevenZipStoreSample(4096, entryName: "Sample.unknownext");

        Assert.Null(SevenZipStoreProbe.TryCreate(sample.Path, sample.Info));
    }

    /// <summary>非 7z 格式不应被误判</summary>
    [Fact]
    public void OtherFormatsAreNotEligible()
    {
        using var sample = new SevenZipStoreSample(4096);
        sample.Info.Type = SevenZipGuids.CLSID_CFormatRar;

        Assert.Null(SevenZipStoreProbe.TryCreate(sample.Path, sample.Info));
    }

    /// <summary>未加密的包不需要判错器</summary>
    [Fact]
    public void UnencryptedArchiveIsNotEligible()
    {
        using var sample = new SevenZipStoreSample(4096);
        sample.Info.IsEncrypted = false;

        Assert.Null(SevenZipStoreProbe.TryCreate(sample.Path, sample.Info));
    }

    /// <summary>
    /// 端到端：快速筛选命中后仍由 7-Zip 完整确认。
    /// 关闭快速筛选的那一次同时反向验证了 KDF —— 密钥算错就解不开真实 7z 存档。
    /// </summary>
    [Fact]
    public void EndToEndFindsPasswordWithAndWithoutFastFilter()
    {
        using var sample = new SevenZipStoreSample(64 * 1024);

        string dictPath = Path.ChangeExtension(sample.Path, ".txt");
        File.WriteAllLines(dictPath, ["wrong1", "wrong2", CorrectPassword, "wrong3"]);

        try
        {
            var fast = ToolRunner.Run(dictPath, sample.Path);
            Assert.Equal(0, fast.ExitCode);
            Assert.Contains(CorrectPassword, fast.Output);

            // 断言快筛提示已出现：用格式名（ASCII）而不是中文文案——
            // FastFilterActive 在所有语言下都含 {0}（内容格式名），这个断言才能跨 UI 语言成立
            Assert.Contains("MP4", fast.Output);

            var slow = ToolRunner.Run(dictPath, sample.Path, ("APTT_NO_FAST_FILTER", "1"));
            Assert.Equal(0, slow.ExitCode);
            Assert.Contains(CorrectPassword, slow.Output);
        }
        finally
        {
            File.Delete(dictPath);
        }
    }

    /// <summary>端到端：多文件 store 包在真实进程里也要走快筛并确认到正确密码</summary>
    [Fact]
    public void EndToEndMultiFileStoreFindsPassword()
    {
        using var sample = new SevenZipStoreSample(64 * 1024, additionalFile: true);

        string dictPath = Path.ChangeExtension(sample.Path, ".txt");
        File.WriteAllLines(dictPath, ["wrong1", "wrong2", CorrectPassword, "wrong3"]);

        try
        {
            var result = ToolRunner.Run(dictPath, sample.Path);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains(CorrectPassword, result.Output);
            Assert.Contains("MP4", result.Output);
        }
        finally
        {
            File.Delete(dictPath);
        }
    }

    /// <summary>负例：字典里没有正确密码时，快速筛选必须报告未找到（不能出现假阳性）</summary>
    [Fact]
    public void EndToEndReportsNotFoundForAllWrongPasswords()
    {
        using var sample = new SevenZipStoreSample(64 * 1024);

        string dictPath = Path.ChangeExtension(sample.Path, ".txt");
        File.WriteAllLines(dictPath, ["wrong1", "wrong2", "wrong3"]);

        try
        {
            var result = ToolRunner.Run(dictPath, sample.Path);

            Assert.Equal(0, result.ExitCode);
            Assert.DoesNotContain(CorrectPassword, result.Output);
        }
        finally
        {
            File.Delete(dictPath);
        }
    }

    /// <summary>
    /// 端到端假阴性回归（7z 变体）：文本内容冒名 Sample.mp4，正确密码在字典里。
    /// 默认快筛否决 → 结果标成不确定（账本 inconclusive / ExhaustedBySignature）；
    /// -FallbackFullDecode 走完整解码后由 7-Zip 真正解出密码。
    /// </summary>
    [Fact]
    public void EndToEndMismatchedContentIsInconclusiveByDefaultAndFoundWithFallback()
    {
        using var sample = new SevenZipStoreSample(
            payloadSize: 0,
            payloadFactory: _ => Encoding.ASCII.GetBytes("plain text masquerading as an mp4 file, long enough to cover the header"));

        string dictPath = Path.ChangeExtension(sample.Path, ".txt");
        File.WriteAllLines(dictPath, ["wrong1", "wrong2", CorrectPassword, "wrong3"]);
        string defaultLedger = Path.Combine(Path.GetDirectoryName(sample.Path)!, "mismatch-default.json");
        string fallbackLedger = Path.Combine(Path.GetDirectoryName(sample.Path)!, "mismatch-fallback.json");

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
            File.Delete(dictPath);
        }
    }

    /// <summary>用 7z.exe 生成的真实样本 + 与之匹配的 <see cref="ArchiveInfo"/></summary>
    private sealed class SevenZipStoreSample : IDisposable
    {
        private readonly string _payloadPath;
        private readonly string _directory;

        public SevenZipStoreSample(
            int payloadSize,
            string password = CorrectPassword,
            string method = "-mx=0",
            string entryName = "Sample.mp4",
            string[]? extraArguments = null,
            bool additionalFile = false,
            bool emptyFirstFile = false,
            bool partialEncryption = false,
            Func<int, byte[]>? payloadFactory = null)
        {
            _directory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), $"Aptt7z{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);

            _payloadPath = System.IO.Path.Combine(_directory, entryName);
            File.WriteAllBytes(_payloadPath, payloadFactory?.Invoke(payloadSize) ?? CreateMp4LikePlaintext(payloadSize));

            Path = System.IO.Path.Combine(_directory, "Sample.7z");

            var inputs = new List<string>();

            // 空文件排在前面：7z 把它记成 KEmptyStream，打包流从下一个条目开始
            if (emptyFirstFile)
            {
                string empty = System.IO.Path.Combine(_directory, "Empty.mp4");
                File.WriteAllBytes(empty, []);
                inputs.Add(empty);
            }

            inputs.Add(_payloadPath);

            if (additionalFile)
            {
                string second = System.IO.Path.Combine(_directory, "Extra.bin");
                File.WriteAllBytes(second, CreateMp4LikePlaintext(1024));
                inputs.Add(second);
            }

            var arguments = new List<string>
            {
                "a", "-t7z", method, "-p" + password, "-y", Path,
            };

            arguments.AddRange(inputs);

            if (extraArguments is not null)
            {
                arguments.AddRange(extraArguments);
            }

            if (!partialEncryption)
            {
                RunSevenZip(arguments);
                return;
            }

            // 部分加密：先放一个明文条目（不带 -p），再用 -p 追加加密条目。
            // 7-Zip 允许同一包里混合加密与未加密条目，Encrypted 属性按条目给出。
            string plain = System.IO.Path.Combine(_directory, "Plain.mp4");
            File.WriteAllBytes(plain, CreateMp4LikePlaintext(1024));
            RunSevenZip(["a", "-t7z", method, "-y", Path, plain]);
            RunSevenZip(["a", "-t7z", method, "-p" + password, "-y", Path, _payloadPath]);
            Info.FileCount = 2;
        }

        public string Path { get; }

        public ArchiveInfo Info { get; } = new()
        {
            Type = SevenZipGuids.CLSID_CFormat7z,
            FileCount = 1,
            IsEncrypted = true,
            IsHeaderEncryption = false,
            SupportsQuickTest = false,
        };

        /// <summary>以合法 MP4 首盒开头、其余为确定性填充的明文</summary>
        private static byte[] CreateMp4LikePlaintext(int length)
        {
            byte[] plaintext = new byte[length];
            if (length >= 24)
            {
                BinaryPrimitives.WriteUInt32BigEndian(plaintext, 0x18);
                Encoding.ASCII.GetBytes("ftyp").CopyTo(plaintext, 4);
                Encoding.ASCII.GetBytes("isom").CopyTo(plaintext, 8);
                BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(12), 0x200);
                Encoding.ASCII.GetBytes("isomiso2").CopyTo(plaintext, 16);
            }

            for (int i = 24; i < plaintext.Length; i++)
            {
                plaintext[i] = (byte)(i * 7 + 3);
            }

            return plaintext;
        }

        private static void RunSevenZip(List<string> arguments)
        {
            var startInfo = new ProcessStartInfo(SevenZipExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo);
            Assert.NotNull(process);

            string stdout = process!.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();

            Assert.True(process.ExitCode == 0, $"7z 创建样本失败（exit {process.ExitCode}）：\n{stdout}\n{stderr}");
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
                // 临时样本清理失败不影响断言
            }
        }
    }
}
