using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 开测前的归档完整性前置检查（分卷断档 / 截断）。
    /// <para>
    /// 为什么必须放在「打开归档」之前：缺中间卷或被截断的包，7-Zip 仍能 Open，
    /// 但每个候选都报数据错误，最终输出「未找到正确的解压密码」并 exit 0——
    /// 把「包不完整」伪装成「字典里没有这个词」。这类误报比直接报错危险得多，
    /// 所以宁可启动即失败。
    /// </para>
    /// <para>
    /// 测密（Runner）与只读扫描（-Scan）共用同一套检查：扫描若跳过检查，
    /// 截断包会被报告成「header 加密」，同样误导。
    /// </para>
    /// </summary>
    internal static class ArchiveChecks
    {
        /// <summary>归档不完整时抛出 <see cref="InvalidOperationException"/>（消息已本地化）</summary>
        public static void EnsureComplete(string archivePath)
        {
            // 分卷断档：缺哪一卷直接点名
            IReadOnlyList<string> missingVolumes = VolumeSet.FindMissing(archivePath);
            if (missingVolumes.Count > 0)
            {
                throw new InvalidOperationException(
                    string.Format(Resources.ArchiveVolumesMissing, string.Join(", ", missingVolumes)));
            }

            // 无法枚举目录或无法确认卷集合完整：不能当作完整放行（检查失败 ≠ 安全）
            if (!VolumeSet.TryCollectPaths(archivePath, out _, out _))
            {
                throw new InvalidOperationException(
                    string.Format(Resources.ArchiveVolumeEnumerationFailed, archivePath));
            }

            // 7z：明文起始头能算出应有总长，直接比对
            ArchiveTruncation.Result truncation = ArchiveTruncation.Inspect(archivePath);
            if (truncation.IsTruncated)
            {
                throw new InvalidOperationException(string.Format(
                    Resources.ArchiveTruncated, truncation.ExpectedBytes, truncation.ActualBytes));
            }

            // ZIP：EOCD 声明的结尾落后于实际字节数，或结束记录整个消失
            ZipTruncation.Result zipTruncation = ZipTruncation.Inspect(archivePath);
            if (zipTruncation.IsTruncated)
            {
                throw new InvalidOperationException(zipTruncation.EndRecordMissing
                    ? Resources.ArchiveEndRecordMissing
                    : string.Format(Resources.ArchiveTruncated, zipTruncation.ExpectedBytes, zipTruncation.ActualBytes));
            }

            // RAR：没有「应有总长」，只能顺块链走
            RarTruncation.Result rarTruncation = RarTruncation.Inspect(archivePath);
            if (rarTruncation.IsTruncated)
            {
                throw new InvalidOperationException(string.Format(Resources.ArchiveRarTruncated, rarTruncation.Offset));
            }
        }

        /// <summary>开测前探测用的只读快照（格式/加密/成员/分卷/体积）</summary>
        public static ArchiveProbe Probe(ArchiveInfo info, string archivePath)
        {
            return new ArchiveProbe(
                info.Format,
                info.IsEncrypted,
                info.IsHeaderEncryption,
                info.FileCount,
                VolumeSet.EnumeratePresent(archivePath).Count,
                SafeLength(archivePath));
        }

        /// <summary>归档体积只用于展示：读不到时返回 0，不影响主流程</summary>
        private static long SafeLength(string path)
        {
            try
            {
                return new FileInfo(path).Length;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }
}
