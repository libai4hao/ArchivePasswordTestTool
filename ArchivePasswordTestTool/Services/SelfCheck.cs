using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Properties;
using Spectre.Console;
using System.Globalization;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 自检快照。<see cref="DllPath"/> 是真实存在、已尝试加载的 7z.dll（没有则为 null）；
    /// <see cref="EmbeddedAvailable"/> 表示程序集里带着内嵌副本（尚未解压也算可用）。
    /// </summary>
    internal sealed record CheckEnvironment(
        string Version,
        string? DllPath,
        bool DllLoadable,
        bool EmbeddedAvailable,
        string EmbeddedCachePath,
        HashcatLocateResult Hashcat,
        int ProcessorCount,
        int ParallelismCap,
        string UiLanguage);

    /// <summary>
    /// <c>-Check</c> 自检：只报告运行环境，不测试任何压缩包、不写任何文件。
    /// <para>
    /// 输出用固定的 <c>[check]</c> 前缀，便于脚本 grep；内容本地化，但前缀不翻译
    /// （它是机器可读的契约，不是文案）。
    /// </para>
    /// <para>
    /// 缺 hashcat / 缺 7z.dll 都算「信息」而不是「失败」：自检能正常给出结论就返回 0，
    /// 否则 CI 与排障脚本无法区分「环境不完整」与「自检本身跑挂了」。
    /// </para>
    /// </summary>
    internal static class SelfCheck
    {
        /// <summary>参数里出现 -Check（大小写不敏感）</summary>
        public static bool IsRequested(string[] args) =>
            args.Any(arg => arg.Equals("-Check", StringComparison.OrdinalIgnoreCase));

        /// <summary>打印环境报告；自身不抛异常（异常让外层按 exit 1 处理）</summary>
        public static int Run(string[] args)
        {
            foreach (string line in BuildLines(Collect(args)))
            {
                AnsiConsole.WriteLine(line);
            }

            return 0;
        }

        /// <summary>采集环境（会真的加载一次 7z.dll、启动一次 hashcat，均为只读探测）</summary>
        internal static CheckEnvironment Collect(string[] args)
        {
            string? installed = SevenZip.LocateInstalledLibrary();
            string? dllPath = null;
            bool loadable = false;

            if (installed is not null)
            {
                dllPath = installed;
                loadable = SevenZip.CanLoad(installed);
            }

            if (dllPath is null && Arguments.StartupParametersCheck(args, "lib"))
            {
                string specified = Arguments.NormalizePath(Arguments.GetParameter(args, "lib", string.Empty));
                if (specified.Length > 0 && File.Exists(specified))
                {
                    dllPath = specified;
                    loadable = SevenZip.CanLoad(specified);
                }
            }

            return new CheckEnvironment(
                Program.VersionText,
                dllPath,
                loadable,
                EmbeddedSevenZip.IsAvailable,
                EmbeddedSevenZip.CacheDirectory,
                HashcatInstallLocator.Locate(),
                Environment.ProcessorCount,
                ParallelismLimit.Apply(Environment.ProcessorCount),
                CultureInfo.CurrentUICulture.Name is { Length: > 0 } name ? name : "invariant");
        }

        /// <summary>把快照渲染成固定行序的报告（纯函数，单测据此断言，不依赖控制台）</summary>
        internal static IReadOnlyList<string> BuildLines(CheckEnvironment environment)
        {
            var lines = new List<string>
            {
                Resources.CheckHeader,
                string.Format(Resources.CheckVersion, environment.Version),
            };

            if (environment.DllPath is { } dll)
            {
                lines.Add(string.Format(
                    environment.DllLoadable ? Resources.CheckSevenZipUsable : Resources.CheckSevenZipUnusable,
                    dll));
            }

            // dll 缺失或不可用时给出「下一步能用的那条路」：内嵌副本或安装引导
            if (environment.DllPath is null || !environment.DllLoadable)
            {
                lines.Add(environment.EmbeddedAvailable
                    ? string.Format(Resources.CheckSevenZipEmbedded, environment.EmbeddedCachePath)
                    : Resources.CheckSevenZipMissing);
            }

            if (environment.Hashcat is { Success: true, ExecutablePath: { } exePath, Version: { } version })
            {
                lines.Add(string.Format(
                    Resources.CheckHashcat, exePath, version, environment.Hashcat.FromCache ? "cache" : "manual"));
            }
            else
            {
                lines.Add(string.Format(Resources.CheckHashcatUnavailable, SingleLine(environment.Hashcat.Error ?? Resources.HashcatNotInstalled)));
            }

            lines.Add(string.Format(Resources.CheckCpu, environment.ProcessorCount, environment.ParallelismCap));
            lines.Add(string.Format(Resources.CheckLanguage, environment.UiLanguage));
            lines.Add(Resources.CheckDone);
            return lines;
        }

        /// <summary>外部命令的 stderr 尾部可能含换行：自检一行一条，压成单行</summary>
        private static string SingleLine(string text) =>
            text.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
    }
}
