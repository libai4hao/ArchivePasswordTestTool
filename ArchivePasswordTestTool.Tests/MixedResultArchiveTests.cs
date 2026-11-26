using System.Diagnostics;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// P2-3 回归保护：判「密码正确」的口径必须是每个条目都 kOK，而不是只看最后一次回调。
/// <para>
/// 场景：多条目、全部加密（触发全量测试而非单条目快速测试），但**前面的条目数据已损坏**。
/// 密码本身是对的，损坏的包不该被报成「找到密码」——旧实现只看最后一次
/// <c>SetOperationResult</c>，前条目报错、最后条目 OK 时会误判为正确。
/// </para>
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class MixedResultArchiveTests(TestDataFixture fx, ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttMixed{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // 样本残留不影响后续用例（目录名带随机后缀）
        }
    }

    /// <summary>
    /// 对照：同样构造的完好包必须能解出密码。
    /// 没有这条，损坏包用例可能因为「样本根本不是有效加密包」而恒绿。
    /// </summary>
    [Fact]
    public void IntactMultiEntryArchiveFindsPassword()
    {
        string archive = CreateEncryptedZip("Intact.zip");

        var (exitCode, text) = TestProcessRunner.RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{archive}\" -NoQuery", output);

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, text);
    }

    /// <summary>上一个条目损坏、最后条目正常时，正确密码也不得被报为「找到」</summary>
    [Fact]
    public void DamagedEarlierEntryIsNotReportedAsPasswordCorrect()
    {
        string archive = CreateEncryptedZip("Damaged.zip");
        CorruptFirstEntryData(archive);

        var (exitCode, text) = TestProcessRunner.RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{archive}\" -NoQuery", output);

        Assert.Equal(0, exitCode); // 未找到 = 0（单包失败才是 1）
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, text);
    }

    /// <summary>
    /// 用 7-Zip 现场造一个「两条目、全部加密、store」的 ZIP。
    /// <para>
    /// store（<c>-mx=0</c>）让每个条目的数据区大小确定、偏移可算，便于精确破坏；
    /// 全部加密才会走全量测试（只测单条目时，损坏的条目可能根本不在被测集合里）。
    /// </para>
    /// </summary>
    private string CreateEncryptedZip(string name)
    {
        Directory.CreateDirectory(_dir);
        string first = Path.Combine(_dir, "aaa-first.bin");
        string second = Path.Combine(_dir, "zzz-second.bin");
        File.WriteAllText(first, "first-entry-payload");
        File.WriteAllText(second, "second-entry-payload");

        string archive = Path.Combine(_dir, name);
        File.Delete(archive);

        var startInfo = new ProcessStartInfo(fx.SevenZipExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (string argument in new[]
                 {
                     "a", "-tzip", "-mx=0", "-mem=ZipCrypto",
                     "-p" + TestDataFixture.CorrectPassword,
                     archive, first, second, "-y",
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);

        string stdout = process!.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(
            process.ExitCode == 0,
            $"7z 创建样本失败（exit {process.ExitCode}）：\n{stdout}\n{stderr}");

        output.WriteLine($"样本：{archive}（{new FileInfo(archive).Length} 字节）");
        return archive;
    }

    /// <summary>
    /// 破坏第一个条目的数据区，但不动本地头与中央目录里的 CRC：
    /// 正确密码能解开，但内容校验不过，7-Zip 报 CRC/Data 错误。
    /// </summary>
    private static void CorruptFirstEntryData(string zipPath)
    {
        byte[] bytes = File.ReadAllBytes(zipPath);

        const int LocalHeaderSize = 30;
        int local = 0;
        while (local + 4 <= bytes.Length
               && !(bytes[local] == 0x50 && bytes[local + 1] == 0x4B
                    && bytes[local + 2] == 0x03 && bytes[local + 3] == 0x04))
        {
            local++;
        }

        Assert.True(local + LocalHeaderSize <= bytes.Length, "样本中没有 ZIP 本地头");

        int nameLength = BitConverter.ToUInt16(bytes, local + 26);
        int extraLength = BitConverter.ToUInt16(bytes, local + 28);
        uint compressedSize = BitConverter.ToUInt32(bytes, local + 18);
        Assert.True(compressedSize > 20, "首条目压缩长度异常（样本可能不是 store 模式）");

        int dataStart = local + LocalHeaderSize + nameLength + extraLength;

        // 前 12 字节是 ZipCrypto 加密头；破坏数据区中段，确保解密后内容不一致
        int target = dataStart + (int)(compressedSize / 2);
        Assert.True(target < bytes.Length, "破坏目标越界");
        bytes[target] ^= 0xFF;

        File.WriteAllBytes(zipPath, bytes);
    }
}
