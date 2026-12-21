using System.Diagnostics;
using System.Text;

namespace ProofServer.Tests;

/// <summary>RequestBodyReader：流式字节上限、空闲/总时长超时（不依赖网络，确定性）。</summary>
public sealed class RequestBodyReaderTests
{
    private sealed class CountingStream(byte[] data) : Stream
    {
        private int _position;

        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = Math.Min(buffer.Length, data.Length - _position);
            if (count <= 0)
            {
                return 0;
            }

            data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            BytesRead += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TrickleStream(int delayMs) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delayMs, cancellationToken);
            buffer.Span[0] = 1;
            return 1;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ReadsBodyWithinLimit()
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes("hello"));

        BodyReadResult result = await RequestBodyReader.ReadAsync(stream, 5, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));

        Assert.Equal(BodyReadStatus.Ok, result.Status);
        Assert.Equal("hello", Encoding.ASCII.GetString(result.Body!));
    }

    [Fact]
    public async Task SeekableStreamOverLimitIsRejectedWithoutReading()
    {
        using var stream = new MemoryStream(new byte[4096]);

        BodyReadResult result = await RequestBodyReader.ReadAsync(stream, 1024, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));

        Assert.Equal(BodyReadStatus.TooLarge, result.Status);
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public async Task NonSeekableStreamStopsReadingOnceOverLimit()
    {
        var source = new CountingStream(new byte[1024 * 1024]);

        BodyReadResult result = await RequestBodyReader.ReadAsync(source, 1024, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));

        Assert.Equal(BodyReadStatus.TooLarge, result.Status);
        // 只读了第一块（8 KiB）就发现超限，不会把 1 MiB 全部读进内存
        Assert.InRange(source.BytesRead, 1, RequestBodyReader.ChunkSize + 1024L);
    }

    [Fact]
    public async Task IdleSlowStreamTimesOut()
    {
        var watch = Stopwatch.StartNew();
        BodyReadResult result = await RequestBodyReader.ReadAsync(
            new TrickleStream(delayMs: 5000), 1024, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(5));
        watch.Stop();

        Assert.Equal(BodyReadStatus.TimedOut, result.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"空闲超时未及时生效：{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ContinuouslySlowStreamHitsTotalTimeout()
    {
        var watch = Stopwatch.StartNew();
        BodyReadResult result = await RequestBodyReader.ReadAsync(
            new TrickleStream(delayMs: 20), 1024 * 1024, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(200));
        watch.Stop();

        Assert.Equal(BodyReadStatus.TimedOut, result.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"总时长超时未及时生效：{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RequestBodyReader.ReadAsync(
            new TrickleStream(delayMs: 1000), 1024, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), cts.Token));
    }
}