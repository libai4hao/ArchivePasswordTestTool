namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 只读判读的重试语义。回归背景：2.6.11 的「重试」写在最外层，而内层
/// <c>catch (Exception) { return default; }</c> 先把瞬时异常吞成了「不适用」，
/// 外层永远接不到异常——CI 仍会偶发红。这里锁住「瞬时异常要能被重试」这件事。
/// </summary>
public sealed class TransientRetryTests
{
    [Fact]
    public void RetriesTransientFailureThenSucceeds()
    {
        int calls = 0;

        int value = TransientRetry.Run(() =>
        {
            calls++;
            return calls < 3 ? throw new IOException("file is locked") : 7;
        });

        Assert.Equal(7, value);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void GivesUpAfterAttemptsAndRethrows()
    {
        int calls = 0;

        IOException error = Assert.Throws<IOException>(() => TransientRetry.Run<int>(() =>
        {
            calls++;
            throw new IOException("still locked");
        }));

        Assert.Equal(TransientRetry.DefaultAttempts, calls);
        Assert.Equal("still locked", error.Message);
    }

    [Fact]
    public void DoesNotRetryNonTransientFailure()
    {
        int calls = 0;

        Assert.Throws<FormatException>(() => TransientRetry.Run<int>(() =>
        {
            calls++;
            throw new FormatException("bad structure");
        }));

        // 结构坏了重试也不会变好：只跑一次，避免把解析错误拖成慢路径
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(typeof(IOException), true)]
    [InlineData(typeof(UnauthorizedAccessException), true)]
    [InlineData(typeof(FormatException), false)]
    [InlineData(typeof(InvalidDataException), false)]
    public void ClassificationMatchesPolicy(Type type, bool expected)
    {
        var exception = (Exception)Activator.CreateInstance(type)!;
        Assert.Equal(expected, TransientRetry.IsTransient(exception));
    }
}
