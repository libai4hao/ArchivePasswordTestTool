namespace ProofServer;

internal enum BodyReadStatus
{
    Ok,
    TooLarge,
    TimedOut,
}

internal readonly record struct BodyReadResult(BodyReadStatus Status, byte[]? Body);

/// <summary>
/// 有上限的请求体读取器：边读边计数，一旦超过上限立刻停止读取并返回 <see cref="BodyReadStatus.TooLarge"/>，
/// 而不是先 <c>ReadToEnd</c> 把整个请求塞进内存（chunked / 无 Content-Length 的请求头里没有长度可校验）。
/// <para>
/// 同时给「总时长」和「单次读取空闲」设超时。不能只靠 <see cref="Stream.ReadAsync(System.Memory{byte}, System.Threading.CancellationToken)"/>
/// 响应取消：HttpListener 的请求流并不保证取消能打断阻塞读，所以这里用 <see cref="Task.WhenAny(Task, Task)"/>
/// 竞速，超时后调用 <c>abortOnTimeout</c>（宿主用它关闭连接/响应）把底层读强行解除，避免慢连接永久占住处理槽位。
/// </para>
/// </summary>
internal static class RequestBodyReader
{
    public const int ChunkSize = 8 * 1024;

    public static async Task<BodyReadResult> ReadAsync(
        Stream stream,
        long maxBytes,
        TimeSpan idleTimeout,
        TimeSpan totalTimeout,
        CancellationToken cancellationToken = default,
        Action? abortOnTimeout = null)
    {
        if (maxBytes < 0)
        {
            maxBytes = 0;
        }

        if (stream.CanSeek && stream.Length - stream.Position > maxBytes)
        {
            return new BodyReadResult(BodyReadStatus.TooLarge, null);
        }

        DateTime deadline = totalTimeout > TimeSpan.Zero ? DateTime.UtcNow + totalTimeout : DateTime.MaxValue;
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[ChunkSize];

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TimeSpan wait = idleTimeout > TimeSpan.Zero ? idleTimeout : Timeout.InfiniteTimeSpan;
            if (deadline != DateTime.MaxValue)
            {
                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    abortOnTimeout?.Invoke();
                    return new BodyReadResult(BodyReadStatus.TimedOut, null);
                }

                if (wait == Timeout.InfiniteTimeSpan || remaining < wait)
                {
                    wait = remaining;
                }
            }

            Task<int> readTask = stream.ReadAsync(chunk.AsMemory(0, ChunkSize), cancellationToken).AsTask();
            if (!readTask.IsCompleted && wait != Timeout.InfiniteTimeSpan)
            {
                Task delayTask = Task.Delay(wait, cancellationToken);
                Task winner = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
                if (winner != readTask)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    abortOnTimeout?.Invoke();
                    ObserveAbandoned(readTask);
                    return new BodyReadResult(BodyReadStatus.TimedOut, null);
                }
            }

            int read = await readTask.ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maxBytes)
            {
                return new BodyReadResult(BodyReadStatus.TooLarge, null);
            }

            buffer.Write(chunk, 0, read);
        }

        return new BodyReadResult(BodyReadStatus.Ok, buffer.ToArray());
    }

    /// <summary>被放弃的读任务最终会因为连接被关闭而以异常结束：挂上观察者，避免未观察异常事件</summary>
    private static void ObserveAbandoned(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}