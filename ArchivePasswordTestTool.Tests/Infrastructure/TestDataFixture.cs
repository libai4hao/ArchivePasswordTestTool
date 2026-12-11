using System.Diagnostics;

namespace ArchivePasswordTestTool.Tests.Infrastructure;

/// <summary>
/// 测试样本夹具：确保 TestData 下存在完整样本集合（幂等，缺失才生成）。
/// 生产动作依赖本机工具：7-Zip CLI 必需；RAR 系样本由 <see cref="Rar5ArchiveWriter"/> 纯托管合成，
/// 不需要 WinRAR（闭源付费且托管 CI 镜像里没有），RAR 用例在 CI 上也真跑。
/// 生成参数与本次重构实测时使用的完全一致，密码统一为 Correct123!。
/// </summary>
public sealed class TestDataFixture
{
    public const string CorrectPassword = "Correct123!";

    /// <summary>生成样本的进程内互斥：多个测试类并行构造夹具时，同一批 7z 只让一批真正执行</summary>
    private static readonly object Gate = new();

    /// <summary>7-Zip CLI 路径（必需）</summary>
    public string SevenZipExe { get; }

    public string TestDataDir { get; }

    public string Archive(string name) => Path.Combine(TestDataDir, name);

    public string Dict(string name) => Path.Combine(TestDataDir, name);

    public TestDataFixture()
    {
        // 同一进程里可能有多个测试类各自 new 一个夹具（未加入 TestDataCollection 的类就是如此），
        // 它们会并行跑 7z 生成同一批样本：后到的那个撞上「文件已存在」直接 exit=2，CI 全红。
        // 生成动作串行化，配合各 Create*IfMissing 的存在判断，同一批样本只生成一次。
        //
        // 注意：RAR 样本是**每次构造都覆盖重写**的（见 CreateRarFixtureFiles）。因此任何
        // 自己 new 夹具的测试类都必须加入 TestDataCollection —— 否则它的构造会与集合内的
        // 读样本用例并行，读者可能拷到刚被截断/删除的分卷（本地已稳定复现）。
        lock (Gate)
        {
            // 查找顺序：环境变量 → 仓库内解包的完整版（本地/离线验证用）→ 系统安装
            SevenZipExe = FindFirstExisting(
                Environment.GetEnvironmentVariable("APTT_SEVEN_ZIP_EXE"),
                Path.Combine(TestPaths.RepoRoot, "tools", "7zip", "full", "7z.exe"),
                @"C:\Program Files\7-Zip\7z.exe",
                @"C:\Program Files (x86)\7-Zip\7z.exe")
                ?? throw new InvalidOperationException(
                    "生成测试样本需要 7z.exe：请安装 7-Zip，或用 APTT_SEVEN_ZIP_EXE 指定路径");

            TestDataDir = TestPaths.TestDataDir;
            Directory.CreateDirectory(TestDataDir);

            CreatePayloadIfMissing();
            CreateDictionariesIfMissing();
            CreateSevenZipFixtures();
            CreateNonArchiveExeIfMissing();
            CreateRarFixtureFiles();
        }
    }

    // ---------- 载荷与字典 ----------

    private string PayloadPath => Archive("Payload.bin");

    private void CreatePayloadIfMissing()
    {
        if (File.Exists(PayloadPath))
        {
            return;
        }

        var bytes = new byte[51200];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(PayloadPath, bytes);
    }

    /// <summary>8 行字典：7 行错误密码 + 1 行正确密码（正确密码在末尾，覆盖全量扫描路径）</summary>
    private static readonly string[] FullDictionaryLines =
    [
        "wrong1", "wrong2", "abc", "123456", "password", "qwerty", "wrong3", CorrectPassword
    ];

    /// <summary>7 行错误密码（负例字典）</summary>
    private static readonly string[] WrongOnlyDictionaryLines =
    [
        "wrong1", "wrong2", "abc", "123456", "password", "qwerty", "wrong3"
    ];

    private void CreateDictionariesIfMissing()
    {
        WriteLinesIfMissing("PasswordDictionary.txt", FullDictionaryLines);
        WriteLinesIfMissing("DictOK.txt", [CorrectPassword]);
        WriteLinesIfMissing("Dict7.txt", WrongOnlyDictionaryLines);
        WriteBigDictionaryIfMissing();
    }

    /// <summary>
    /// 2100 行大字典（2099 错误 + 末尾正确密码）：
    /// 让"全表扫描 + 并发取词"路径在端到端层面真的跑起来（旧实现按 2048 行分批 refill，
    /// 现在改为整表 + 游标，这个规模仍然覆盖"跨越一个页/一次容量增长"的场景）
    /// </summary>
    private void WriteBigDictionaryIfMissing()
    {
        if (File.Exists(Dict("BigDictionary.txt")))
        {
            return;
        }

        var lines = new List<string>(2100)
        {
            Capacity = 2100
        };

        for (int i = 1; i <= 2099; i++)
        {
            lines.Add($"WrongPassword{i}");
        }

        lines.Add(CorrectPassword);
        File.WriteAllLines(Dict("BigDictionary.txt"), lines);
    }

