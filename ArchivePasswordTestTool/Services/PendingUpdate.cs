using ArchivePasswordTestTool.Properties;
using System.Diagnostics;
using System.Security.Cryptography;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 待应用更新的落盘位置与命名约定。
    /// <para>
    /// 与主程序同目录（而非临时目录）：Windows 只允许「同卷」重命名，
    /// 跨盘 MoveFile 会退化成复制+删除，替换过程不再是原子的。
    /// </para>
    /// </summary>
    internal static class PendingUpdate
    {
        /// <summary>下载中的临时后缀（下载完成才改为正式待应用名）</summary>
        public const string DownloadingSuffix = ".new.downloading";
        /// <summary>已下载并校验通过、等待下次启动应用</summary>
        public const string ReadySuffix = ".new";

        /// <summary>
        /// 待应用文件的摘要旁车。下载时写入，启动替换前再核对一次——
        /// 校验只在下载完成那一刻成立，文件随后要在磁盘上等到下次启动。
        /// </summary>
        public const string ReadyDigestSuffix = ".new.sha256";

        /// <summary>应用期间备份的旧版本，用于失败回滚与重启后清理</summary>
        public const string BackupSuffix = ".old";

        /// <summary>主程序自身路径（单文件发布下即 exe 本体）</summary>
        public static string ExecutablePath =>
            Environment.ProcessPath
            ?? throw new InvalidOperationException(Resources.ProcessPathUnavailable);

        public static string DownloadingPath => ExecutablePath + DownloadingSuffix;

        public static string ReadyPath => ExecutablePath + ReadySuffix;

        public static string ReadyDigestPath => ExecutablePath + ReadyDigestSuffix;

        public static string BackupPath => ExecutablePath + BackupSuffix;

        /// <summary>摘要旁车里使用的算法前缀，与 GitHub Release API 的 <c>digest</c> 字段同形</summary>
        private const string DigestPrefix = "sha256:";

        /// <summary>计算文件 sha256（大写十六进制）</summary>
        internal static string ComputeSha256(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        /// <summary>
        /// 读取摘要旁车（内容形如 <c>sha256:HEX</c>，也接受纯十六进制）。
        /// 文件缺失、为空或长度不对一律返回 <see langword="null"/>，调用方必须按「不可信」处理。
        /// </summary>
        internal static string? ReadDigest(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                string text = File.ReadAllText(path).Trim();
                if (text.StartsWith(DigestPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    text = text[DigestPrefix.Length..];
                }

                return text.Length == 64 && text.All(Uri.IsHexDigit) ? text : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>写入摘要旁车（形如 <c>sha256:HEX</c>），供下次启动替换前核对</summary>
        internal static void WriteDigest(string path, string hex) =>
            File.WriteAllText(path, DigestPrefix + hex);

        /// <summary>
        /// 待应用文件是否仍与旁车摘要一致。替换前必须过这一关：
        /// 下载时的校验只说明「那一刻文件是对的」，而它要等到下次启动才被执行，
        /// 中间的窗口足以被本地进程改写或被清理工具截断。
        /// </summary>
        internal static bool ReadyMatchesDigest(string readyPath, string digestPath)
        {
            string? expected = ReadDigest(digestPath);
            if (expected is null || !File.Exists(readyPath))
            {
                return false;
            }

            try
            {
                return string.Equals(ComputeSha256(readyPath), expected, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                // 读不了（被独占锁定、权限变化等）同样视为不可信
                return false;
            }
        }

        /// <summary>静默删除（文件可能被占用或不存在，失败不影响主流程）</summary>
        public static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // 残留文件会在下次下载/应用时被覆盖
            }
        }

        /// <summary>本次启动是否刚刚完成自我替换（用于提示用户）</summary>
        public static bool JustUpdated { get; private set; }

        /// <summary>
        /// 重启后新进程的标记参数：表示「本次启动是自我更新的产物」。
        /// <para>
        /// 带此标记的进程只报一次版本号就退出，**不重跑**上一次的测密——否则用户在
        /// 「等结果」和「版本号」之间看到两次完全相同的长任务，且第二次没人要结果。
        /// </para>
        /// </summary>
        public const string RestartedFlag = "-UpdateRestarted";

        /// <summary>
        /// 是否已有下载完成、校验过旁车的待应用更新（后台下载完成后即为真）。
        /// 只看文件组合不读内容：真正应用前 <see cref="TryApply"/> 还会再核一次摘要。
        /// </summary>
        public static bool IsReady => File.Exists(ReadyPath) && File.Exists(ReadyDigestPath);

        /// <summary>
        /// 构造重启参数：原参数原样保留（用户的调用意图不变），末尾追加 <see cref="RestartedFlag"/>。
        /// 已带该标记时不重复追加（纯函数，便于单测）。
        /// </summary>
        internal static string[] BuildRestartArgs(string[] args)
        {
            if (Array.Exists(args, a => string.Equals(a, RestartedFlag, StringComparison.OrdinalIgnoreCase)))
            {
                return args;
            }

            var result = new string[args.Length + 1];
            Array.Copy(args, result, args.Length);
            result[^1] = RestartedFlag;
            return result;
        }

        /// <summary>
        /// 测密结束（或用户 Ctrl+C）后调用：把已就绪的更新换上去并重启新进程。
        /// 返回 <see langword="true"/> 表示新进程已接管，当前进程应立即以 0 退出。
        /// </summary>
        public static bool TryApplyAndRestart(string[] args) =>
            IsReady && TryApply(BuildRestartArgs(args));

        /// <summary>
        /// 启动最早时机调用：若存在待应用的更新就替换自身并重启新进程。
        /// 返回 <see langword="true"/> 表示当前进程应立刻退出（新进程已接管）。
        /// <para>
        /// 替换手法：Windows 允许**重命名正在运行的 exe**，因此
        /// 自身 → .old、.new → 自身，再启动新 exe，最后由新进程删除 .old。
        /// 这样不需要额外的 updater 进程，也不需要等待父进程退出。
        /// </para>
        /// 替换失败时回滚到旧二进制，绝不把用户留在「两个文件都不完整」的状态。
        /// 唯一例外是「替换已成功、仅启动新进程失败」：此时磁盘上已是新版，
        /// 旧版留作 <c>.old</c>，下次启动直接用新版，无需回滚。
        /// </summary>
        public static bool TryApply(string[] args)
        {
            string executable = PendingUpdate.ExecutablePath;
            string ready = PendingUpdate.ReadyPath;
            string digest = PendingUpdate.ReadyDigestPath;
            string backup = PendingUpdate.BackupPath;

            // 上一次更新成功后留下的旧版本：本次启动顺手清理，并标记「刚更新过」
            if (File.Exists(backup) && File.Exists(executable))
            {
                PendingUpdate.TryDelete(backup);
                JustUpdated = !File.Exists(backup);
            }

            if (!File.Exists(ready))
            {
                return false;
            }

            if (!ReadyMatchesDigest(ready, digest))
            {
                // 落盘后到本次启动之间文件被改写（或旁车丢失）：不再信任。
                // 丢弃待应用包、保留旧 exe，下次检查会重新下载
                PendingUpdate.TryDelete(ready);
                PendingUpdate.TryDelete(digest);
                Ui.WriteWarning(Resources.UpgradeReadyRejected);
                return false;
            }

            try
            {
                File.Move(executable, backup, overwrite: true);
            }
            catch
            {
                // 无法重命名自身（只读目录、被安全软件锁定等）：放弃本次更新，
                // 保留 .new 等待下次，不打扰用户
                return false;
            }

            try
            {
                File.Move(ready, executable);

                // 旁车只服务于「替换前核对」，替换完成即失效；留着会误导下一次启动
                PendingUpdate.TryDelete(digest);

                // 新进程从当前 exe 启动，参数原样透传（保持用户此次的调用意图）
                var startInfo = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Environment.CurrentDirectory,
                };
                foreach (string arg in args)
                {
                    startInfo.ArgumentList.Add(arg);
                }

                Process.Start(startInfo);
                return true;
            }
            catch
            {
                // 替换或启动失败：回滚旧版本，避免用户无程序可用
                try
                {
                    if (!File.Exists(executable) && File.Exists(backup))
                    {
                        File.Move(backup, executable);
                    }
                }
                catch
                {
                    // 回滚也失败只能放弃；.old 仍在原处，用户可手动改回
                }

                return false;
            }
        }
    }
}
