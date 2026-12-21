using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool
{
    /// <summary>GPU 阶段执行：hashcat 派生/生成候选，7z.dll 最终确认；只上报进度，不直接操作控制台。</summary>
    internal sealed class GpuStageRunner
    {
        private readonly Options options;
        private readonly PasswordDictionary? dictionary;
        private readonly CandidateVerifier verifier;
        private readonly IStageProgress progress;

        public GpuStageRunner(Options options, PasswordDictionary? dictionary, CandidateVerifier verifier, IStageProgress progress)
        {
            this.options = options;
            this.dictionary = dictionary;
            this.verifier = verifier;
            this.progress = progress;
        }

        /// <summary>GPU 字典模式：hashcat 派生密钥，7z.dll 最终确认。</summary>
        public HashcatSessionResult RunDictionary(
            HashcatExport export, ArchiveInfo info, ArchiveContext context, long? total,
            CancellationToken token, bool allowDownload)
        {
            HashcatSessionResult result = new() { Attempt = HashcatAttempt.Unavailable, Error = Resources.HashcatUnavailableGeneric };
            string dictionaryPath = Path.GetFullPath(dictionary!.Sources[0].Path);
            Func<string, bool> confirm = verifier.CreateConfirm(info, context);

            progress.Run(total, scope =>
            {
                result = HashcatBackend.RunDictionary(
                    options.SevenZipDllPath,
                    export,
                    dictionaryPath,
                    confirm,
                    allowDownload,
                    Ui.WriteNote,
                    guessed =>
                    {
                        if (total is long)
                        {
                            scope.Report(guessed.Done);
                        }
                    },
                    token);

                if (result.Attempt is HashcatAttempt.Cracked or HashcatAttempt.Exhausted)
                {
                    scope.Complete();
                }
            });
            return result;
        }

        /// <summary>GPU 掩码模式：hashcat -a 3 生成候选（透传 -Charset1..4 → -1..-4），7z.dll 最终确认。</summary>
        public HashcatSessionResult RunMask(
            HashcatExport export, ArchiveInfo info, MaskSpec mask, ArchiveContext context, long? total,
            CancellationToken token, bool allowDownload)
        {
            HashcatSessionResult result = new() { Attempt = HashcatAttempt.Unavailable, Error = Resources.HashcatUnavailableGeneric };
            Func<string, bool> confirm = verifier.CreateConfirm(info, context);

            progress.Run(total, scope =>
            {
                result = HashcatBackend.RunMask(
                    options.SevenZipDllPath,
                    export,
                    mask.Mask,
                    mask.CustomSets,
                    total ?? 0,
                    confirm,
                    allowDownload,
                    Ui.WriteNote,
                    guessed =>
                    {
                        if (total is long)
                        {
                            scope.Report(guessed.Done);
                        }
                    },
                    token);

                if (result.Attempt is HashcatAttempt.Cracked or HashcatAttempt.Exhausted)
                {
                    scope.Complete();
                }
            });
            return result;
        }
    }
}