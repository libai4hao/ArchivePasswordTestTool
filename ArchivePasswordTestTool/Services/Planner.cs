using System.Collections.Concurrent;

namespace ArchivePasswordTestTool
{
    /// <summary>测试执行模式。多进程仅对 7z 且字典足够大时启用（绕开 dll 内 KDF 全局锁）</summary>
    internal enum ExecutionMode
    {
        Threaded,
        MultiProcess,
        Gpu,
    }

    /// <summary>
    /// 执行模式规划与上下文池管理。从 Runner 拆分：
    /// 决定线程/多进程模式、并发参数，并预建可复用的 ArchiveContext 池。
    /// </summary>
    internal sealed class Planner
    {
        private readonly ConcurrentBag<ArchiveContext> _contextPool = [];

        /// <summary>
        /// 执行模式与并发配置。多进程仅对 7z 且字典足够大时启用（绕开 dll 内 KDF 全局锁）
        /// </summary>
        // 阈值 = 实测回本点 × 约 3 倍余量（回本点 = hashcat 固定启动开销 ÷ (1/CPU速度 - 1/GPU速度)）。
        // 绝对值随机器与压缩包类型差异很大，实测表见 docs/USER_GUIDE.md「GPU 加速」一节；
        // 这里只固化取整后的结果，不写死某一台机器的速度数字，避免文档与代码给出互相矛盾的量级。
        public const int GpuMinPasswords7z = 25_000;
        public const int GpuMinPasswordsZip = 500_000;

        public (ExecutionMode Mode, int WorkerCount, int ThreadParallelism, int DisplayParallelism) Plan(
            string dllPath,
            ArchiveInfo archiveInfo,
            string archivePath,
            long dictionaryCount,
            bool gpuReady = false,
            bool forceGpu = false)
        {
            // 线程数默认按**物理核数**给（全量解密是内存/AES 吞吐密集型，按逻辑核开会超订、
            // 实测反而更慢，见 CpuTopology），再由 APTT_PARALLELISM 收紧（解析口径统一在 ParallelismLimit）
            int threadParallelism = ParallelismLimit.Apply(Math.Max(1, CpuTopology.PhysicalCoreCount));

            // GPU 启动（OpenCL 初始化 + 内核编译）有固定成本，小字典交给 CPU 更快；
            // 显式 -UseHashcat 时由调用方 forceGpu 绕过阈值（用户明确要求走 GPU）
            int gpuMinPasswords = GpuMinPasswordsFor(archiveInfo);
            if (gpuReady && (forceGpu || dictionaryCount >= gpuMinPasswords))
            {
                return (ExecutionMode.Gpu, 0, threadParallelism, 1);
            }

            int workerProcessCount = MultiProcess.ResolveWorkerCount();
            bool useMultiProcess = archiveInfo.Type == SevenZipGuids.CLSID_CFormat7z
                && dictionaryCount >= MultiProcess.MinPasswordsForMultiProcess
                && workerProcessCount > 1;

            // 「完全加密」提示不在这里打印：Plan 在 GPU 失败回退时会被再次调用，
            // 同一条提示就会重复出现。由 Runner 在确定执行路径前统一提示一次
            if (!useMultiProcess && !archiveInfo.IsHeaderEncryption)
            {
                PreCreateContextPool(dllPath, archivePath, archiveInfo, threadParallelism);
            }

            return useMultiProcess
                ? (ExecutionMode.MultiProcess, workerProcessCount, threadParallelism, workerProcessCount)
                : (ExecutionMode.Threaded, 0, threadParallelism, threadParallelism);
        }

        /// <summary>字典规模是否达到值得启用 GPU 的阈值（供 Runner 决定是否探测 hashcat）</summary>
        public static bool GpuWouldBeUsed(ArchiveInfo archiveInfo, long dictionaryCount)
        {
            return dictionaryCount >= GpuMinPasswordsFor(archiveInfo);
        }

        /// <summary>
        /// 当前阶段是否允许交给 hashcat。字典型阶段必须同时是<b>单个字典来源</b>——
        /// hashcat 一次只吃一个字典文件，多字典合并在内存里，交出去会静默漏掉其余来源；
        /// 掩码阶段不依赖字典来源。显式 <c>-UseHashcat</c> 可绕过规模阈值。
        /// </summary>
        internal static bool IsGpuStageEligible(
            bool wordlistStage,
            bool maskStage,
            bool singleDictionarySource,
            bool explicitGpu,
            bool thresholdMet)
        {
            bool supportedStage = (wordlistStage && singleDictionarySource) || maskStage;
            return supportedStage && (explicitGpu || thresholdMet);
        }

        /// <summary>
        /// 当前压缩包启用 GPU 所需的字典行数。默认值按实测回本点设定，
        /// 可被 APTT_GPU_MIN 统一覆盖（0 = 强制小字典也走 GPU）。
        /// </summary>
        public static int GpuMinPasswordsFor(ArchiveInfo archiveInfo)
        {
            if (int.TryParse(Environment.GetEnvironmentVariable("APTT_GPU_MIN"), out int value) && value >= 0)
            {
                return value;
            }

            return archiveInfo.Type == SevenZipGuids.CLSID_CFormatZip
                ? GpuMinPasswordsZip
                : GpuMinPasswords7z;
        }

        /// <summary>从池中取出一个上下文；池空时按需新建</summary>
        public ArchiveContext RentOrCreate(string dllPath, string archivePath, ArchiveInfo archiveInfo)
        {
            return _contextPool.TryTake(out var context)
                ? context
                : new ArchiveContext(dllPath, archivePath, password: null, archiveInfo);
        }

        /// <summary>归还上下文到池中</summary>
        public void Return(ArchiveContext context)
        {
            _contextPool.Add(context);
        }

        /// <summary>释放池中全部上下文</summary>
        public void DisposeAll()
        {
            foreach (var context in _contextPool)
            {
                context.Dispose();
            }
            _contextPool.Clear();
        }

        private void PreCreateContextPool(string dllPath, string archivePath, ArchiveInfo archiveInfo, int parallelism)
        {
            for (int i = 0; i < parallelism; i++)
            {
                try
                {
                    _contextPool.Add(new ArchiveContext(dllPath, archivePath, password: null, archiveInfo));
                }
                catch
                {
                    // 池成员创建失败时按需补建
                }
            }
        }
    }
}
