namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 解压成员路径护栏：在写盘前判定成员名是否安全，并解析出落在解压根目录内的绝对路径。
    /// <para>
    /// 基础规则照 archpass extract.py（统一分隔符、拒绝对路径/盘符、拒绝 .. 段、前缀校验），
    /// 并补 Windows 特有规则：ADS 冒号、保留设备名、尾点/尾空格——这些在 POSIX 口径下拦不住，
    /// 但在 Windows 上会导致写交换数据流、写设备挂起或规范化后绕过前缀比对。
    /// </para>
    /// <para>
    /// 限制：<c>GetFullPath</c> 不解析 junction/reparse point。本类只做「字符串级」成员名校验，
    /// 重解析点的真实防护在写盘原语 <see cref="SafeExtraction"/>：解压先落到新建的唯一 staging 目录，
    /// 逐层复核无重解析点，文件用 CREATE_NEW + FILE_FLAG_OPEN_REPARSE_POINT 打开并做句柄级最终路径复核，
    /// 全部成功后再合并进目标目录。
    /// </para>
    /// </summary>
    internal static class MemberPathGuard
    {
        private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        /// <summary>
        /// 判定成员名是否安全。安全时 <paramref name="fullPath"/> 为落在 <paramref name="destRoot"/> 内的绝对路径。
        /// </summary>
        public static bool TryResolve(string memberName, string destRoot, out string fullPath)
        {
            fullPath = string.Empty;

            if (string.IsNullOrEmpty(memberName))
            {
                return false;
            }

            string normalized = memberName.Replace('\\', '/');

            // 绝对路径（Unix 根 / Windows 盘符）一律拒绝
            if (normalized.StartsWith('/'))
            {
                return false;
            }

            if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
            {
                return false;
            }

            string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var clean = new List<string>(parts.Length);

            foreach (string part in parts)
            {
                if (part == ".")
                {
                    continue;
                }

                // 路径穿越
                if (part == "..")
                {
                    return false;
                }

                // ADS 交换数据流：任意位置的冒号（盘符已在上面拒绝）
                if (part.Contains(':'))
                {
                    return false;
                }

                // 尾点 / 尾空格：Windows 会规范化，可能绕过前缀比对或覆盖同名文件
                if (part.EndsWith('.') || part.EndsWith(' '))
                {
                    return false;
                }

                // 保留设备名（含带扩展名形式，如 CON.txt）
                string baseName = part.Split('.')[0];
                if (ReservedDeviceNames.Contains(baseName))
                {
                    return false;
                }

                clean.Add(part);
            }

            if (clean.Count == 0)
            {
                return false;
            }

            string rootFull = Path.GetFullPath(destRoot);
            string combined = Path.Combine(rootFull, Path.Combine(clean.ToArray()));
            fullPath = Path.GetFullPath(combined);

            // 前缀校验：必须落在根目录内（含根本身）
            string rootPrefix = rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(fullPath, rootFull, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }
    }
}