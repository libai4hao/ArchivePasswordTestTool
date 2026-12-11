using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ArchivePasswordTestTool.Properties;
using ArchivePasswordTestTool.Tests.Infrastructure;
using System.Text.RegularExpressions;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 端到端集成测试：启动真实进程运行主程序，覆盖本次重构手工验证过的全部场景矩阵。
/// 成功 = exit 0 且输出包含密码；失败负例 = exit 0 且不包含密码；格式不识别 = exit 1。
/// 输出按 UTF-8 读取——主程序在重定向时已统一为 UTF-8（见 Program.Main）。
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class EndToEndTests(TestDataFixture fx, ITestOutputHelper output)
{
    public static TheoryData<string, string> PositiveCases => new()
    {
        // (字典, 压缩包)
        { "PasswordDictionary.txt", "Secret.7z" },
        { "PasswordDictionary.txt", "SecretZip.zip" },
        { "PasswordDictionary.txt", "SecretHeader.7z" },
        { "PasswordDictionary.txt", "SecretSplit.7z.001" },
        { "PasswordDictionary.txt", "SecretSplitHeader.7z.001" },
        { "PasswordDictionary.txt", "SecretSplitZip.zip.001" },
        { "PasswordDictionary.txt", "SecretSfx.exe" },
        { "PasswordDictionary.txt", "SecretSfxHeader.exe" },
        { "DictOK.txt", "Secret.7z" },          // 最小可行流程
        { "DictOK.txt", "SecretSfx.exe" },     // 单密码正确路径（曾触发 Write 回调崩溃）
    };

    private static readonly Regex AnsiEscape = new(@"\x1B\[[0-9;]*m", RegexOptions.Compiled);

    /// <summary>GPU 可用性探测结果缓存：hashcat -I 首次要 10~15 秒，两个用例共用一次结果</summary>
    private static bool? gpuReady;

    private static string StripAnsi(string text) => AnsiEscape.Replace(text, string.Empty);

    [Theory, MemberData(nameof(PositiveCases))]
    public void FindsCorrectPassword(string dictionary, string archive)
    {
        var (ExitCode, Output) = RunTool($"-D \"{fx.Dict(dictionary)}\" -F \"{fx.Archive(archive)}\"");

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
    }

    [Fact]
    public void EmptyArchivePathFails()
    {
        // 缺少 -F 参数应走 FileNotFoundException 分支：exit 1
        var (ExitCode, Output) = RunTool($"-D \"{fx.Dict("DictOK.txt")}\"");

        Assert.Equal(1, ExitCode);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, Output);
    }

    [Fact]
    public void AllWrongPasswordsReportNotFound()
    {
        var (ExitCode, Output) = RunTool($"-D \"{fx.Dict("Dict7.txt")}\" -F \"{fx.Archive("Secret.7z")}\"");

        Assert.Equal(0, ExitCode);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, Output);
        Assert.False(string.IsNullOrWhiteSpace(StripAnsi(Output)), "程序未输出任何结论");
    }

    [Fact]
    public void AllWrongPasswordsReportNotFoundForSplitArchive()
    {
        var (ExitCode, Output) = RunTool($"-D \"{fx.Dict("Dict7.txt")}\" -F \"{fx.Archive("SecretSplit.7z.001")}\"");

        Assert.Equal(0, ExitCode);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, Output);
    }

    [Fact]
    public void NonArchiveExeReportsUnrecognized()
    {
        var (ExitCode, Output) = RunTool($"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("NotAnArchive.exe")}\"");

        Assert.Equal(1, ExitCode);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, Output);
    }

    [Fact]
    public void SingleThreadGlobalStillFindsPassword()
    {
        // APTT_PARALLELISM=1 曾是并发崩溃的隔离开关，回归保护
        var startInfo = $"-D \"{fx.Dict("PasswordDictionary.txt")}\" -F \"{fx.Archive("Secret.7z")}\"";
        string envValue = Environment.GetEnvironmentVariable("APTT_PARALLELISM") ?? string.Empty;
        try
        {
            var (ExitCode, Output) = RunTool(startInfo, env: ("APTT_PARALLELISM", "1"));

            Assert.Equal(0, ExitCode);
            Assert.Contains(TestDataFixture.CorrectPassword, Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("APTT_PARALLELISM", string.IsNullOrEmpty(envValue) ? null : envValue);
        }
    }
    /// <summary>
    /// 大字典（2100 行，跨批次 refill 边界）在默认饱和并行度下的端到端回归：
    /// 守护 Dictionary 并发 refill 正确性与并行测试全链路，正确密码位于末尾，
    /// 任何因竞态导致的跳行漏报都会让本用例失败
    /// </summary>
    [Fact]
    public void BigDictionaryFullSweepFindsPassword()
    {
        var result = RunTool($"-D \"{fx.Dict("BigDictionary.txt")}\" -F \"{fx.Archive("Secret.7z")}\"", timeoutMs: 300_000);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, result.Output);
    }

    /// <summary>
    /// 密码含格式占位符或 Spectre 标记字符时必须原样输出。
    /// 密码始终作为 <c>string.Format</c> 的**参数**（而非格式串）传入，且输出前经
    /// <c>Markup.Escape</c>：若将来有人把密码当格式串用，<c>{0}</c> 会被替换甚至抛
    /// FormatException；漏掉转义则 <c>[red]</c> 会被当成样式吞掉。
    /// </summary>
    [Theory]
    [InlineData("{0}")]
    [InlineData("{0}Pw{1}")]
    [InlineData("{{pw}}")]
    [InlineData("a{b}c")]
    [InlineData("[red]X[/]")]
    public void PasswordWithFormatOrMarkupCharactersIsReportedVerbatim(string password)
    {
        string archivePath = Path.Combine(Path.GetTempPath(), $"ApttFormat{Guid.NewGuid():N}.7z");
        string dictPath = Path.ChangeExtension(archivePath, ".txt");

        try
        {
            CreateArchiveWithPassword(archivePath, password);
            File.WriteAllLines(dictPath, ["DefinitelyWrong", password]);

            var result = RunTool($"-D \"{dictPath}\" -F \"{archivePath}\"");

            Assert.Equal(0, result.ExitCode);
            // 原样出现既是「找到了密码」的证明，也证明它没被格式化或标记解析吞掉
            Assert.Contains(password, result.Output);
        }
        finally
        {
            File.Delete(archivePath);
            File.Delete(dictPath);
        }
    }

    // ---- S4 回退阶梯 / 生成源 / 预算 / 校验 ----

    [Fact]
    public void LiteralPasswordCracksWithoutDictionary()
    {
        var (ExitCode, Output) = RunTool(
            $"-p {TestDataFixture.CorrectPassword} -F \"{fx.Archive("Secret.7z")}\" -NoFallback -NoQuery -NoExtract");
        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
    }

    [Fact]
    public void NoFallbackWithoutAnySourceFails()
    {
        var (ExitCode, _) = RunTool($"-F \"{fx.Archive("Secret.7z")}\" -NoFallback -NoQuery -NoExtract");
        Assert.Equal(1, ExitCode);
    }

    [Fact]
    public void ExpectMismatchSetsExitOneButReportsActualPassword()
    {
        var (ExitCode, Output) = RunTool(
            $"-p {TestDataFixture.CorrectPassword} -F \"{fx.Archive("Secret.7z")}\" -NoFallback -NoQuery -NoExtract -Expect DefinitelyWrong");
        Assert.Equal(1, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
    }

    [Fact]
    public void ExpectMatchKeepsExitZero()
    {
        var (ExitCode, _) = RunTool(
            $"-p {TestDataFixture.CorrectPassword} -F \"{fx.Archive("Secret.7z")}\" -NoFallback -NoQuery -NoExtract -Expect {TestDataFixture.CorrectPassword}");
        Assert.Equal(0, ExitCode);
    }

    [Fact]
    public void MaskGeneratesAndCracksPassword()
    {
        string archivePath = Path.Combine(Path.GetTempPath(), $"ApttMask{Guid.NewGuid():N}.7z");
        try
        {
            CreateArchiveWithPassword(archivePath, "ab12");
            var (ExitCode, Output) = RunTool(
                $"-Mask \"?l?l?d?d\" -F \"{archivePath}\" -NoFallback -NoQuery -NoExtract");
            Assert.Equal(0, ExitCode);
            Assert.Contains("ab12", Output);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public void GlobalBudgetStopsLadderWithTimeout()
    {
        // 巨大键空间 + 1 秒全局预算：到点停止，未找到 → exit 0（无 -Expect）
        var (ExitCode, _) = RunTool(
            $"-Mask \"?l?l?l?l?l?l\" -F \"{fx.Archive("Secret.7z")}\" -NoFallback -NoQuery -NoExtract -NoGpu -Budget 1");
        Assert.Equal(0, ExitCode);
    }

    /// <summary>用 7-Zip CLI 现场创建一个指定密码的压缩包（密码通过 ArgumentList 传递，不经 shell）</summary>
    private void CreateArchiveWithPassword(string archivePath, string password)
    {
        var startInfo = new ProcessStartInfo(fx.SevenZipExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("a");
        startInfo.ArgumentList.Add("-t7z");
        startInfo.ArgumentList.Add("-p" + password);
        startInfo.ArgumentList.Add(archivePath);
        startInfo.ArgumentList.Add(fx.Archive("Payload.bin"));
        startInfo.ArgumentList.Add("-y");

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);

        string stdout = process!.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0, $"7z 创建压缩包失败（exit {process.ExitCode}）：\n{stdout}\n{stderr}");
    }

    /// <summary>
    /// GBK 编码的中文密码字典必须能正常破解。
    /// <para>
    /// 缺陷背景：字典编码曾硬定为 UTF-8，GBK 密码本（简中 Windows 记事本另存为 ANSI
    /// 的默认结果）整份读成乱码，密码就在字典里也必然报"未找到"。
    /// 本用例同时覆盖两件事：编码探测生效，以及重定向输出为 UTF-8（能断言回中文密码）。
    /// </para>
    /// </summary>
    [Fact]
    public void GbkDictionaryFindsChinesePassword()
    {
        const string Password = "中文密碼测试";

        string archivePath = Path.Combine(Path.GetTempPath(), $"ApttGbk{Guid.NewGuid():N}.7z");
        string dictPath = Path.ChangeExtension(archivePath, ".txt");

        try
        {
            CreateArchiveWithPassword(archivePath, Password);

            DictionaryEncoding.EnsureCodePagesRegistered();
            byte[] gbkContent = Encoding.GetEncoding(936).GetBytes($"WrongPassword\r\n{Password}\r\n");
            File.WriteAllBytes(dictPath, gbkContent);

            var result = RunTool($"-D \"{dictPath}\" -F \"{archivePath}\"");

            Assert.Equal(0, result.ExitCode);
            Assert.Contains(Password, result.Output);
        }
        finally
        {
            File.Delete(archivePath);
            File.Delete(dictPath);
        }
    }

    /// <summary>
    /// 多进程模式端到端：2100 行字典超过多进程阈值，4 个工作进程按批分发，
    /// 正确密码在末尾，验证分发/ACK/结果回传全链路
    /// </summary>
    [Fact]
    public void MultiProcessFindsPasswordInBigDictionary()
    {
        var result = RunTool(
            $"-D \"{fx.Dict("BigDictionary.txt")}\" -F \"{fx.Archive("Secret.7z")}\"",
            timeoutMs: 300_000, ("APTT_WORKERS", "4"));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, result.Output);
    }

    /// <summary>
    /// 多进程模式+header 加密：工作进程按密码重开归档（Open 内 KDF 受同一全局锁），
    /// 多进程同样受益；正确密码在末尾
    /// </summary>
    [Fact]
    public void MultiProcessFindsHeaderEncryptedPassword()
    {
        string dictPath = Path.Combine(Path.GetTempPath(), $"ApttWorkerDict{Guid.NewGuid():N}.txt");
        try
        {
            var lines = new List<string>(300);
            for (int i = 1; i <= 299; i++)
            {
                lines.Add($"WrongWorker{i}");
            }

            lines.Add(TestDataFixture.CorrectPassword);
            File.WriteAllLines(dictPath, lines);

            var result = RunTool(
                $"-D \"{dictPath}\" -F \"{fx.Archive("SecretHeader.7z")}\"",
                timeoutMs: 300_000, ("APTT_WORKERS", "2"));

            Assert.Equal(0, result.ExitCode);
            Assert.Contains(TestDataFixture.CorrectPassword, result.Output);
        }
        finally
        {
            File.Delete(dictPath);
        }
    }

    /// <summary>
    /// 直接驱动工作进程协议：READY → 批回复（含制表符/引号/中文等特殊字符密码）→
    /// 正确密码回传 FOUND → STOP 优雅退出（守护管道协议与 JSON 转义）
    /// </summary>
    [Fact]
    public void WorkerProtocolRoundTrip()
    {
        var startInfo = new ProcessStartInfo(TestPaths.MainExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // 与 RunTool 一致：程序重定向输出为 UTF-8
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("-Worker");
        startInfo.ArgumentList.Add("-F");
        startInfo.ArgumentList.Add(fx.Archive("Secret.7z"));

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);

        try
        {
            var stdin = process!.StandardInput;
            var stdout = process.StandardOutput;

            Assert.Equal("READY", stdout.ReadLine());

            var batch = new List<string>
        {
            "Wrong\tTab", "Wrong\"Quote",
            TestDataFixture.CorrectPassword,
            "Wrong中文", "Wrong[Bracket]",
        };

            stdin.WriteLine(JsonSerializer.Serialize(batch, WorkerJsonContext.Default.ListString));
            stdin.Flush();
            var reply = JsonSerializer.Deserialize(stdout.ReadLine()!, WorkerJsonContext.Default.WorkerBatchReply);
            Assert.NotNull(reply);
            Assert.Equal(3, reply!.Tested); // 制表符等 4 个错误密码 + 正确密码，批内 break
            Assert.Equal(TestDataFixture.CorrectPassword, reply.Found);

            // 协议约定：工作进程回复 FOUND 后立即退出，master 无需再发 STOP
            Assert.True(process.WaitForExit(15000), "工作进程未在限时内退出");
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            KillQuietly(process!);
        }
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch
        {
            // 进程可能已自行退出
        }
    }

    // ---------- RAR 系（样本由 Rar5ArchiveWriter 托管合成，CI 上也真跑） ----------

    [Fact]
    public void Rar5SingleFindsPassword()
    {
        var (ExitCode, Output) = RunTool($"-D \"{fx.Dict("PasswordDictionary.txt")}\" -F \"{fx.Archive("Rar5Single.rar")}\"");

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
    }

    [Fact]
    public void Rar5SplitFindsPassword()
    {
        var (ExitCode, Output) = RunTool($"-D \"{fx.Dict("PasswordDictionary.txt")}\" -F \"{fx.Archive("Rar5Split.part1.rar")}\"");

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
    }

    [Fact]
    public void Rar5HeaderEncryptedSplitFindsPassword()
    {
        var (ExitCode, Output) = RunTool($"-D \"{fx.Dict("PasswordDictionary.txt")}\" -F \"{fx.Archive("Rar5HeaderSplit.part1.rar")}\"");

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
    }

    [Fact]
    public void Rar5SfxFindsPassword()
    {
        var (ExitCode, Output) = RunTool($"-D \"{fx.Dict("PasswordDictionary.txt")}\" -F \"{fx.Archive("RarSfx.exe")}\"");

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
    }

    [Fact]
    public void Rar5SplitWrongPasswordsReportNotFound()
    {
        var (ExitCode, Output) = RunTool($"-D \"{fx.Dict("Dict7.txt")}\" -F \"{fx.Archive("Rar5Split.part1.rar")}\"");

        Assert.Equal(0, ExitCode);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, Output);
    }

    // ---------- 工具方法 ----------

    [Fact]
    public void BareLaunchPromptsForPathsInteractively()
    {
        // 无任何参数启动：应进入 CLI 交互引导（旧行为恢复），
        // 通过 stdin 依次喂入密码本与压缩包路径后应正常完成测试。
        // 带部分参数启动则仍是纯 CLI 语义（EmptyArchivePathFails 已锁定 exit 1）
        var (ExitCode, Output) = RunToolWithStdin(fx.Dict("DictOK.txt"), fx.Archive("Secret.7z"));

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
    }

    /// <summary>
    /// 交互引导中一次拖入多个字典时，控制台收到的是一行内空格分隔的路径
    ///（含空格的路径才带引号）。回归：早期解析把整行当成一个路径，
    /// 于是既找不到文件、又永远进不了下一步。
    /// </summary>
    [Fact]
    public void InteractiveInputAcceptsMultipleDictionariesOnOneLine()
    {
        string dictionaries = $"{fx.Dict("Dict7.txt")} {fx.Dict("DictOK.txt")}";

        var (ExitCode, Output) = RunToolWithStdin(dictionaries, fx.Archive("Secret.7z"));

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
    }

    /// <summary>
    /// 强制走内嵌 7z.dll（跳过本机已安装的 7-Zip），验证「没装 7-Zip 也能用」这条链路。
    /// <para>
    /// 判据全部语言无关：exit 0 + 命中 ASCII 密码，说明解压出来的 dll 真的能加载并破解；
    /// 若提取失败，程序会走「7z.dll not found」分支 exit 1，此用例立刻红。
    /// </para>
    /// </summary>
    [Fact]
    public void EmbeddedSevenZipWorksWhenNoInstalledSevenZip()
    {
        // 先清掉缓存，确保这次真的重新从资源解压，而不是命中上次的残留
        if (Directory.Exists(EmbeddedSevenZip.CacheDirectory))
        {
            Directory.Delete(EmbeddedSevenZip.CacheDirectory, recursive: true);
        }

        var (ExitCode, Output) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\"",
            env: ("APTT_FORCE_EMBEDDED_7Z", "1"));

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);

        // 落地结果必须与内嵌资源同尺寸（证明写出来的是完整 dll 而不是半截文件）
        using var embedded = typeof(EmbeddedSevenZip).Assembly
            .GetManifestResourceStream(EmbeddedSevenZip.DllResourceName);
        Assert.NotNull(embedded);

        string extracted = Path.Combine(EmbeddedSevenZip.CacheDirectory, "7z.dll");
        Assert.True(File.Exists(extracted), $"内嵌 7z.dll 未落地：{extracted}");
        Assert.Equal(embedded!.Length, new FileInfo(extracted).Length);

        // 许可证必须与 dll 一起落地（7-Zip 是 LGPL）
        Assert.True(File.Exists(Path.Combine(EmbeddedSevenZip.CacheDirectory, "7z-License.txt")));
    }

    /// <summary>
    /// 显式 -lib 指向不存在的文件时必须直接报错，**不能**静默改用内嵌版——
    /// 否则用户的配置错误被掩盖，问题在别处才暴露。
    /// </summary>
    [Fact]
    public void MissingExplicitLibFailsInsteadOfFallingBackToEmbedded()
    {
        string missing = Path.Combine(Path.GetTempPath(), "definitely-missing-" + Guid.NewGuid().ToString("N") + ".dll");

        var (ExitCode, Output) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -lib \"{missing}\"",
            env: ("APTT_FORCE_EMBEDDED_7Z", "1"));

        Assert.NotEqual(0, ExitCode);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, Output);
    }

    /// <summary>
    /// 迭代 01：一次处理多个字典与文件夹内多个压缩包。
    /// 判据与界面语言无关：exit 0，且每个包的结果面板各出现一次正确密码。
    /// </summary>
    [Fact]
    public void ProcessesMultipleArchivesInFolderWithMultipleDictionaries()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ApttBatch{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "nested"));
            File.Copy(fx.Archive("Secret.7z"), Path.Combine(dir, "a.7z"));
            File.Copy(fx.Archive("SecretZip.zip"), Path.Combine(dir, "nested", "b.zip"));

            var (ExitCode, Output) = RunTool(
                $"-D \"{fx.Dict("Dict7.txt")}\" -D \"{fx.Dict("DictOK.txt")}\" -F \"{dir}\"");

            Assert.Equal(0, ExitCode);
            Assert.True(
                Output.Split(TestDataFixture.CorrectPassword).Length - 1 >= 2,
                "两个压缩包都应报告找到密码（每个包的结果面板各出现一次）");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException ex) { output.WriteLine($"清理失败（已忽略）：{ex.Message}"); }
            catch (UnauthorizedAccessException ex) { output.WriteLine($"清理失败（已忽略）：{ex.Message}"); }
        }
    }

    /// <summary>
    /// 只给分卷的后续卷（.002）：无法拼出完整流，展开后没有可处理压缩包 → exit 1。
    /// </summary>
    [Fact]
    public void ExplicitNonFirstVolumeIsSkippedAndBatchFails()
    {
        string second = fx.Archive("SecretSplit.7z.002");
        if (!File.Exists(second))
        {
            output.WriteLine("跳过：样本未生成 SecretSplit.7z.002");
            return;
        }

        var (ExitCode, Output) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{second}\"");

        Assert.Equal(1, ExitCode);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, Output);
    }

    /// <summary>
    /// 空归档（0 条目、未加密）必须报"未加密"，绝不能把字典里第一个密码当成正确密码。
    /// 旧实现把 fileCount == 0 一律当作 header 加密（而空包本来就能打开），
    /// TestPassword 的 header 分支于是对任何密码都返回 true —— 已实测复现并修复。
    /// </summary>
    [Fact]
    public void EmptyArchiveIsReportedAsNotEncrypted()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ApttEmpty{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        try
        {
            string archive = Path.Combine(dir, "empty.zip");
            // 22 字节的空 ZIP：只有 EOCD（PK\x05\x06），条目数为 0
            File.WriteAllBytes(
                archive,
                [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);

            var (ExitCode, Output) = RunTool($"-D \"{fx.Dict("DictOK.txt")}\" -F \"{archive}\"");

            Assert.Equal(0, ExitCode);
            Assert.DoesNotContain(TestDataFixture.CorrectPassword, Output);

            // 文案从五套资源枚举，避免只在中文界面下命中（控制台会按宽度换行，比较前去掉空白）
            string compactOutput = string.Concat(
                StripAnsi(Output).Where(character => !char.IsWhiteSpace(character)));
            string[] cultures = ["en", "zh-CN", "ja", "fr", "ru"];
            bool matched = cultures.Any(culture => compactOutput.Contains(
                string.Concat(string.Format(
                        EmbeddedResourceManager.GetString("ArchiveNotEncrypted", new CultureInfo(culture))!,
                        archive)
                    .Where(character => !char.IsWhiteSpace(character))),
                StringComparison.Ordinal));

            Assert.True(matched, "空归档应提示未加密；实际输出：\n" + compactOutput);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException ex) { output.WriteLine($"清理失败（已忽略）：{ex.Message}"); }
            catch (UnauthorizedAccessException ex) { output.WriteLine($"清理失败（已忽略）：{ex.Message}"); }
        }
    }

    /// <summary>
    /// GPU 路径依赖程序目录下的 hashcat 与 7z2hashcat；CI 没有这些工具时跳过。
    /// 本地验证时把 hashcat 发行包与 7z2hashcat64-2.0.exe 放到主程序输出目录即可。
    /// <para>
    /// 只判断两个 exe 是否存在**不够**：发行包解压不完整（缺 modules\、OpenCL\）时
    /// exe 在、但 hashcat 根本跑不起来，用例会一路走到 GPU 断言然后失败（本机实测踩过）。
    /// 这里按主程序自己的探测口径跑一次 hashcat -I：退出码为 0 且列出 GPU 设备才算可用。
    /// </para>
    /// xUnit 2 没有动态 skip，两个 GPU 用例只能靠开头 return 跳过（原因写进测试输出）。
    /// </summary>
    private bool GpuToolsPresent()
    {
        if (gpuReady is { } known)
        {
            return known;
        }

        string directory = Path.GetDirectoryName(TestPaths.MainExePath)!;
        string hashcat = Path.Combine(directory, "hashcat.exe");

        bool present = File.Exists(hashcat)
            && File.Exists(Path.Combine(directory, "7z2hashcat64-2.0.exe"));

        // 短路求值时 reason 也必须先有值
        string reason = "主程序目录未放置 hashcat / 7z2hashcat";
        bool ready = present && HashcatListsGpuDevice(hashcat, directory, out reason);
        if (!ready)
        {
            output.WriteLine($"跳过：{reason}");
        }

        gpuReady = ready;
        return ready;
    }

    /// <summary>跑一次 hashcat -I，确认它真能启动并识别到 GPU 设备</summary>
    private static bool HashcatListsGpuDevice(string hashcatPath, string workingDirectory, out string reason)
    {
        try
        {
            var startInfo = new ProcessStartInfo(hashcatPath, "-I")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                // hashcat 依赖自身目录下的 OpenCL\、modules\、hashcat.hcstat2
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                reason = "无法启动 hashcat.exe";
                return false;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(120_000))
            {
                process.Kill(entireProcessTree: true);
                reason = "hashcat -I 超过 120 秒未返回";
                return false;
            }

            string text = StripAnsi(stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult());

            if (process.ExitCode != 0)
            {
                reason = $"hashcat -I 退出码 {process.ExitCode}（发行包不完整时会这样）";
                return false;
            }

            if (!Regex.IsMatch(text, @"Type\s*\.*\s*GPU"))
            {
                reason = "hashcat 可用但没有列出 GPU 设备";
                return false;
            }

            reason = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            reason = $"hashcat 探测失败：{ex.Message}";
            return false;
        }
    }

    [Fact]
    public void GpuAcceleratesHeaderEncrypted7zWhenToolsArePresent()
    {
        if (!GpuToolsPresent())
        {
            output.WriteLine("跳过：主程序目录未放置 hashcat / 7z2hashcat");
            return;
        }

        var (ExitCode, Output) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("SecretHeader.7z")}\"",
            env: ("APTT_GPU_MIN", "0"));

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
        Assert.Contains("GPU ·", Output);
    }

    [Fact]
    public void GpuAcceleratesAesZipWhenToolsArePresent()
    {
        if (!GpuToolsPresent())
        {
            output.WriteLine("跳过：主程序目录未放置 hashcat");
            return;
        }

        var (ExitCode, Output) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("SecretZipAes.zip")}\"",
            env: ("APTT_GPU_MIN", "0"));

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
        Assert.Contains("GPU ·", Output);
    }

    /// <summary>
    /// 掩码整条交给 hashcat <c>-a 3</c>：候选由 GPU 内部生成，不经过 stdin。
    /// 掩码按字面拼出测试密码，只让数字位变化，键空间 1000 条，几秒内跑完。
    /// </summary>
    [Fact]
    public void GpuGeneratesMaskCandidatesWhenToolsArePresent()
    {
        if (!GpuToolsPresent())
        {
            output.WriteLine("跳过：主程序目录未放置 hashcat / 7z2hashcat");
            return;
        }

        var (ExitCode, Output) = RunTool(
            $"-Mask \"Correct?d?d?d?1\" -Charset1 \"!\" -NoFallback -F \"{fx.Archive("SecretHeader.7z")}\"",
            env: ("APTT_GPU_MIN", "0"));

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
        Assert.Contains("GPU ·", Output);
    }

    /// <summary>没有 GPU 时同一条掩码仍要能靠 CPU 展开命中（GPU 分支不是唯一路径）</summary>
    [Fact]
    public void MaskStillWorksOnCpuWithoutGpu()
    {
        var (ExitCode, Output) = RunTool(
            $"-Mask \"Correct?d?d?d?1\" -Charset1 \"!\" -NoFallback -NoGpu -F \"{fx.Archive("SecretHeader.7z")}\"");

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
    }

    /// <summary>
    /// 字典低于 GPU 阈值时必须说明原因，而不是静默显示 CPU（用户会误以为 GPU 功能坏了）。
    /// 文案从五套资源枚举，避免只在中文界面下命中。
    /// </summary>
    [Fact]
    public void BelowThresholdDictionaryExplainsCpuFallback()
    {
        int dictionaryLines = File.ReadLines(fx.Dict("BigDictionary.txt")).Count();
        const int threshold = 1_000_000;

        var (ExitCode, Output) = RunTool(
            $"-D \"{fx.Dict("BigDictionary.txt")}\" -F \"{fx.Archive("SecretHeader.7z")}\"",
            env: ("APTT_GPU_MIN", threshold.ToString(CultureInfo.InvariantCulture)));

        Assert.Equal(0, ExitCode);

        string[] cultures = ["en", "zh-CN", "ja", "fr", "ru"];
        string[] expected = cultures
            .Select(culture => string.Format(
                EmbeddedResourceManager.GetString("GpuBelowThreshold", new CultureInfo(culture))!,
                dictionaryLines,
                threshold))
            .ToArray();
        // 控制台会在空格处换行，比较前去掉全部空白，避免宽度相关的假失败
        // string compactOutput = string.Concat(Output.Where(character => !char.IsWhiteSpace(character)));
        // 控制台会在空格处换行，且带 ANSI 颜色码；
        // 先剥离 ANSI，再去空白，避免宽度和着色导致的假失败
        string compactOutput = string.Concat(
            StripAnsi(Output).Where(character => !char.IsWhiteSpace(character)));
        bool matched = expected.Any(message => compactOutput.Contains(
            string.Concat(message.Where(c => !char.IsWhiteSpace(c))),
            StringComparison.Ordinal));

        Assert.True(matched,
            $"compactOutput 长度={compactOutput.Length}，前 600 字符：\n" +
            compactOutput.Substring(0, Math.Min(600, compactOutput.Length)));
    }

    [Fact]
    public void NoGpuFlagFallsBackToCpu()
    {
        var (ExitCode, Output) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("SecretHeader.7z")}\" -NoGpu",
            env: ("APTT_GPU_MIN", "0"));

        Assert.Equal(0, ExitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, Output);
        Assert.DoesNotContain("GPU ·", Output);
    }

    // ── P1：结构化账本（-Json）、退出码（-StrictExitCodes）、自检（-Check）──

    [Fact]
    public void JsonLedgerRecordsFoundOutcome()
    {
        string ledger = Path.Combine(Path.GetTempPath(), $"aptt-ledger-{Guid.NewGuid():N}.json");
        try
        {
            var (ExitCode, _) = RunTool(
                $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -Json \"{ledger}\"");

            Assert.Equal(0, ExitCode);
            Assert.True(File.Exists(ledger), "未生成账本文件");

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(ledger));
            JsonElement root = document.RootElement;
            Assert.Equal(1, root.GetProperty("targets").GetArrayLength());
            Assert.Equal(1, root.GetProperty("counts").GetProperty("found").GetInt32());

            JsonElement target = root.GetProperty("targets")[0];
            Assert.Equal("found", target.GetProperty("status").GetString());
            Assert.Equal(TestDataFixture.CorrectPassword, target.GetProperty("password").GetString());
            Assert.Equal("7z", target.GetProperty("probe").GetProperty("format").GetString());
            Assert.True(target.GetProperty("probe").GetProperty("encrypted").GetBoolean());
        }
        finally
        {
            try { File.Delete(ledger); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public void JsonWithoutPathFailsFast()
    {
        var (ExitCode, _) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -Json");

        Assert.Equal(1, ExitCode);
    }

    /// <summary>默认语义（未找到=0）不变；-StrictExitCodes 才区分 0 / 2</summary>
    [Theory]
    [InlineData("Dict7.txt", false, 0)]
    [InlineData("Dict7.txt", true, 2)]
    [InlineData("DictOK.txt", true, 0)]
    public void StrictExitCodesDifferentiatesNotFound(string dictionary, bool strict, int expected)
    {
        string extra = strict ? " -StrictExitCodes" : string.Empty;
        var (ExitCode, _) = RunTool(
            $"-D \"{fx.Dict(dictionary)}\" -F \"{fx.Archive("Secret.7z")}\"{extra}");

        Assert.Equal(expected, ExitCode);
    }

    [Fact]
    public void StrictExitCodesReportsRunErrorAsThree()
    {
        var (ExitCode, _) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("NotAnArchive.exe")}\" -StrictExitCodes");

        Assert.Equal(3, ExitCode);
    }

    /// <summary>-Check 不需要任何输入即可完成，并在主屏输出 [check] 行</summary>
    [Fact]
    public void CheckReportsEnvironmentWithoutInputs()
    {
        var (ExitCode, Output) = RunTool("-Check", timeoutMs: 300_000);

        Assert.Equal(0, ExitCode);
        int checkLines = Output.Split('\n').Count(line => line.Contains("[check]", StringComparison.Ordinal));
        Assert.True(checkLines >= 3, $"自检输出行不足（{checkLines}）：\n{Output}");
        Assert.Contains(Program.VersionText, Output);
    }

    /// <summary>无参数启动主程序并经 stdin 依次喳入引导答案，返回退出码与全量输出</summary>
    private (int ExitCode, string Output) RunToolWithStdin(params string[] lines)
    {
        Assert.True(File.Exists(TestPaths.MainExePath), $"主程序不存在：{TestPaths.MainExePath}");

        var startInfo = new ProcessStartInfo(TestPaths.MainExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动主程序（无参数交互模式）");

        foreach (var line in lines)
        {
            process.StandardInput.WriteLine(line);
        }

        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("无参数交互模式执行超时");
        }

        var outputText = stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult();

        output.WriteLine("exit: " + process.ExitCode);
        output.WriteLine("stdout: " + outputText);

        return (process.ExitCode, outputText);
    }

    // 实现集中在 TestProcessRunner（端到端与专项集成用例共用）；这里保留同名薄封装，
    // 免得十几处调用点跟着改签名
    private (int ExitCode, string Output) RunTool(string arguments, int timeoutMs = 120_000, params (string Key, string Value)[] env)
        => TestProcessRunner.RunTool(arguments, output, timeoutMs, env);
}
