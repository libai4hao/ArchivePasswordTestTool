namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 候选密码源：纯算法、零 Interop 依赖，惰性产出候选。
    /// 能廉价算出总量的源给出 <see cref="Total"/>，否则为 null（进度条转 indeterminate）。
    /// 移植自 archpass candidates.py，展开顺序与口径与其逐条对齐。
    /// </summary>
    internal interface ICandidateSource
    {
        /// <summary>展示用名称，如 "mask:?l?l?d?d"</summary>
        string Name { get; }

        /// <summary>候选总量；null = 无法廉价算出</summary>
        long? Total { get; }

        /// <summary>惰性产出候选密码</summary>
        IEnumerable<string> Read();
    }
}