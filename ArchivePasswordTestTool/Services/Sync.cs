using ArchivePasswordTestTool.Proof;
using ArchivePasswordTestTool.Properties;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 在线密码共享交互：查询（材料 id → 共享密码，置于队列优先测试）与回传（找到的密码共享给服务端）。
    /// 两个功能均为尽力而为：网络/服务端错误只给黄色提示，绝不阻断本地测试流程。
    /// 地址不是 HTTPS 且不是环回时会先提示一次明文传输风险。
    /// <para>
    /// 索引键是<b>验证材料算出的 id</b>，不是整文件哈希——所以这里拿到的是
    /// <see cref="ProofMaterial"/> 而不是一个十六进制串。材料由 Runner 在测试开始时提取并缓存。
    /// </para>
    /// 从 Runner 拆分，隔离在线服务交互职责。
    /// </summary>
    internal static class Sync
    {
        /// <summary>0 = 还没提示过明文传输风险，1 = 已提示（只提示一次，避免每包刷屏）</summary>
        private static int insecureTransportWarned;

        /// <summary>0 = 还没提示过「显式开启在线共享」，1 = 已提示（每进程只提示一次）</summary>
        private static int optInNoticeShown;

        /// <summary>
        /// 显式开启在线共享时在任务开始前提示一次：说明连到哪个地址、哪些开关会让什么数据出网。
        /// 未配置真实地址（仍是占位地址）时不打扰用户。
        /// </summary>
        public static void AnnounceOptIn(string url, bool query, bool report)
        {
            if (!query && !report)
            {
                return;
            }

            if (!IsConfigured(url))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref optInNoticeShown, 1, 0) != 0)
            {
                return;
            }

            Ui.WriteNote(string.Format(Resources.OnlineOptInNotice, url));
        }

        /// <summary>
        /// 在线服务是否已配置真实地址：默认值是占位地址（本机保留端口），
        /// 视为"未部署服务"。调用方用它决定是否值得为哈希去读整个压缩包。
        /// </summary>
        public static bool IsConfigured(string url)
        {
            return ServiceEndpoints.IsOnlineServiceConfigured(url);
        }

        /// <summary>
        /// 地址不是 HTTPS 且不是环回时，提示一次明文传输风险。
        /// 查询与回传两条路径都会先走这里：回传的密码是明文，提示必须发生在发送之前。
        /// </summary>
        public static void WarnIfInsecure(string url)
        {
            if (!OnlineService.ShouldWarnInsecure(url))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref insecureTransportWarned, 1, 0) != 0)
            {
                return;
            }

            Ui.WriteWarning(string.Format(Resources.OnlineInsecureTransport, url));
        }

        /// <summary>
        /// 向服务器查询 id 对应的共享密码：
        /// 无记录返回 null；网络/服务端错误打印黄色提示后返回 null，绝不阻断本地测试流程。
        /// <paramref name="authorized"/> 必须由调用方按显式 opt-in（<c>-OnlineLookup</c>）传入 true；
        /// 未授权时直接返回，保证任何路径都不会在用户未同意时发起网络请求。
        /// </summary>
        public static string? RequestOnlinePassword(string url, ProofMaterial material, bool authorized)
        {
            if (!authorized)
            {
                return null;
            }

            if (!OnlineService.IsSupportedUrl(url))
            {
                AnsiConsole.MarkupLine($"[yellow]{Ui.Escape(string.Format(Resources.OnlineInvalidUrl, url))}[/]");
                return null;
            }

            if (!IsConfigured(url))
            {
                // 默认地址是占位：明确提示未配置并跳过，避免对占位地址做无谓的网络等待
                AnsiConsole.MarkupLine($"[grey]{Resources.OnlineNotConfigured}[/]");
                return null;
            }

            WarnIfInsecure(url);

            try
            {
                AnsiConsole.MarkupLine(string.Format(Resources.OnlineQueryRequesting, material.Id));

                var password = OnlineService.QueryPassword(url, material.Id);

                if (string.IsNullOrEmpty(password))
                {
                    AnsiConsole.MarkupLine($"[grey]{Resources.OnlineQueryEmpty}[/]");
                    return null;
                }

                AnsiConsole.MarkupLine(Resources.OnlineQueryReceived);
                return password;
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[yellow]{string.Format(Resources.OnlineQueryFailed, Ui.Escape(ex.Message))}[/]");
                return null;
            }
        }

        /// <summary>
        /// 回传找到的 材料+密码（尽力而为）：网络/服务端错误只打印黄色提示。
        /// <paramref name="authorized"/> 必须由调用方按显式 opt-in（<c>-ShareFoundPassword</c>）传入 true；
        /// 回传会外发明文密码，未授权时直接返回，绝不发送。
        /// </summary>
        public static void ReportFoundPassword(string url, ProofMaterial material, string password, bool found, bool authorized)
        {
            if (!authorized)
            {
                return;
            }

            if (!OnlineService.IsSupportedUrl(url))
            {
                Ui.WriteWarning(string.Format(Resources.OnlineInvalidUrl, url));
                return;
            }

            if (!IsConfigured(url))
            {
                return;
            }

            WarnIfInsecure(url);

            try
            {
                AnsiConsole.MarkupLine(Resources.OnlineReportSending);

                // 生产参数下这一步要几十秒且吃掉 4 GiB 内存：先说明再停住，
                // 否则用户会以为程序卡死（这是本功能唯一一次长时间无输出的地方）
                AnsiConsole.MarkupLine($"[grey]{Resources.OnlinePowComputing}[/]");

                string? serverId = OnlineService.ReportPassword(url, material, password, found);

                // 服务端重算的 id 与本地不同：两端规范化实现已经漂移，必须让用户看见——
                // 否则表现只是"查不中"，永远发现不了
                if (!string.IsNullOrEmpty(serverId) && serverId != material.Id)
                {
                    Ui.WriteWarning(string.Format(Resources.OnlineIdMismatch, serverId));
                    return;
                }

                AnsiConsole.MarkupLine(Resources.OnlineReportDone);
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[yellow]{string.Format(Resources.OnlineReportFailed, Ui.Escape(ex.Message))}[/]");
            }
        }
    }
}
