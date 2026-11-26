namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// MultiVolumeInStream 的读取语义。它是喂给 7-Zip 的 ISequentialInStream 实现，
/// 契约只有两条：任何 size 的 Read 都必须在有限时间内返回；EOF 必须回写 processedSize = 0。
/// 曾经在"请求大于剩余字节"时原地打转（_position 不前进却 continue），这里把这个回归钉住：
/// 每次读取都放到独立线程并带看门狗，一旦死循环就是断言失败而不是测试进程挂死。
/// </summary>
public sealed class MultiVolumeStreamTests : IDisposable
{
    private const int VolumeSize = 10;
    private const int VolumeCount = 2;
    private const int TotalSize = VolumeSize * VolumeCount;

    private readonly string _dir;

    public MultiVolumeStreamTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"ApttVolume{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // 句柄仍未释放时忽略：临时目录由系统清理
        }
    }

    /// <summary>造一个 VolumeCount 卷、每卷 VolumeSize 字节的连续流，字节值 = 全局偏移</summary>
    private MultiVolumeInStream CreateStream()
    {
        var paths = new List<string>(VolumeCount);
        for (int volume = 0; volume < VolumeCount; volume++)
        {
            string path = Path.Combine(_dir, $"a.7z.{volume + 1:D3}");
            var content = new byte[VolumeSize];
            for (int offset = 0; offset < VolumeSize; offset++)
            {
                content[offset] = (byte)(volume * VolumeSize + offset);
            }

            File.WriteAllBytes(path, content);
            paths.Add(path);
        }

        return new MultiVolumeInStream(paths);
    }

    [Fact]
    public void ReadAcrossVolumesReturnsContiguousData()
    {
        using var stream = CreateStream();

        var result = ReadOnce(stream, TotalSize - 3);

        Assert.Equal(0, result.Hr);
        Assert.Equal(TotalSize - 3, (int)result.Processed);
        AssertContiguous(result.Buffer.AsSpan(0, (int)result.Processed), 0);
    }

    /// <summary>
    /// 请求长度远超流总长：必须读到 EOF 就停下。
    /// 回归点：旧实现在最后一卷末尾原地死循环（探针实测永不返回）。
    /// </summary>
    [Fact]
    public void ReadLargerThanStreamStopsAtEndOfStream()
    {
        using var stream = CreateStream();

        var result = ReadOnce(stream, 4096);

        Assert.Equal(0, result.Hr);
        Assert.Equal(TotalSize, (int)result.Processed);
        AssertContiguous(result.Buffer.AsSpan(0, (int)result.Processed), 0);
    }

    /// <summary>EOF 之后再读：必须立刻返回 0 字节，而不是挂住或重复吐数据</summary>
    [Fact]
    public void ReadAfterEndOfStreamReturnsZero()
    {
        using var stream = CreateStream();

        var first = ReadOnce(stream, TotalSize);
        Assert.Equal(TotalSize, (int)first.Processed);

        var second = ReadOnce(stream, 4096);
        Assert.Equal(0, second.Hr);
        Assert.Equal(0, (int)second.Processed);
    }

    /// <summary>正好落在卷边界：Seek 到第二卷起点后读取，数据不能跨卷错位</summary>
    [Fact]
    public void ReadFromVolumeBoundaryReturnsSecondVolumeData()
    {
        using var stream = CreateStream();

        long position = SeekTo(stream, VolumeSize);
        Assert.Equal((long)VolumeSize, position);

        var result = ReadOnce(stream, VolumeSize);

        Assert.Equal(VolumeSize, (int)result.Processed);
        AssertContiguous(result.Buffer.AsSpan(0, (int)result.Processed), VolumeSize);
    }

    [Fact]
    public void SeekBeyondEndClampsToStreamLength()
    {
        using var stream = CreateStream();

        Assert.Equal((long)TotalSize, SeekTo(stream, TotalSize + 100));
    }

    private static long SeekTo(MultiVolumeInStream stream, long offset)
    {
        int hr;
        ulong newPosition = 0;

        unsafe
        {
            // STREAM_SEEK_SET = 0（与 .NET SeekOrigin.Begin 数值一致）
            hr = stream.Seek(offset, 0, &newPosition);
        }

        Assert.Equal(0, hr);
        return (long)newPosition;
    }

    private static (int Hr, uint Processed, byte[] Buffer) ReadOnce(MultiVolumeInStream stream, int requestSize)
    {
        var buffer = new byte[requestSize];
        int hr = -1;
        uint processed = 0;
        Exception? failure = null;
        var finished = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            try
            {
                uint written = 0;

                unsafe
                {
                    fixed (byte* data = buffer)
                    {
                        hr = stream.Read(data, (uint)requestSize, &written);
                    }
                }

                processed = written;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                finished.Set();
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();

        // 正常读取是微秒级；5 秒还没回来就说明又死循环了（后台线程不会拖住测试进程退出）
        bool returned = finished.Wait(TimeSpan.FromSeconds(5));
        if (!returned)
        {
            Assert.Fail("MultiVolumeInStream.Read 在 5 秒内没有返回（疑似 EOF 死循环）");
        }

        if (failure is not null)
        {
            throw failure;
        }

        return (hr, processed, buffer);
    }

    /// <summary>校验缓冲区内容等于"从 startOffset 起的连续字节值"</summary>
    private static void AssertContiguous(ReadOnlySpan<byte> data, int startOffset)
    {
        for (int i = 0; i < data.Length; i++)
        {
            Assert.Equal((byte)(startOffset + i), data[i]);
        }
    }
}
