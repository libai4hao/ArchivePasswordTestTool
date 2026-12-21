namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 候选密码的权威确认：命中候选一律交给 7z.dll（<see cref="ArchiveContext.TestPassword"/>）。
    /// 普通加密复用传入的上下文；header 加密必须按候选重开上下文（上下文的密码在构造时绑定）。
    /// </summary>
    internal sealed class CandidateVerifier
    {
        private readonly Options options;
        private readonly Planner planner;
        private readonly string archivePath;

        public CandidateVerifier(Options options, Planner planner, string archivePath)
        {
            this.options = options;
            this.planner = planner;
            this.archivePath = archivePath;
        }

        /// <summary>用于 hashcat 破解结果的确认委托：普通加密直接复用上下文；header 加密按候选重开。</summary>
        public Func<string, bool> CreateConfirm(ArchiveInfo info, ArchiveContext context)
        {
            return candidate =>
            {
                if (!info.IsHeaderEncryption)
                {
                    return context.TestPassword(candidate);
                }

                try
                {
                    using var fresh = new ArchiveContext(options.SevenZipDllPath, archivePath, candidate, info);
                    return fresh.TestPassword(candidate);
                }
                catch (ArchivePasswordException)
                {
                    return false;
                }
            };
        }

        /// <summary>用一次真实的 7-Zip 解包确认候选（探针只覆盖非 header 加密的包）。</summary>
        public bool ConfirmCandidate(ArchiveInfo info, string candidate)
        {
            ArchiveContext? context = null;
            try
            {
                context = planner.RentOrCreate(options.SevenZipDllPath, archivePath, info);
                return context.TestPassword(candidate);
            }
            catch (ArchivePasswordException)
            {
                return false;
            }
            finally
            {
                if (context is not null)
                {
                    planner.Return(context);
                }
            }
        }
    }
}