    private void WriteLinesIfMissing(string name, string[] lines)
    {
        string path = Dict(name);
        if (!File.Exists(path))
        {
            File.WriteAllLines(path, lines);
        }
    }

    // ---------- 7-Zip 系样本 ----------

    private void CreateSevenZipFixtures()
    {
        string payload = PayloadPath;
        string dir = TestDataDir;

        // 单文件（标准加密 / header 加密）
        CreateIfMissing("Secret.7z",
            p => RunSevenZip($"a -y \"{p}\" \"{payload}\" -p{CorrectPassword}"));
        CreateIfMissing("SecretZip.zip",
            p => RunSevenZip($"a -y \"{p}\" \"{payload}\" -p{CorrectPassword}"));
        CreateIfMissing("SecretZipAes.zip",
            p => RunSevenZip($"a -y -tzip -mem=AES256 \"{p}\" \"{payload}\" -p{CorrectPassword}"));
        CreateIfMissing("SecretHeader.7z",
            p => RunSevenZip($"a -y -mhe=on \"{p}\" \"{payload}\" -p{CorrectPassword}"));

        // 分卷（标准加密 / header 加密 / zip）。
        // 注意：7z -v 的目标名不能带分卷序号后缀，否则报"尚未实现"，传入基名由工具自动生成 .001..N
        CreateIfMissing("SecretSplit.7z.001",
            p => RunSevenZip($"a -y \"{StripVolumeSuffix(p)}\" \"{payload}\" -p{CorrectPassword} -v8k"));
        CreateIfMissing("SecretSplitHeader.7z.001",
            p => RunSevenZip($"a -y -mhe=on \"{StripVolumeSuffix(p)}\" \"{payload}\" -p{CorrectPassword} -v8k"));
        CreateIfMissing("SecretSplitZip.zip.001",
            p => RunSevenZip($"a -y \"{StripVolumeSuffix(p)}\" \"{payload}\" -p{CorrectPassword} -v8k"));

        // SFX 自解压（标准加密 / header 加密）
        CreateSfxIfMissing("SecretSfx.exe", headerEncrypted: false);
        CreateSfxIfMissing("SecretSfxHeader.exe", headerEncrypted: true);

        // 多文件（证据：7z 对多文件默认把归档头 LZMA 压缩，单文件才是明文头——见「在线共享防伪」）
        CreateMultiFileFixtures();
    }

    /// <summary>
    /// 多文件 7z 样本：默认（固实 + 编码头）/ <c>-ms=off</c> 非固实 / <c>-mhc=off</c> 明文头 / <c>-mhe=on</c> 密文头。
    /// <para>
    /// 放在子目录里，避免被按扩展名扫描 <see cref="TestDataDir"/> 的用例捡到。
    /// </para>
    /// </summary>
    private void CreateMultiFileFixtures()
    {
        string source = Path.Combine(TestDataDir, "MultiPayload");
        _ = Directory.CreateDirectory(source);

        string[] names = ["alpha.bin", "beta.bin", "gamma.bin"];
        for (int i = 0; i < names.Length; i++)
        {
            string file = Path.Combine(source, names[i]);
            if (File.Exists(file))
            {
                continue;
            }

            // 内容各异且不可压缩（随机），保证固实与非固实都真的分块
            byte[] bytes = new byte[8 * 1024 + i * 512];
            Random.Shared.NextBytes(bytes);
            File.WriteAllBytes(file, bytes);
        }

        string inputs = string.Join(" ", names.Select(n => $"\"{Path.Combine(source, n)}\""));

        CreateIfMissing("MultiSolid.7z",
            p => RunSevenZip($"a -y \"{p}\" {inputs} -p{CorrectPassword}"));
        CreateIfMissing("MultiNonSolid.7z",
            p => RunSevenZip($"a -y -ms=off \"{p}\" {inputs} -p{CorrectPassword}"));
        CreateIfMissing("MultiPlain.7z",
            p => RunSevenZip($"a -y -mhc=off \"{p}\" {inputs} -p{CorrectPassword}"));
        CreateIfMissing("MultiHeader.7z",
            p => RunSevenZip($"a -y -mhe=on \"{p}\" {inputs} -p{CorrectPassword}"));
    }

