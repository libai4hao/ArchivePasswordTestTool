using System.Text;
using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// RAR4 截断检测：块链里文件块后面还有一段 <c>PACK_SIZE</c> 字节的数据区，
/// 漏掉它就会把数据当块头，偏移立刻错位（真实档案上表现为「归档不完整」的误报）。
/// <para>
/// 样本用 <see cref="Rar4ArchiveWriter"/> 现场合成，不依赖 TestData 里有没有 RAR4 文件。
/// </para>
/// </summary>
public sealed class Rar4TruncationTests : IDisposable
{
    private static readonly byte[] Plaintext = Encoding.ASCII.GetBytes("RAR4 truncation sample payload");

    private readonly string directory = CreateTempDirectory();

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "aptt-rar4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception)
        {
            // 临时目录清理失败不影响断言
        }
    }

    private string CreateStored()
    {
        string path = Path.Combine(directory, "stored.rar");
        Rar4ArchiveWriter.CreateStoredEncrypted(
            path,
            "photo.jpg",
            Plaintext,
            "Correct123!",
            salt: [1, 2, 3, 4, 5, 6, 7, 8]);
        return path;
    }

    [Fact]
    public void CompleteRar4IsNotFlagged()
    {
        RarTruncation.Result result = RarTruncation.Inspect(CreateStored());

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated, $"offset={result.Offset}");
    }

    [Fact]
    public void CutTailIsDetected()
    {
        string path = CreateStored();
        var info = new FileInfo(path);
        using (var stream = info.Open(FileMode.Open, FileAccess.ReadWrite))
        {
            stream.SetLength(info.Length - 20);
        }

        RarTruncation.Result result = RarTruncation.Inspect(path);

        Assert.True(result.Applies);
        Assert.True(result.IsTruncated);
    }

    /// <summary>前置杂数据：块链从格式检测给出的起点走，完整包不能被算成残缺</summary>
    [Fact]
    public void JunkPrefixedCompleteRar4IsNotFlagged()
    {
        RarTruncation.Result result = RarTruncation.Inspect(WithLeadingJunk());

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated, $"offset={result.Offset}");
    }

    /// <summary>前置杂数据 + 尾部被切：文件块的数据区越过末尾仍要被抓到</summary>
    [Fact]
    public void JunkPrefixedCutTailIsDetected()
    {
        string path = WithLeadingJunk();
        var info = new FileInfo(path);
        using (var stream = info.Open(FileMode.Open, FileAccess.ReadWrite))
        {
            stream.SetLength(info.Length - 20);
        }

        RarTruncation.Result result = RarTruncation.Inspect(path);

        Assert.True(result.Applies);
        Assert.True(result.IsTruncated);
    }

    private string WithLeadingJunk()
    {
        string target = Path.Combine(directory, "junk-stored.rar");
        var junk = new byte[2048];
        new Random(19).NextBytes(junk);

        using var output = File.Create(target);
        output.Write(junk);
        using var input = File.OpenRead(CreateStored());
        input.CopyTo(output);

        return target;
    }

    /// <summary>头部加密的 RAR4：主头之后就是密文，块链走不了，只能判「不适用」</summary>
    [Fact]
    public void HeaderEncryptedRar4IsNotApplicable()
    {
        string path = Path.Combine(directory, "header.rar");
        Rar4ArchiveWriter.CreateHeaderEncrypted(path, "photo.jpg", Plaintext, "Correct123!", saltSeed: 7);

        RarTruncation.Result result = RarTruncation.Inspect(path);

        Assert.False(result.Applies);
    }
}
