namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 只读操作的重试：只对「瞬时打不开/读不到」重试，其余异常原样抛出。
    /// <para>
    /// 为什么需要：完整性判读、格式探测都在文件刚写完或正被同步盘/杀软扫的瞬间执行。
    /// 一次 <see cref="IOException"/> 若被当成「这类检查不适用」，结果是「可能残缺的包」
    /// 被放行为正常包——判断依据消失，比直接报错危险得多。判读是幂等的只读操作，
    /// 重试不会改变结论，只把「瞬时」这个噪声消掉。
    /// </para>
    /// <para>
    /// 重试次数与退避刻意小（40/80 ms）：真正被长期占用的文件应当快速退回旧行为，
    /// 不能让完整性检查把开测前的准备阶段拖成秒级等待。
    /// </para>
    /// </summary>
    internal static class TransientRetry
    {
        /// <summary>默认尝试次数（含首次）</summary>
        public const int DefaultAttempts = 3;

        /// <summary>退避基数：第 n 次失败后等待 n × 基数</summary>
        private const int BaseDelayMilliseconds = 40;

        /// <summary>是否属于「稍后重试可能成功」的异常</summary>
        public static bool IsTransient(Exception exception)
        {
            return exception is IOException or UnauthorizedAccessException;
        }

        /// <summary>
        /// 执行 <paramref name="action"/>，遇到瞬时异常重试；
        /// 用尽尝试次数后把最后一次异常抛出，由调用方决定怎么降级。
        /// </summary>
        public static T Run<T>(Func<T> action, int attempts = DefaultAttempts)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return action();
                }
                catch (Exception exception) when (attempt < attempts && IsTransient(exception))
                {
                    Thread.Sleep(BaseDelayMilliseconds * attempt);
                }
            }
        }
    }
}
