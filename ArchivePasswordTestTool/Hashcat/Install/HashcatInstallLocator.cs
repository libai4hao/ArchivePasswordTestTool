using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool.Hashcat
{
    internal enum HashcatLocateStatus
    {
        Found,
        NotInstalled,
        TooOld,
        MissingModes,
        Incomplete,
        ProbeFailed,
    }

    /// <summary>一次定位的结果。失败时 <see cref="Error"/> 非空（可见原因，不静默当作没装）。</summary>
    internal sealed record HashcatLocateResult(
        HashcatLocateStatus Status,
        string? ExecutablePath = null,
        string? Version = null,
        bool FromCache = false,
        IReadOnlyList<HashcatMode>? MissingModes = null,
        string? Error = null)
    {
        public bool Success => Status == HashcatLocateStatus.Found;
    }

    /// <summary>
    /// hashcat 可执行文件定位与版本门槛（≥ 8.1.0，<c>--status-json</c> 自 8.1.0 起提供）。
    /// <para>
    /// 查找顺序：自动安装缓存（<see cref="HashcatInstaller.CacheRoot"/>）→ 旧手动摆放位置
    /// （程序目录本身及其一级子目录，沿用旧 <c>GpuToolLocator</c> 的摆放约定）。本类只读、不下载、不建目录。
    /// </para>
    /// <para>
    /// 缓存目录里版本过旧或缺模式会跳过，但若最终没有任何可用项，会返回明确原因供界面展示
    /// （旧版手动 hashcat 不能被沉默地当成「没有 GPU」）。
    /// </para>
    /// </summary>
    internal static class HashcatInstallLocator
    {
        internal const int MinimumMajor = 8;
        internal const int MinimumMinor = 1;

        private static readonly Regex VersionPattern =
            new(@"v?(\d+\.\d+\.\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static HashcatLocateResult Locate(string? cacheRoot = null, string? appDirectory = null)
        {
            cacheRoot ??= HashcatInstaller.CacheRoot;
            appDirectory ??= AppContext.BaseDirectory;

            HashcatLocateResult? cacheFailure = null;
            HashcatLocateResult? manualFailure = null;

            // 1) 自动安装缓存
            ScanCache(cacheRoot, ref cacheFailure, out HashcatLocateResult? cacheSuccess);
            if (cacheSuccess is not null)
            {
                return cacheSuccess;
            }

            // 2) 旧手动摆放位置
            manualFailure = ScanManual(appDirectory);
            if (manualFailure is { Status: HashcatLocateStatus.Found })
            {
                return manualFailure;
            }

            // 失败原因：优先报告「找到了但不可用」（手动/缓存），其次 NotInstalled
            HashcatLocateResult? failure = manualFailure is { Status: not HashcatLocateStatus.NotInstalled }
                ? manualFailure
                : cacheFailure is { Status: not HashcatLocateStatus.NotInstalled }
                    ? cacheFailure
                    : null;

            if (failure is not null)
            {
                return failure;
            }

            return new HashcatLocateResult(
                HashcatLocateStatus.NotInstalled,
                Error: Resources.HashcatNotInstalled);
        }

        private static void ScanCache(string cacheRoot, ref HashcatLocateResult? failure, out HashcatLocateResult? success)
        {
            success = null;

            if (!Directory.Exists(cacheRoot))
            {
                return;
            }

            string[] directories;
            try
            {
                directories = Directory.GetDirectories(cacheRoot);
            }
            catch (Exception)
            {
                return;
            }

            string? bestDirectory = null;
            string? bestVersion = null;

            foreach (string directory in directories)
            {
                string name = Path.GetFileName(directory);
                if (!HashcatInstaller.IsVersionDirectoryName(name))
                {
                    continue;
                }

                string exe = Path.Combine(directory, HashcatInstaller.ExecutableName);
                if (!File.Exists(exe))
                {
                    continue;
                }

                if (!IsAtLeastMinimum(name))
                {
                    failure ??= new HashcatLocateResult(
                        HashcatLocateStatus.TooOld,
                        exe,
                        name,
                        FromCache: true,
                        Error: string.Format(Resources.HashcatTooOld, name));
                    continue;
                }

                if (!Directory.Exists(Path.Combine(directory, "modules")) || !Directory.Exists(Path.Combine(directory, "OpenCL")))
                {
                    failure ??= new HashcatLocateResult(
                        HashcatLocateStatus.Incomplete,
                        exe,
                        name,
                        FromCache: true,
                        Error: Resources.HashcatInstallIncomplete);
                    continue;
                }

                IReadOnlyList<HashcatMode> missing = HashcatInstaller.FindMissingModes(directory);
                if (missing.Count > 0)
                {
                    failure ??= new HashcatLocateResult(
                        HashcatLocateStatus.MissingModes,
                        exe,
                        name,
                        FromCache: true,
                        MissingModes: missing,
                        Error: string.Format(Resources.HashcatMissingModes, FormatModes(missing)));
                    continue;
                }

                if (bestVersion is null || CompareVersions(name, bestVersion) > 0)
                {
                    bestVersion = name;
                    bestDirectory = directory;
                }
            }

            if (bestDirectory is not null && bestVersion is not null)
            {
                success = new HashcatLocateResult(
                    HashcatLocateStatus.Found,
                    Path.Combine(bestDirectory, HashcatInstaller.ExecutableName),
                    bestVersion,
                    FromCache: true);
            }
        }

        private static HashcatLocateResult ScanManual(string appDirectory)
        {
            foreach (string directory in CandidateDirectories(appDirectory))
            {
                string exe;
                try
                {
                    exe = Path.Combine(directory, HashcatInstaller.ExecutableName);
                    if (!File.Exists(exe))
                    {
                        continue;
                    }
                }
                catch (Exception)
                {
                    continue;
                }

                if (!Directory.Exists(Path.Combine(directory, "modules")) || !Directory.Exists(Path.Combine(directory, "OpenCL")))
                {
                    return new HashcatLocateResult(
                        HashcatLocateStatus.Incomplete,
                        exe,
                        FromCache: false,
                        Error: Resources.HashcatInstallIncomplete);
                }

                IReadOnlyList<HashcatMode> missing = HashcatInstaller.FindMissingModes(directory);
                if (missing.Count > 0)
                {
                    return new HashcatLocateResult(
                        HashcatLocateStatus.MissingModes,
                        exe,
                        FromCache: false,
                        MissingModes: missing,
                        Error: string.Format(Resources.HashcatMissingModes, FormatModes(missing)));
                }

                string? version = TryReadVersion(exe, out string? probeError);
                if (version is null)
                {
                    return new HashcatLocateResult(
                        HashcatLocateStatus.ProbeFailed,
                        exe,
                        FromCache: false,
                        Error: string.Format(Resources.HashcatProbeFailed, probeError ?? "unknown"));
                }

                if (!IsAtLeastMinimum(version))
                {
                    return new HashcatLocateResult(
                        HashcatLocateStatus.TooOld,
                        exe,
                        version,
                        FromCache: false,
                        Error: string.Format(Resources.HashcatTooOld, version));
                }

                return new HashcatLocateResult(HashcatLocateStatus.Found, exe, version, FromCache: false);
            }

            return new HashcatLocateResult(HashcatLocateStatus.NotInstalled, Error: Resources.HashcatNotInstalled);
        }

        internal static IEnumerable<string> CandidateDirectories(string root)
        {
            yield return root;

            string[] subdirectories;
            try
            {
                subdirectories = Directory.GetDirectories(root);
            }
            catch (Exception)
            {
                yield break;
            }

            Array.Sort(subdirectories, StringComparer.OrdinalIgnoreCase);
            foreach (string directory in subdirectories)
            {
                yield return directory;
            }
        }

        /// <summary>读取 hashcat 版本：优先 <c>--version</c> 输出，失败时退回 exe 文件版本</summary>
        internal static string? TryReadVersion(string exePath, out string? error)
        {
            error = null;

            try
            {
                var startInfo = new ProcessStartInfo(exePath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
                };
                startInfo.ArgumentList.Add("--version");

                using Process? process = Process.Start(startInfo);
                if (process is not null)
                {
                    string output = process.StandardOutput.ReadToEnd();
                    string stderr = process.StandardError.ReadToEnd();
                    if (!process.WaitForExit(10_000))
                    {
                        try
                        {
                            process.Kill(entireProcessTree: true);
                        }
                        catch (Exception)
                        {
                            // 已退出
                        }
                    }
                    else if (TryParseVersion(process.ExitCode == 0 ? output : output + " " + stderr, out string? parsed))
                    {
                        return parsed;
                    }
                    else
                    {
                        error = string.IsNullOrWhiteSpace(stderr) ? output.Trim() : stderr.Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            try
            {
                string? product = FileVersionInfo.GetVersionInfo(exePath).ProductVersion;
                if (TryParseVersion(product, out string? fromFile))
                {
                    return fromFile;
                }
            }
            catch (Exception ex)
            {
                error ??= ex.Message;
            }

            return null;
        }

        internal static bool TryParseVersion(string? text, out string? version)
        {
            version = null;
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            Match match = VersionPattern.Match(text);
            if (!match.Success)
            {
                return false;
            }

            version = match.Groups[1].Value;
            return true;
        }

        internal static bool IsAtLeastMinimum(string version)
        {
            if (!TryParseParts(version, out Version? parsed) || parsed is null)
            {
                return false;
            }

            return parsed.Major > MinimumMajor
                || (parsed.Major == MinimumMajor && parsed.Minor >= MinimumMinor);
        }

        internal static int CompareVersions(string left, string right)
        {
            Version l = TryParseParts(left, out Version? parsedLeft) && parsedLeft is not null ? parsedLeft : new Version(0, 0, 0);
            Version r = TryParseParts(right, out Version? parsedRight) && parsedRight is not null ? parsedRight : new Version(0, 0, 0);
            return l.CompareTo(r);
        }

        private static bool TryParseParts(string version, out Version? parsed)
        {
            parsed = null;
            string[] parts = version.Split('.');
            if (parts.Length < 2
                || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minor))
            {
                return false;
            }

            int build = parts.Length > 2 && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int b) ? b : 0;
            parsed = new Version(major, minor, build);
            return true;
        }

        private static string FormatModes(IReadOnlyList<HashcatMode> modes) =>
            string.Join(" / ", modes.Select(mode => $"{mode.DisplayName()} (-m {mode.Number()})"));
    }
}