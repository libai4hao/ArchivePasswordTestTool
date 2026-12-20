namespace ArchivePasswordTestTool.Hashcat
{
    /// <summary>一次 hashcat 运行的结果分类</summary>
    internal enum HashcatRunStatus
    {
        /// <summary>已破解（hashcat 退出码 0，且 outfile 里有密码）</summary>
        Cracked,

        /// <summary>字典跑完但没有命中（hashcat 退出码 1）</summary>
        Exhausted,

        /// <summary>被中止（Ctrl+C / 取消 / restore checkpoint）——不能当成「没找到」</summary>
        Aborted,

        /// <summary>hashcat 报错或进程启动失败</summary>
        Failed,
    }

    /// <summary>运行中的进度快照（来自 hashcat 的 <c>--status-json</c> 输出）</summary>
    internal sealed class HashcatProgress
    {
        /// <summary>已尝试的候选数</summary>
        public required long Done { get; init; }

        /// <summary>候选总数</summary>
        public required long Total { get; init; }

        /// <summary>完成比例（0–1）；总数未知时为 0</summary>
        public double Fraction => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : 0;

        /// <summary>各设备报告的合计速度（候选/秒）；取不到时为 0</summary>
        public long SpeedPerSecond { get; init; }

        /// <summary>按当前速度估算的剩余时间；速度未知时为 null</summary>
        public TimeSpan? EstimatedRemaining =>
            SpeedPerSecond > 0 && Total > Done
                ? TimeSpan.FromSeconds((double)(Total - Done) / SpeedPerSecond)
                : null;
    }

    /// <summary>一次 hashcat 运行的完整结果</summary>
    internal sealed class HashcatRunResult
    {
        public required HashcatRunStatus Status { get; init; }

        /// <summary>命中时的密码（仅 <see cref="HashcatRunStatus.Cracked"/> 时非空）</summary>
        public string? Password { get; init; }

        /// <summary>hashcat 的退出码（进程未能启动时为 <see langword="null"/>）</summary>
        public int? ExitCode { get; init; }

        /// <summary>失败原因（直接展示给用户）</summary>
        public string? Error { get; init; }

        /// <summary>最后几条状态行与 stderr，用于失败时定位（不含敏感信息）</summary>
        public IReadOnlyList<string> Diagnostics { get; init; } = [];

        /// <summary>运行耗时</summary>
        public TimeSpan Duration { get; init; }

        /// <summary>是否「跑完了」（命中或穷尽）——中止与错误都不算</summary>
        public bool Completed => Status is HashcatRunStatus.Cracked or HashcatRunStatus.Exhausted;
    }
}