    /// <summary>
    /// 生成 SFX 样本。完整版 7-Zip 用 <c>-sfx</c>；精简版 7za（无 7z.sfx 模块）下
    /// 退化为「PE stub + 7z 数据」合成——被测程序只按签名定位压缩数据、不执行 stub，
    /// 因此两条路径覆盖的是同一个检测/打开逻辑。
    /// </summary>
    private void CreateSfxIfMissing(string name, bool headerEncrypted)
    {
        string path = Archive(name);
        if (File.Exists(path))
        {
            return;
        }

        try
        {
            string module = headerEncrypted ? "-sfx -mhe=on" : "-sfx";
            RunSevenZip($"a -y {module} \"{path}\" \"{PayloadPath}\" -p{CorrectPassword}");
        }
        catch (InvalidOperationException)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            string raw = path + ".7z";
            try
            {
                string module = headerEncrypted ? "-mhe=on" : string.Empty;
                RunSevenZip($"a -y {module} \"{raw}\" \"{PayloadPath}\" -p{CorrectPassword}");
                WriteSfxStub(path, raw);
            }
            finally
            {
                if (File.Exists(raw))
                {
                    File.Delete(raw);
                }
            }
        }
    }

    private static void WriteSfxStub(string target, string archivePath)
    {
        string notepad = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");

        // 任意 PE 都能作 stub；找不到 notepad 时用一个最小 MZ 头（检测只要求 MZ 起点）
        byte[] stub = File.Exists(notepad)
            ? File.ReadAllBytes(notepad)
            : [0x4D, 0x5A, 0, 0, 0, 0, 0, 0];

        using var output = File.Create(target);
        output.Write(stub);
        using var archive = File.OpenRead(archivePath);
        archive.CopyTo(output);
    }

    private void CreateNonArchiveExeIfMissing()
    {
        string path = Archive("NotAnArchive.exe");
        if (File.Exists(path))
        {
            return;
        }

        string notepad = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");
        if (File.Exists(notepad))
        {
            File.Copy(notepad, path);
        }
        else
        {
            // 兜底：合成一个不含压缩包签名的最小 MZ 文件
            var mz = new byte[65536];
            mz[0] = (byte)'M';
            mz[1] = (byte)'Z';
            File.WriteAllBytes(path, mz);
        }
    }

    // ---------- RAR 系样本（纯托管合成，不依赖 WinRAR） ----------

    /// <summary>
    /// RAR5 样本的盐与 IV：全部写死，保证生成的字节每次都一样（可以断言体积与偏移）。
    /// 每个样本各用一组，避免不同样本共享密钥材料。
    /// </summary>
    private static readonly byte[] SingleDataSalt =
        [0x6B, 0x24, 0x80, 0x07, 0xF1, 0xE7, 0x71, 0x3F, 0x3D, 0xCE, 0xBE, 0x8B, 0xFE, 0xD4, 0x52, 0x49];

    private static readonly byte[] SingleDataIv =
        [0xA4, 0x2D, 0x69, 0x89, 0xE2, 0x76, 0x92, 0xBC, 0xAF, 0x9B, 0x94, 0xCA, 0xA1, 0xE4, 0xA1, 0x34];

    private static readonly byte[] SplitDataSalt =
        [0x7D, 0xEC, 0xF2, 0xEA, 0xE9, 0x92, 0xE1, 0x3F, 0xFE, 0x2A, 0xA1, 0xB0, 0xE2, 0x00, 0x6D, 0xF8];

    private static readonly byte[] SplitDataIv =
        [0xDA, 0x33, 0x5D, 0x21, 0x3D, 0x0A, 0xBD, 0x7E, 0xF1, 0xA7, 0x44, 0x3F, 0x57, 0xE4, 0x40, 0x99];

    private static readonly byte[] HeaderSplitDataSalt =
        [0x15, 0x8F, 0x97, 0x5A, 0x02, 0x1B, 0x3C, 0xFC, 0x9D, 0x01, 0x04, 0x80, 0x90, 0x03, 0x20, 0x1F];

    private static readonly byte[] HeaderSplitDataIv =
        [0x43, 0x32, 0xAD, 0x80, 0x4D, 0x1A, 0x9E, 0x3B, 0xC7, 0x25, 0x08, 0x74, 0xB1, 0x6D, 0x03, 0xE9];

    private static readonly byte[] HeaderSalt =
        [0x53, 0xF9, 0xB2, 0x69, 0xD8, 0x43, 0xF5, 0x43, 0xB4, 0xF4, 0xD5, 0x4D, 0xF8, 0xCF, 0xFF, 0xD2];

    private void CreateRarFixtureFiles()
    {
        byte[] payload = File.ReadAllBytes(PayloadPath);
        const string entryName = "Payload.bin";

        // RAR 样本不用「存在即跳过」：合成一份只要几毫秒，而跳过会留下陈旧状态
        // （以前用 WinRAR -v8k 生成过 7 个分卷，残留的 partN 会让「为什么是 7 卷」这种问题查很久）。
        // 每次覆盖写入 + 清掉同类旧分卷，样本集合的内容就只由本方法决定。
        WriteRarFixture("Rar5Single.rar", new Rar5WriterOptions
        {
            EntryName = entryName,
            Plaintext = payload,
            Password = CorrectPassword,
            DataSalt = SingleDataSalt,
            DataIv = SingleDataIv,
        });

        WriteRarFixture("Rar5Split.part1.rar", new Rar5WriterOptions
        {
            EntryName = entryName,
            Plaintext = payload,
            Password = CorrectPassword,
            DataSalt = SplitDataSalt,
            DataIv = SplitDataIv,
            VolumeCount = 3,
        });

        WriteRarFixture("Rar5HeaderSplit.part1.rar", new Rar5WriterOptions
        {
            EntryName = entryName,
            Plaintext = payload,
            Password = CorrectPassword,
            DataSalt = HeaderSplitDataSalt,
            DataIv = HeaderSplitDataIv,
            EncryptHeaders = true,
            HeaderSalt = HeaderSalt,
            VolumeCount = 3,
        });

        // SFX 只需要 4 KB 的 MZ 桩：RAR5 允许最多 1 MB 的自解压前缀，7-Zip 靠扫描签名定位
        var stub = new byte[4096];
        stub[0] = (byte)'M';
        stub[1] = (byte)'Z';

        WriteRarFixture("RarSfx.exe", new Rar5WriterOptions
        {
            EntryName = entryName,
            Plaintext = payload,
            Password = CorrectPassword,
            DataSalt = SingleDataSalt,
            DataIv = SingleDataIv,
            SfxStub = stub,
        });
    }

    /// <summary>
    /// 写出一组 RAR 样本：先写到同目录的暂存名，再逐个替换成正式名，最后清掉不再需要的旧分卷。
    /// <para>
    /// 为什么不能直接写正式名：夹具每次构造都会重写 RAR 样本，而另一条并行集合里的读者
    /// 可能正好在拷这些文件——直接覆盖会让它拷到「已被截断、还没写完」的半成品。
    /// CI 上的表现是 <c>RarTruncationTests.JunkPrefixedCutTailIsDetected</c> 偶发
    /// <c>Applies=false</c>（格式探测在残缺样本上当然认不出 RAR）。暂存 + 替换让读者
    /// 只会看到旧的完整文件或新的完整文件。
    /// </para>
    /// </summary>
    private void WriteRarFixture(string name, Rar5WriterOptions options)
    {
        string path = Archive(name);
        string stem = Path.GetFileNameWithoutExtension(path);
        if (stem.EndsWith(".part1", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^".part1".Length];
        }

        // 暂存名加前缀，避免与正式名混淆；写完后逐个 Move（同卷内替换是原子的）
        string staging = Path.Combine(TestDataDir, "~" + Path.GetFileName(path));
        IReadOnlyList<string> staged = Rar5ArchiveWriter.Create(staging, options);

        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in staged)
        {
            string target = Path.Combine(TestDataDir, Path.GetFileName(file)["~".Length..]);
            File.Move(file, target, overwrite: true);
            written.Add(Path.GetFileName(target));
        }

        // 旧分卷（例如以前 7 卷、现在 3 卷）在替换完成后才清理，读者任何时刻都有完整一套
        foreach (string stale in Directory.EnumerateFiles(TestDataDir, $"{stem}.part*.rar"))
        {
            if (!written.Contains(Path.GetFileName(stale)))
            {
                File.Delete(stale);
            }
        }
    }

    // ---------- 工具方法 ----------

    private void CreateIfMissing(string name, Action<string> create)
    {
        string path = Archive(name);
        if (!File.Exists(path))
        {
            create(path);
        }
    }

    /// <summary>
    /// 剥离第一分卷的序号后缀（.001 → 去尾，.part1.rar → .rar），得到分卷工具要求的基名
    /// </summary>
    private static string StripVolumeSuffix(string firstVolumePath) =>
        firstVolumePath.EndsWith(".part1.rar", StringComparison.OrdinalIgnoreCase)
            ? firstVolumePath[..^".part1.rar".Length] + ".rar"
            : Path.ChangeExtension(firstVolumePath, null);

    private void RunSevenZip(string arguments) => RunTool(SevenZipExe, arguments);

    private static void RunTool(string exe, string arguments)
    {
        var startInfo = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"无法启动进程：{exe}");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"工具执行超时：{exe} {arguments}");
        }

        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"工具执行失败 exit={process.ExitCode}：{exe} {arguments}\n{stdout}\n{stderr}");
        }
    }

    private static string? FindFirstExisting(params string?[] paths) =>
        paths.FirstOrDefault(path => path is not null && File.Exists(path));
}
