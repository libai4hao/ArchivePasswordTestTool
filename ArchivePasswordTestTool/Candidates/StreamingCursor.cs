using System.Threading.Channels;

namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 流式游标：后台生产者枚举 <see cref="ICandidateSource"/> 写入有界 Channel，
    /// Pop / PopBatch 从 Channel 消费。支撑未知总量（Total=null）的生成式候选。
    ///
    /// v3 M4：产出时过滤含 \r / \n 的候选——?b 全字节集与键盘库可能产出控制字符，
    /// GPU stdin 与多进程行协议按行分隔，混入会截断候选。字典源（MaterializedCursor）
    /// 不过滤以兼容旧版，生成源在此消费边界统一过滤。
    /// </summary>
    internal sealed class StreamingCursor : ICandidateCursor
    {
        private readonly Channel<string> _channel;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _producer;
        private long _tested;

        public StreamingCursor(ICandidateSource source, int capacity = 4096)
        {
            Source = source;
            _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(Math.Max(1, capacity))
            {
                SingleWriter = true,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
            _producer = Task.Run(() => ProduceAsync(source));
        }

        public ICandidateSource Source { get; }

        public string Name => Source.Name;

        public long? Total => Source.Total;

        public long Tested => Volatile.Read(ref _tested);

        /// <summary>生产者异常（如词表 IO 失败）；消费端耗尽后可检查。</summary>
        public Exception? ProducerError { get; private set; }

        /// <summary>
        /// 生成源不支持运行时置顶：在线密码由 S4 阶梯作为独立 stage-0 先行测试，
        /// 不注入流式游标（生产者已在后台枚举，无法保证置顶顺序）。
        /// </summary>
        public void Prepend(string password) =>
            throw new NotSupportedException("streaming cursor does not support Prepend; use a dedicated stage-0");

        public string? Pop()
        {
            if (_channel.Reader.TryRead(out string? candidate))
            {
                Interlocked.Increment(ref _tested);
                return candidate;
            }

            if (WaitForData() && _channel.Reader.TryRead(out candidate))
            {
                Interlocked.Increment(ref _tested);
                return candidate;
            }

            return null;
        }

        public int PopBatch(int maxCount, List<string> buffer)
        {
            int count = 0;
            while (count < maxCount)
            {
                if (!_channel.Reader.TryRead(out string? candidate))
                {
                    if (!WaitForData() || !_channel.Reader.TryRead(out candidate))
                    {
                        break;
                    }
                }

                buffer.Add(candidate);
                count++;
                Interlocked.Increment(ref _tested);
            }

            return count;
        }

        private bool WaitForData()
        {
            try
            {
                return _channel.Reader.WaitToReadAsync(_cts.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        private async Task ProduceAsync(ICandidateSource source)
        {
            try
            {
                foreach (string candidate in source.Read())
                {
                    if (candidate.IndexOf('\r') >= 0 || candidate.IndexOf('\n') >= 0)
                    {
                        continue;
                    }

                    await _channel.Writer.WriteAsync(candidate, _cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Dispose 触发的正常取消
            }
            catch (Exception ex)
            {
                ProducerError = ex;
            }
            finally
            {
                _channel.Writer.TryComplete();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _channel.Writer.TryComplete();
            try
            {
                _producer.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // 生产者收尾异常不影响释放
            }
            _cts.Dispose();
        }
    }
}