namespace ArchivePasswordTestTool.Hashcat
{
    /// <summary>一次 hashcat 尝试的结局</summary>
    internal enum HashcatAttempt
    {
        /// <summary>hashcat 跑出密码，且已通过 7-Zip 复核</summary>
        Cracked,

        /// <summary>hashcat 把候选集跑完了，确认没有这个密码</summary>
        Exhausted,

        /// <summary>阶段限时到点（调用方取消触发），进程被终止——不是「没找到」，不回退 CPU</summary>
        TimedOut,

        /// <summary>hashcat 无法就绪（未安装/下载失败/版本过旧/缺少模式/导出不支持等）</summary>
        Unavailable,

        /// <summary>hashcat 运行中出错、复核失败或非到点的中止</summary>
        Failed,
    }

    /// <summary>hashcat 尝试的结果模型（编排与执行见 <see cref="HashcatBackend"/>）</summary>
    internal sealed class HashcatSessionResult
    {
        public required HashcatAttempt Attempt { get; init; }

        /// <summary>命中且复核通过时的密码</summary>
        public string? Password { get; init; }

        /// <summary>不可用 / 失败的原因（直接展示给用户）</summary>
        public string? Error { get; init; }

        /// <summary>参与测试的候选数（结果面板用）</summary>
        public long PasswordCount { get; init; }

        /// <summary>已尝试的候选数（进度/账本用）</summary>
        public long Tested { get; init; }
    }
}