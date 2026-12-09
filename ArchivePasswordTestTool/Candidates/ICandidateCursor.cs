namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 候选密码游标：把「候选从哪来」与「怎么消费」解耦。
    /// 三个消费点（进程内并行 Pop、GPU 喂词 PopBatch、多进程主进程分发 Pop）只依赖本接口，
    /// 不再绑定具体的 <see cref="PasswordDictionary"/>。
    /// <para>
    /// 线程安全：Pop / PopBatch 可被多线程并发调用，每个候选恰好被取出一次。
    /// Total 为 null 表示无法廉价算出总量（生成源），进度条据此转 indeterminate。
    /// </para>
    /// </summary>
    internal interface ICandidateCursor : IDisposable
    {
        /// <summary>展示用名称，如 "dict.txt" 或 "mask:?u?l?l?l?l?d?d"</summary>
        string Name { get; }

        /// <summary>候选总量；null = 无法廉价算出</summary>
        long? Total { get; }

        /// <summary>已取出数量（进度用）</summary>
        long Tested { get; }

        /// <summary>线程安全地取一个候选；耗尽返回 null</summary>
        string? Pop();

        /// <summary>线程安全地批量取出（GPU 喂词）；返回实际取出数量，耗尽返回 0</summary>
        int PopBatch(int maxCount, List<string> destination);

        /// <summary>把密码置顶（在线密码注入）。可选实现，默认抛 NotSupported。</summary>
        void Prepend(string password);
    }
}