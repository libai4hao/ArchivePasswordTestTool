using System.Text.Json;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 工作进程入口：无 UI，stdout 只输出协议行（握手 READY、批回复 JSON、启动/运行错误）。
    /// 实际的进程驱动、重投与超时由主进程 <see cref="MultiProcess"/> 负责。
    /// </summary>
    internal static class MultiProcessWorker
    {
        public static int RunWorker(string[] args)
        {
            // 非 header 加密时整个进程复用同一个探测上下文测密。
            // 进程退出会让 OS 收走句柄，但那是兜底而不是所有权：
            // 由本方法统一在出口释放（成功、失败、异常三条路径都要走到）
            ArchiveContext? sharedContext = null;

            try
            {
                string archivePath = Arguments.GetParameter(args, "F", "").Replace("\"", "");
                if (string.IsNullOrEmpty(archivePath))
                {
                    return FailStartup("Archive file not found.");
                }

                string? dllPath = SevenZip.LocateInstalledLibrary();
                string lib = Arguments.GetParameter(args, "lib", "").Replace("\"", "");
                if (!string.IsNullOrEmpty(lib))
                {
                    dllPath = lib;
                }

                if (string.IsNullOrEmpty(dllPath) || !File.Exists(dllPath))
                {
                    return FailStartup($"7z.dll not found: {lib}");
                }

                try
                {
                    SevenZipLibrary.GetShared(dllPath);
                }
                catch (Exception ex)
                {
                    return FailStartup($"Failed to initialize 7z.dll: {ex}");
                }

                // 打开归档探测信息。header 加密时无密码打开得到空文件列表的 info，
                // 但 IsHeaderEncryption 判定可靠，每个密码用带密码的临时上下文处理
                ArchiveInfo info;
                try
                {
                    var probe = new ArchiveContext(dllPath, archivePath, null);
                    info = probe.Info;
                    if (info.IsHeaderEncryption)
                    {
                        probe.Dispose();
                        sharedContext = null;
                    }
                    else
                    {
                        sharedContext = probe; // 非 header 加密：单上下文复用测密
                    }
                }
                catch (Exception ex)
                {
                    return FailStartup(ex.ToString());
                }

                var output = Console.Out;
                output.WriteLine(MultiProcessProtocol.ReadyMarker);
                output.Flush();

                string? line;
                while ((line = Console.ReadLine()) is not null)
                {
                    if (line == MultiProcessProtocol.StopMarker)
                    {
                        return 0;
                    }

                    if (line == MultiProcessProtocol.QuitMarker)
                    {
                        return 1;
                    }

                    List<string>? batch;
                    try
                    {
                        batch = JsonSerializer.Deserialize(line, WorkerJsonContext.Default.ListString);
                    }
                    catch (JsonException)
                    {
                        continue;
                    }

                    if (batch is null || batch.Count == 0)
                    {
                        continue;
                    }

                    int tested = 0;
                    string? found = null;

                    foreach (var password in batch)
                    {
                        bool ok;
                        try
                        {
                            if (sharedContext != null)
                            {
                                ok = sharedContext.TestPassword(password);
                            }
                            else
                            {
                                using var context = new ArchiveContext(dllPath, archivePath, password, info);
                                ok = context.TestPassword(password);
                            }
                        }
                        catch (ArchivePasswordException)
                        {
                            // 与进程内路径一致：密码错误（header/全加密包在 Open 阶段校验）
                            ok = false;
                        }

                        tested++;
                        if (ok)
                        {
                            found = password;
                            break;
                        }
                    }

                    MultiProcessProtocol.WriteReply(new WorkerBatchReply { Tested = tested, Found = found });
                    if (found is not null)
                    {
                        return 0;
                    }
                }

                return 1;
            }
            catch (Exception ex)
            {
                return FailStartup(ex.ToString());
            }
            finally
            {
                // header 加密分支在探测后已自行释放（sharedContext = null），这里不会重复
                sharedContext?.Dispose();
            }
        }

        private static int FailStartup(string message)
        {
            MultiProcessProtocol.WriteReply(new WorkerBatchReply { Error = message });
            return 2;
        }
    }
}
