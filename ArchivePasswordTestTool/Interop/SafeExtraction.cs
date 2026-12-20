using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ArchivePasswordTestTool
{
    /// <summary>路径安全校验未通过（重解析点/越界/链接成员）。属于拒绝写盘，不是普通 IO 错误。</summary>
    internal sealed class ExtractionBlockedException(string message) : IOException(message);

    /// <summary>
    /// 安全落盘原语：解压时所有目录创建与文件打开都走这里，不直接 <c>Directory.CreateDirectory</c> /
    /// <c>new FileStream(path, FileMode.Create)</c>。
    /// <para>
    /// 三层保护：
    /// <list type="number">
    /// <item><b>重解析点检查</b>：目标路径上任意已存在的层（含目标本身）只要是 junction/符号链接就拒绝——
    /// <c>Path.GetFullPath</c> 只做字符串规范化，不会解析重解析点，前缀校验能被它绕过；</item>
    /// <item><b>新建不覆盖</b>：<c>CreateFileW(CREATE_NEW | FILE_FLAG_OPEN_REPARSE_POINT)</c>，目标已存在（含同名链接）
    /// 即失败；</item>
    /// <item><b>句柄级复核</b>：打开后用 <c>GetFinalPathNameByHandleW</c> 取真实落盘路径，必须与 expected 完全一致——
    /// 覆盖「检查后被并发换成 junction」的 TOCTOU 窗口。</item>
    /// </list>
    /// </para>
    /// </summary>
    internal static class SafeExtraction
    {
        /// <summary>目标路径上（含自身）存在的第一个重解析点；没有或不存在的层则返回 null</summary>
        internal static string? FindReparsePointOnPath(string fullPath)
        {
            try
            {
                string full = Path.GetFullPath(fullPath);
                string? root = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(root))
                {
                    return full;
                }

                if (Directory.Exists(root) && IsReparsePoint(root))
                {
                    return root;
                }

                string rest = full[root.Length..];
                string current = root;
                foreach (string part in rest.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, part);
                    if (!Directory.Exists(current) && !File.Exists(current))
                    {
                        break; // 不存在的层之下不可能有重解析点
                    }

                    if (IsReparsePoint(current))
                    {
                        return current;
                    }
                }

                return null;
            }
            catch (Exception)
            {
                // 校验本身失败也按不安全处理（返回原路径让调用方拒绝）
                return fullPath;
            }
        }

        internal static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 在 <paramref name="rootFull"/> 下逐层创建到 <paramref name="targetFull"/>：
        /// root 必须已存在且非重解析点；每一层已存在则必须是普通目录（重解析点拒绝），
        /// 不存在则新建并复核新建结果不是重解析点。
        /// </summary>
        internal static void EnsureDirectoryTree(string rootFull, string targetFull)
        {
            string root = Path.GetFullPath(rootFull);
            string target = Path.GetFullPath(targetFull);

            if (!Directory.Exists(root))
            {
                Directory.CreateDirectory(root);
            }

            if (FindReparsePointOnPath(root) is { } rootBad)
            {
                throw new ExtractionBlockedException($"reparse point on path: {rootBad}");
            }

            if (string.Equals(root, target, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new ExtractionBlockedException($"path escapes root: {target}");
            }

            string current = root;
            foreach (string part in target[prefix.Length..].Split(
                Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (Directory.Exists(current))
                {
                    if (IsReparsePoint(current))
                    {
                        throw new ExtractionBlockedException($"reparse point on path: {current}");
                    }
                }
                else if (File.Exists(current))
                {
                    throw new IOException($"a file is in the way of directory: {current}");
                }
                else
                {
                    Directory.CreateDirectory(current);
                    if (IsReparsePoint(current))
                    {
                        throw new ExtractionBlockedException($"reparse point created at: {current}");
                    }
                }
            }
        }

        /// <summary>
        /// 在已校验的根目录下新建文件（绝不覆盖）并返回写入流。
        /// 打开后复核真实路径必须等于 <paramref name="targetFull"/> 的扩展路径形式。
        /// </summary>
        internal static FileStream CreateNewFile(string targetFull, string rootFull)
        {
            string target = Path.GetFullPath(targetFull);
            string root = Path.GetFullPath(rootFull);
            string prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new ExtractionBlockedException($"path escapes root: {target}");
            }

            if (IsReparsePoint(target))
            {
                throw new ExtractionBlockedException($"refusing to write through reparse point: {target}");
            }

            IntPtr raw = WindowsNativeMethods.CreateFileW(
                target,
                WindowsNativeMethods.GenericWrite,
                0,
                IntPtr.Zero,
                WindowsNativeMethods.CreateNew,
                WindowsNativeMethods.FileAttributeNormal | WindowsNativeMethods.FileFlagOpenReparsePoint,
                IntPtr.Zero);

            if (raw == new IntPtr(-1))
            {
                int error = Marshal.GetLastWin32Error();
                throw new IOException($"cannot create file (Win32 error {error}): {target}");
            }

            var handle = new SafeFileHandle(raw, ownsHandle: true);
            try
            {
                string finalPath = GetFinalPath(handle);
                if (!string.Equals(finalPath, target, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ExtractionBlockedException($"file resolved outside staging root: {target} -> {finalPath}");
                }

                return new FileStream(handle, FileAccess.Write, bufferSize: 64 * 1024);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 把 staging 目录里的内容合并进目标目录（<paramref name="destRoot"/>）：
        /// 逐层复核目标路径无重解析点；已存在且是重解析点的文件一律拒绝覆盖；
        /// 非覆盖模式遇到同名文件直接失败。
        /// </summary>
        internal static void MergeStaging(string stagingRoot, string destRoot, bool overwrite)
        {
            string staging = Path.GetFullPath(stagingRoot);
            string dest = Path.GetFullPath(destRoot);

            if (FindReparsePointOnPath(dest) is { } bad)
            {
                throw new ExtractionBlockedException($"reparse point on destination path: {bad}");
            }

            Directory.CreateDirectory(dest);
            if (IsReparsePoint(dest))
            {
                throw new ExtractionBlockedException($"reparse point on destination path: {dest}");
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
            };

            foreach (string directory in Directory.EnumerateDirectories(staging, "*", options)
                .OrderBy(path => path.Length))
            {
                string relative = Path.GetRelativePath(staging, directory);
                EnsureDirectoryTree(dest, Path.Combine(dest, relative));
            }

            foreach (string file in Directory.EnumerateFiles(staging, "*", options))
            {
                string relative = Path.GetRelativePath(staging, file);
                string target = Path.Combine(dest, relative);

                string? parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                {
                    EnsureDirectoryTree(dest, parent);
                }

                if (IsReparsePoint(target))
                {
                    throw new ExtractionBlockedException($"refusing to overwrite reparse point: {target}");
                }

                if (Directory.Exists(target))
                {
                    throw new IOException($"a directory is in the way: {target}");
                }

                if (!overwrite && File.Exists(target))
                {
                    throw new IOException($"target already exists: {target}");
                }

                File.Move(file, target, overwrite);
            }
        }

        /// <summary>尽力清理 staging 目录；清理失败不抛（不能掩盖真正的错误原因）</summary>
        internal static void TryDeleteDirectory(string? directory)
        {
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }

            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (Exception)
            {
                // 残留的 staging 用随机名，不影响下一次运行
            }
        }

        private static string GetFinalPath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(512);
            while (true)
            {
                uint length = WindowsNativeMethods.GetFinalPathNameByHandleW(
                    handle, buffer, (uint)buffer.Capacity, 0);
                if (length == 0)
                {
                    int error = Marshal.GetLastWin32Error();
                    throw new IOException($"GetFinalPathNameByHandle failed (Win32 error {error})");
                }

                if (length < buffer.Capacity)
                {
                    return NormalizeFinalPath(buffer.ToString());
                }

                buffer.EnsureCapacity((int)length + 1);
            }
        }

        /// <summary>把 GetFinalPathNameByHandleW 的 <c>\\?\</c> / <c>\\?\UNC\</c> 前缀还原成普通路径</summary>
        private static string NormalizeFinalPath(string path)
        {
            const string UncPrefix = @"\\?\UNC\";
            const string ExtendedPrefix = @"\\?\";

            if (path.StartsWith(UncPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return @"\\" + path[UncPrefix.Length..];
            }

            if (path.StartsWith(ExtendedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return path[ExtendedPrefix.Length..];
            }

            return path;
        }
    }
}