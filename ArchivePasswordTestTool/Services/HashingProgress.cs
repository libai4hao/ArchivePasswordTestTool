using System;
using System.Collections.Generic;
using System.IO;
using ArchivePasswordTestTool.Properties;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 启动阶段大文件哈希（归档身份 / 字典内容摘要）的可见进度（M15-3）。
    /// <para>
    /// 只在真实交互终端里显示进度条；重定向输出（脚本、CI、CLI 行为快照）保持原样，
    /// 不新增任何行，避免破坏既有输出契约。
    /// </para>
    /// </summary>
    internal static class HashingProgress
    {
        public static T Run<T>(string description, long totalBytes, Func<Action<long>, T> body)
        {
            if (totalBytes <= 0
                || Console.IsOutputRedirected
                || !AnsiConsole.Profile.Out.IsTerminal)
            {
                return body(_ => { });
            }

            T result = default!;
            ProgressFactory.Create().Start(ctx =>
            {
                var task = ctx.AddTask(description, maxValue: totalBytes);
                result = body(bytes =>
                {
                    task.Value = Math.Clamp(bytes, 0, totalBytes);
                    ConsoleTitle.ShowProgress(Resources.TitleAnalyzing, task.Value, task.MaxValue);
                });
                task.Value = totalBytes;
            });
            return result;
        }

        /// <summary>待哈希文件的总字节数；文件缺失/无权限时按 0 处理（调用方仍会走原始 fail-closed 路径）</summary>
        public static long TotalBytes(IEnumerable<string> paths)
        {
            long total = 0;
            try
            {
                foreach (string path in paths)
                {
                    var info = new FileInfo(path);
                    if (info.Exists)
                    {
                        total += Math.Max(0, info.Length);
                    }
                }
            }
            catch (Exception)
            {
                return 0;
            }

            return total;
        }
    }
}
