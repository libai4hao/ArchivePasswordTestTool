using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool.Hashcat
{
    /// <summary>
    /// 交互式下载 hashcat 的同意状态（进程级）：一次运行最多询问一次，拒绝后不再打扰。
    /// 重定向/CI 绝不询问、更不会下载——由调用方在询问前检查终端条件。
    /// </summary>
    internal static class HashcatDownloadConsent
    {
        private static int answer; // 0 = 未询问，1 = 同意，2 = 拒绝

        public static bool Answered => Volatile.Read(ref answer) != 0;

        public static bool Approved => Volatile.Read(ref answer) == 1;

        public static void Record(bool approved) => Volatile.Write(ref answer, approved ? 1 : 2);

        internal static void ResetForTests() => Volatile.Write(ref answer, 0);
    }

    /// <summary>
    /// fork 自有的 hashcat 编排门面：把「定位/是否允许下载」与「运行」拆开。
    /// <para>
    /// 上游 <c>HashcatSession.Run</c> 一进门就无条件调用 <c>HashcatInstaller.EnsureInstalled</c>（会联网下载），
    /// 且每次重跑都重新导出归档；本类改成：
    /// <list type="number">
    /// <item><see cref="HashcatInstallLocator"/> 只读定位（缓存 → 旧手动目录，版本 ≥ 8.1.0）；</item>
    /// <item>仅当调用方明确允许（<c>-UseHashcat</c> 或交互式已同意）时才调用安装器下载；</item>
    /// <item>复用调用方预计算的 <see cref="HashcatExport"/> 写 hash 文件，不重复 <c>TryExport</c>；</item>
    /// <item>字典（<c>-a 0</c>）与掩码（<c>-a 3</c> + 自定义字符集）两条路径共用 runner；</item>
    /// <item>返回结果区分 <see cref="HashcatAttempt.TimedOut"/>（调用方 token 取消 = 阶段限时）与
    /// <see cref="HashcatAttempt.Failed"/>（含退出码 4 的显存/运行错误，须回退 CPU）。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 命中必须经调用方传入的 <c>confirm</c>（7z.dll 复核）才算 <see cref="HashcatAttempt.Cracked"/>。
    /// </para>
    /// </summary>
    internal static class HashcatBackend
    {
        public static HashcatSessionResult RunDictionary(
            string sevenZipDllPath,
            HashcatExport export,
            string dictionaryPath,
            Func<string, bool> confirm,
            bool allowDownload,
            Action<string>? report = null,
            Action<HashcatProgress>? onProgress = null,
            CancellationToken token = default,
            string? appDirectory = null,
            string? cacheRoot = null)
        {
            if (!export.IsSupported || export.HashLine is null)
            {
                return Unavailable(DescribeUnsupported(export));
            }

            if (!TryResolveExecutable(sevenZipDllPath, allowDownload, report, appDirectory, cacheRoot, out string? executable, out string? error))
            {
                return Unavailable(error);
            }

            string workDirectory = Path.Combine(Path.GetTempPath(), $"ApttHashcatPrep-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(workDirectory);

                HashcatExport prepared = HashcatPreparation.TryPrepareDictionary(export, dictionaryPath, workDirectory, out HashcatInputs? inputs);
                if (!prepared.IsSupported || inputs is null)
                {
                    return Unavailable(DescribeUnsupported(prepared));
                }

                return Execute(executable!, inputs, confirm, onProgress, token);
            }
            catch (Exception ex)
            {
                return new HashcatSessionResult { Attempt = HashcatAttempt.Failed, Error = ex.Message };
            }
            finally
            {
                TryDeleteDirectory(workDirectory);
            }
        }

        public static HashcatSessionResult RunMask(
            string sevenZipDllPath,
            HashcatExport export,
            string mask,
            IReadOnlyList<string>? customCharsets,
            long keyspace,
            Func<string, bool> confirm,
            bool allowDownload,
            Action<string>? report = null,
            Action<HashcatProgress>? onProgress = null,
            CancellationToken token = default,
            string? appDirectory = null,
            string? cacheRoot = null)
        {
            if (!export.IsSupported || export.HashLine is null)
            {
                return Unavailable(DescribeUnsupported(export));
            }

            if (!TryResolveExecutable(sevenZipDllPath, allowDownload, report, appDirectory, cacheRoot, out string? executable, out string? error))
            {
                return Unavailable(error);
            }

            string workDirectory = Path.Combine(Path.GetTempPath(), $"ApttHashcatPrep-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(workDirectory);

                HashcatExport prepared = HashcatPreparation.TryPrepareMask(export, mask, customCharsets, keyspace, workDirectory, out HashcatInputs? inputs);
                if (!prepared.IsSupported || inputs is null)
                {
                    return Unavailable(DescribeUnsupported(prepared));
                }

                return Execute(executable!, inputs, confirm, onProgress, token);
            }
            catch (Exception ex)
            {
                return new HashcatSessionResult { Attempt = HashcatAttempt.Failed, Error = ex.Message };
            }
            finally
            {
                TryDeleteDirectory(workDirectory);
            }
        }

        private static bool TryResolveExecutable(
            string sevenZipDllPath,
            bool allowDownload,
            Action<string>? report,
            string? appDirectory,
            string? cacheRoot,
            out string? executable,
            out string? error)
        {
            executable = null;
            error = null;

            HashcatLocateResult located = HashcatInstallLocator.Locate(cacheRoot, appDirectory);

            if (located.Success && located.ExecutablePath is not null)
            {
                executable = located.ExecutablePath;
                return true;
            }

            // 绝不隐式下载：只有调用方明确允许时才进入安装流程
            if (!allowDownload)
            {
                error = located.Error ?? Resources.HashcatNotInstalled;
                return false;
            }

            report?.Invoke(string.Format(Resources.HashcatPreparing, HashcatAdvisor.ApproximateDownloadSize));

            HashcatInstallResult install;
            try
            {
                install = HashcatInstaller.EnsureInstalled(sevenZipDllPath, report);
            }
            catch (Exception ex)
            {
                error = string.Format(Resources.HashcatInstallFailed, ex.Message);
                return false;
            }

            if (!install.Success || install.ExecutablePath is null)
            {
                error = string.Format(Resources.HashcatInstallFailed, install.Error ?? install.Status.ToString());
                return false;
            }

            string version = install.VersionTag ?? string.Empty;
            if (!HashcatInstallLocator.IsAtLeastMinimum(version))
            {
                error = string.Format(Resources.HashcatTooOld, string.IsNullOrEmpty(version) ? "?" : version);
                return false;
            }

            executable = install.ExecutablePath;
            return true;
        }

        private static HashcatSessionResult Execute(
            string executable,
            HashcatInputs inputs,
            Func<string, bool> confirm,
            Action<HashcatProgress>? onProgress,
            CancellationToken token)
        {
            long lastDone = 0;

            void Progress(HashcatProgress progress)
            {
                if (progress.Done > lastDone)
                {
                    lastDone = progress.Done;
                }

                onProgress?.Invoke(progress);
            }

            HashcatRunResult run = HashcatRunner.Run(executable, inputs, Progress, token);
            long tested = lastDone;

            if (run.Status == HashcatRunStatus.Exhausted && tested < inputs.PasswordCount)
            {
                tested = inputs.PasswordCount;
            }

            return MapRunResult(run, token.IsCancellationRequested, confirm, tested, inputs.PasswordCount);
        }

        /// <summary>
        /// 把 <see cref="HashcatRunner"/> 的结果映射为后端结局（纯函数，便于单测退出码 4 与超时语义）。
        /// <para>
        /// 关键约定：<b>退出码 4 是 <see cref="HashcatRunStatus.Failed"/>（显存不足/运行错误）→ 回退 CPU</b>；
        /// 只有调用方 token 已取消（阶段限时到点）时的 <see cref="HashcatRunStatus.Aborted"/> 才是
        /// <see cref="HashcatAttempt.TimedOut"/>（不回退 CPU）。
        /// </para>
        /// </summary>
        internal static HashcatSessionResult MapRunResult(
            HashcatRunResult run,
            bool canceledByCaller,
            Func<string, bool> confirm,
            long tested,
            long total)
        {
            switch (run.Status)
            {
                case HashcatRunStatus.Cracked:
                    if (run.Password is not { } password)
                    {
                        return new HashcatSessionResult
                        {
                            Attempt = HashcatAttempt.Failed,
                            Error = run.Error ?? Resources.HashcatNoPasswordInOutfile,
                            Tested = tested,
                            PasswordCount = total,
                        };
                    }

                    if (!confirm(password))
                    {
                        return new HashcatSessionResult
                        {
                            Attempt = HashcatAttempt.Failed,
                            Error = Resources.HashcatVerificationFailed,
                            Tested = tested,
                            PasswordCount = total,
                        };
                    }

                    return new HashcatSessionResult
                    {
                        Attempt = HashcatAttempt.Cracked,
                        Password = password,
                        Tested = tested,
                        PasswordCount = total,
                    };

                case HashcatRunStatus.Exhausted:
                    return new HashcatSessionResult
                    {
                        Attempt = HashcatAttempt.Exhausted,
                        Tested = tested,
                        PasswordCount = total,
                    };

                case HashcatRunStatus.Aborted when canceledByCaller:
                    return new HashcatSessionResult
                    {
                        Attempt = HashcatAttempt.TimedOut,
                        Error = run.Error,
                        Tested = tested,
                        PasswordCount = total,
                    };

                case HashcatRunStatus.Aborted:
                    return new HashcatSessionResult
                    {
                        Attempt = HashcatAttempt.Failed,
                        Error = ComposeFailure(run),
                        Tested = tested,
                        PasswordCount = total,
                    };

                default:
                    return new HashcatSessionResult
                    {
                        Attempt = HashcatAttempt.Failed,
                        Error = ComposeFailure(run),
                        Tested = tested,
                        PasswordCount = total,
                    };
            }
        }

        private static string DescribeUnsupported(HashcatExport export)
        {
            string reason = export.Detail ?? export.Reason.ToString();
            return string.Format(Resources.HashcatExplicitUnavailable, reason);
        }

        private static HashcatSessionResult Unavailable(string? error) => new()
        {
            Attempt = HashcatAttempt.Unavailable,
            Error = string.IsNullOrWhiteSpace(error) ? Resources.HashcatUnavailableGeneric : error,
        };

        /// <summary>失败原因 = 我们的判断 + hashcat 自己的最后几句输出（保留尾部若干行，不塞整篇日志）</summary>
        private static string ComposeFailure(HashcatRunResult run)
        {
            string head = run.Error ?? Resources.HashcatFailedGeneric;

            if (run.Diagnostics.Count == 0)
            {
                return head;
            }

            var tail = new System.Text.StringBuilder();
            int start = Math.Max(0, run.Diagnostics.Count - 3);
            for (int i = start; i < run.Diagnostics.Count; i++)
            {
                string line = run.Diagnostics[i].Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (tail.Length > 0)
                {
                    _ = tail.Append(" / ");
                }

                _ = tail.Append(line);
            }

            return tail.Length == 0 ? head : $"{head} [{tail}]";
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception)
            {
                // 临时目录清理失败不影响结果
            }
        }
    }
}