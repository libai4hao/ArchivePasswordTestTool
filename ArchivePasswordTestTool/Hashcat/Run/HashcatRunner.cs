using System.Diagnostics;
using System.Globalization;
using System.Text;
using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool.Hashcat
{
    /// <summary>
    /// 调用 hashcat 跑一次字典攻击，并把它的输出翻译成结果。
    /// <para>
    /// <b>本类只负责「调用 + 读结果」</b>：hash 与字典由 <see cref="HashcatPreparation"/> 准备，
    /// hashcat 的获取由 <see cref="HashcatInstaller"/> 负责。命中之后要不要用 7-Zip 复核是调用方的策略。
    /// </para>
    /// <para>
    /// 必须守住的细节（全部来自实测）：
    /// <list type="bullet">
    /// <item><b>工作目录必须是 hashcat 所在目录</b>：它按相对路径找 <c>modules/</c> 与 <c>OpenCL/</c>，换个 cwd 就报找不到模块。</item>
    /// <item><b>重定向 stdin 并立即关闭</b>：无控制台句柄时 hashcat 会卡死在初始化（进程存活、CPU 不增长）。</item>
    /// <item><b>stdout 与 stderr 必须并行异步读，而且分隔符不只换行</b>：两条流各自 4 KB 缓冲，串行读会双方互等而死锁；
    /// 且定时状态是用 <c>\r</c> 回行首覆写的（实测 9 秒运行有 119 个 CR、95 个 LF），按行读会把整段运行的状态块积成一坨。</item>
    /// <item><b>potfile 与 outfile 都指向临时目录</b>：默认 potfile 在用户主目录，一次污染会永久改变该用户后续所有 hashcat 行为。</item>
    /// <item><b>进度用 <c>--status-json</c> 读，不解析人类可读的状态屏</b>：状态屏是给人看的，字段顺序、列宽与字段名都在版本之间变过；
    /// JSON 是机器接口，实测给出 <c>status</c>（5 = 已穷尽、6 = 已破解）、<c>progress</c>（<c>[已试, 总数]</c>）与
    /// <c>devices[].speed</c>（每秒候选数）。该选项由 hashcat 8.1.0 起提供，本项目只支持带它的版本。</item>
    /// <item><b>退出码只有 0/1 能当「跑完了」</b>：2 中止、3 checkpoint、4 显存/运行错误、255 错误，都必须如实上报而不是当成「没找到」。</item>
    /// </list>
    /// </para>
    /// </summary>
    internal static class HashcatRunner
    {
        /// <summary>状态轮询间隔（秒）。太密会让 hashcat 自己的进度输出成为瓶颈。</summary>
        private const int StatusTimerSeconds = 2;
        /// <summary>单行缓冲上限（字符）。状态块通常一两 KB；超长只可能是异常输入。</summary>
        private const int MaxLineLength = 64 * 1024;

        /// <summary>没有显式超时时，等待进程退出的兜底上限</summary>
        private static readonly TimeSpan HardTimeout = TimeSpan.FromHours(6);

        /// <summary>
        /// 运行一次字典攻击。
        /// </summary>
        /// <param name="executablePath"><c>hashcat.exe</c> 的绝对路径</param>
        /// <param name="inputs">已准备好的 hash 文件、字典、模式</param>
        /// <param name="onProgress">进度回调（每 <see cref="StatusTimerSeconds"/> 秒一次，可为空）</param>
        /// <param name="token">取消令牌；取消时终止整棵进程树并返回 <see cref="HashcatRunStatus.Aborted"/></param>
        public static HashcatRunResult Run(
            string executablePath,
            HashcatInputs inputs,
            Action<HashcatProgress>? onProgress = null,
            CancellationToken token = default)
        {
            DateTime started = DateTime.UtcNow;
            string workDirectory = Path.Combine(Path.GetTempPath(), $"ApttHashcat-{Guid.NewGuid():N}");
            Directory.CreateDirectory(workDirectory);

            try
            {
                return RunCore(executablePath, inputs, workDirectory, onProgress, token, started);
            }
            finally
            {
                TryDeleteDirectory(workDirectory);
            }
        }

        private static HashcatRunResult RunCore(
            string executablePath,
            HashcatInputs inputs,
            string workDirectory,
            Action<HashcatProgress>? onProgress,
            CancellationToken token,
            DateTime started)
        {
            string outfilePath = Path.Combine(workDirectory, "cracked.txt");
            string potfilePath = Path.Combine(workDirectory, "hashcat.potfile");

            var diagnostics = new Queue<string>();
            var status = new HashcatStatusAccumulator(diagnostics, onProgress);

            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,

                // hashcat 以自身目录为根查找 modules/ 与 OpenCL/，不能用调用方的 cwd
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            foreach (string argument in BuildArguments(inputs, outfilePath, potfilePath))
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = new Process { StartInfo = startInfo };

            try
            {
                if (!process.Start())
                {
                    return Failed(null, Resources.HashcatProcStartFailed, diagnostics, DateTime.UtcNow - started);
                }
            }
            catch (Exception ex)
            {
                // 典型原因：路径不对、被杀软拦截、缺少依赖 dll
                return Failed(null, ex.Message, diagnostics, DateTime.UtcNow - started);
            }

            // 无控制台句柄时 hashcat 会卡死在初始化；给一个立即关闭的 stdin 让它拿到 EOF
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // 进程已退出，无所谓
            }

            // 不能用 BeginOutputReadLine：定时状态是用 \r 回到行首覆写的，按行读会把整段
            // 运行期间的状态块全积在同一个“行”里，直到进程退出才交付——进度因此永远是 0%。
            Task outputPump = PumpAsync(process.StandardOutput, status.Feed);
            Task errorPump = PumpAsync(process.StandardError, status.FeedError);

            using CancellationTokenRegistration registration = token.Register(() =>
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // 已退出 / 无权限：忽略，退出码会说明结果
                }
            });

            try
            {
                if (!process.WaitForExit((int)HardTimeout.TotalMilliseconds))
                {
                    TryKill(process);
                    return Failed(null, string.Format(Resources.HashcatHardTimeout, HardTimeout.TotalHours.ToString("0", CultureInfo.InvariantCulture)), diagnostics, DateTime.UtcNow - started);
                }

                // 进程退出后再等读取任务收尾，否则可能丢掉最后一行（含错误原因）
                _ = Task.WaitAll([outputPump, errorPump], TimeSpan.FromSeconds(10));
            }
            catch (Exception ex)
            {
                return Failed(process.HasExited ? process.ExitCode : null, ex.Message, diagnostics, DateTime.UtcNow - started);
            }

            int exitCode = process.ExitCode;
            TimeSpan duration = DateTime.UtcNow - started;

            // 主动取消时进程是被我们杀掉的，退出码是平台相关值（Windows 上是 -1），
            // 不能落入「未预期退出码」分支——那是用户自己按了取消，不是故障
            if (token.IsCancellationRequested)
            {
                return Aborted(Resources.HashcatCancelled, exitCode, diagnostics, duration);
            }

            return exitCode switch
            {
                0 => Cracked(ReadPassword(outfilePath), exitCode, diagnostics, duration),
                1 => new HashcatRunResult
                {
                    Status = HashcatRunStatus.Exhausted,
                    ExitCode = exitCode,
                    Duration = duration,
                    Diagnostics = [.. diagnostics],
                },
                2 => Aborted(Resources.HashcatAbortedSignal, exitCode, diagnostics, duration),
                3 => Aborted(Resources.HashcatAbortedCheckpoint, exitCode, diagnostics, duration),
                4 => Failed(exitCode, Resources.HashcatRuntimeError, diagnostics, duration),
                255 => Failed(exitCode, string.Format(Resources.HashcatReportedError, status.LastError()), diagnostics, duration),
                _ => Failed(exitCode, string.Format(Resources.HashcatUnexpectedExit, exitCode.ToString(CultureInfo.InvariantCulture)), diagnostics, duration),
            };
        }

        /// <summary>组装命令行。顺序无关，但保持与文档 §9 一致便于人工复核。</summary>
        internal static IReadOnlyList<string> BuildArguments(
            HashcatInputs inputs,
            string outfilePath,
            string potfilePath)
        {
            var args = new List<string>();

            args.Add("-m");
            args.Add(inputs.Mode.Number().ToString(CultureInfo.InvariantCulture));

            if (inputs.Attack == HashcatAttackKind.Mask)
            {
                args.Add("-a");
                args.Add("3");

                if (inputs.CustomCharsets is { } sets)
                {
                    for (int i = 0; i < 4 && i < sets.Count; i++)
                    {
                        if (!string.IsNullOrEmpty(sets[i]))
                        {
                            args.Add($"-{i + 1}");
                            args.Add(sets[i]);
                        }
                    }
                }
            }
            else
            {
                args.Add("-a");
                args.Add("0");
            }

            // potfile 必须留在临时目录：默认在用户主目录，污染后会影响该用户后续所有 hashcat 使用
            args.Add("--potfile-path");
            args.Add(potfilePath);

            args.Add("--outfile");
            args.Add(outfilePath);

            // 2 = 纯密码（不带 hash 前缀），避免再切一次 ':'（密码本身可能含冒号）
            args.Add("--outfile-format");
            args.Add("2");

            args.Add("--status");
            args.Add("--status-timer");
            args.Add(StatusTimerSeconds.ToString(CultureInfo.InvariantCulture));

            // 机器可读的状态块：不解析人类可读的状态屏（字段顺序与列宽随版本变）
            args.Add("--status-json");

            // 不写 restore 文件（它默认落在 cwd，也就是 hashcat 安装目录）
            args.Add("--restore-disable");

            // 同理，hashcat.log 也默认写在 cwd。缓存目录是共享的、可能被用户长期保留，
            // 不该因为跑过几次就多出一份记录运行时间与设备信息的日志（实测确认会写）。
            args.Add("--logfile-disable");

            if (inputs.Attack == HashcatAttackKind.Mask)
            {
                if (inputs.Mask is not { Length: > 0 } mask)
                {
                    throw new InvalidOperationException("Mask attack requires a mask.");
                }

                args.Add(inputs.HashFilePath);
                args.Add(mask);
                return args;
            }

            if (inputs.DictionaryPath is not { Length: > 0 } dictionary)
            {
                throw new InvalidOperationException("Dictionary attack requires a dictionary path.");
            }

            if (inputs.EncodingFrom is { Length: > 0 } encodingFrom)
            {
                args.Add("--encoding-from");
                args.Add(encodingFrom);
                args.Add("--encoding-to");
                args.Add("utf-8");
            }

            args.Add(inputs.HashFilePath);
            args.Add(dictionary);
            return args;
        }

        /// <summary>读 outfile 的第一行作为密码；空文件说明「退出码 0 但没有产出」，不能报成功</summary>
        private static string? ReadPassword(string outfilePath)
        {
            if (!File.Exists(outfilePath))
            {
                return null;
            }

            foreach (string line in File.ReadLines(outfilePath))
            {
                string password = line.TrimEnd('\r', '\n');
                if (password.Length > 0)
                {
                    return password;
                }
            }

            return null;
        }

        private static HashcatRunResult Cracked(
            string? password,
            int exitCode,
            Queue<string> diagnostics,
            TimeSpan duration)
        {
            if (password is null)
            {
                // 退出码 0 但 outfile 是空的：hashcat 自己认为命中了，我们却拿不到密码。
                // 当成失败而不是「已破解」，否则上层会拿着 null 去复核
                return new HashcatRunResult
                {
                    Status = HashcatRunStatus.Failed,
                    ExitCode = exitCode,
                    Error = Resources.HashcatNoPasswordInOutfile,
                    Duration = duration,
                    Diagnostics = [.. diagnostics],
                };
            }

            return new HashcatRunResult
            {
                Status = HashcatRunStatus.Cracked,
                Password = password,
                ExitCode = exitCode,
                Duration = duration,
                Diagnostics = [.. diagnostics],
            };
        }

        private static HashcatRunResult Aborted(
            string error,
            int exitCode,
            Queue<string> diagnostics,
            TimeSpan duration) =>
            new()
            {
                Status = HashcatRunStatus.Aborted,
                ExitCode = exitCode,
                Error = error,
                Duration = duration,
                Diagnostics = [.. diagnostics],
            };

        private static HashcatRunResult Failed(
            int? exitCode,
            string error,
            Queue<string> diagnostics,
            TimeSpan duration) =>
            new()
            {
                Status = HashcatRunStatus.Failed,
                ExitCode = exitCode,
                Error = error,
                Duration = duration,
                Diagnostics = [.. diagnostics],
            };

        /// <summary>
        /// 持续读取一个文本流，按 <c>\r</c> 与 <c>\n</c> 双重分隔符切行。
        /// <para>
        /// 为什么不能直接用 <see cref="Process.BeginOutputReadLine"/>：hashcat 的定时状态是用
        /// <c>\r</c> 回到行首覆写的（实测 9 秒运行的 stdout 里有 119 个 CR、95 个 LF），
        /// 按「换行」读会把整段运行期间的状态块积在同一个逻辑行里，直到进程退出才交付。
        /// </para>
        /// <para>
        /// 单行长度设了上限：异常输入（例如把整个归档当字典）不应把内存吃光。
        /// </para>
        /// </summary>
        private static Task PumpAsync(StreamReader reader, Action<string> onLine)
        {
            return Task.Run(async () =>
            {
                char[] buffer = new char[4096];
                var current = new StringBuilder();

                while (true)
                {
                    int read;
                    try
                    {
                        read = await reader.ReadAsync(buffer).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // 进程被杀时读取会中断：把已读到的部分交出去就够了
                        break;
                    }

                    if (read <= 0)
                    {
                        break;
                    }

                    for (int i = 0; i < read; i++)
                    {
                        char character = buffer[i];
                        if (character is '\r' or '\n')
                        {
                            if (current.Length > 0)
                            {
                                onLine(current.ToString());
                                _ = current.Clear();
                            }

                            continue;
                        }

                        if (current.Length >= MaxLineLength)
                        {
                            // 超长行（不是状态块）：截断并立即交出去，不无限累积
                            onLine(current.ToString());
                            _ = current.Clear();
                        }

                        _ = current.Append(character);
                    }
                }

                if (current.Length > 0)
                {
                    onLine(current.ToString());
                }
            });
        }

        private static void TryKill(Process process)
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
        /// <summary>
        /// 尝试把一行 stdout 解析成状态快照（兼容入口；实现见 <see cref="HashcatStatusParser"/>）。
        /// </summary>
        internal static bool TryParseStatusJson(string line, out HashcatStatusSnapshot snapshot) =>
            HashcatStatusParser.TryParseStatusJson(line, out snapshot);
    }
}

