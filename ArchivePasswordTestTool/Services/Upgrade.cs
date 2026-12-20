using ArchivePasswordTestTool.Properties;
using Spectre.Console;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 版本更新检查：通过 GitHub Releases API 获取最新版本（tag 格式 "x.y.z-Type"），
    /// 比当前版本新时提示并可选打开发布页。
    /// <para>
    /// 两个独立状态，各管一件事：
    /// <list type="bullet">
    /// <item><c>lastCheckUpgrade</c> —— 网络请求节流，1 小时一次</item>
    /// <item><c>lastNotifiedVersion</c> —— 已提示过的版本，保证同一版本只提示一次</item>
    /// </list>
    /// 早期实现只用「24 小时节流」一个状态，导致发布紧跟在上次检查之后时，
    /// 用户要整整一天才可能看到提示（实测被用户撞到）。缩短节流 + 每版本只提示一次，
    /// 才能既及时又不骚扰。
    /// </para>
    /// </summary>
    internal static partial class Upgrade
    {
        /// <summary>
        /// 自更新的数据源必须是**本仓库**（fork），不能是 dawn-lc 上游。
        /// <para>
        /// 本项目是 <c>dawn-lc/ArchivePasswordTestTool</c> 的 fork，两者版本号同处一条数字线上。
        /// 指向上游时，fork 构建一旦检查到上游更高的 tag（如 2.9.x），
        /// 就会在本次测试结束时把自己替换成上游 exe——fork 独有的能力（候选生成、
        /// 回退阶梯、自动解压等）会当场消失，且用户看不到任何报错。
        /// 上游仓库链接只作为署名保留在 <c>AppHomePage</c> 资源里。
        /// </para>
        /// </summary>
        internal const string RepoSlug = "libai4hao/ArchivePasswordTestTool";

        private const string RepoUrl = $"https://api.github.com/repos/{RepoSlug}/releases/latest";
        private const string ReleasesPageUrl = $"https://github.com/{RepoSlug}/releases/latest";
        private const string ConfigFolderName = "ArchivePasswordTestTool";
        private const string ConfigFileName = "config.json";

        /// <summary>禁用启动检查的环境变量（设为 1 即完全跳过）</summary>
        private const string DisableEnvVar = "APTT_NO_UPGRADE_CHECK";

        /// <summary>
        /// GitHub Release 资产摘要的算法前缀：API 的 <c>digest</c> 字段形如 <c>sha256:hex</c>。
        /// </summary>
        private const string Sha256DigestPrefix = "sha256:";

        /// <summary>
        /// 网络请求节流间隔。取 1 小时而非 24 小时：GitHub 未认证配额是 60 次/小时，
        /// 一小时一次远在限额内，同时保证新版本发布后最多 1 小时就能被发现。
        /// </summary>
        private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);

        /// <summary>
        /// 后台检查的等待上限。后台请求需要 1~2 秒，而快速测试（前几个密码就命中）
        /// 往往几百毫秒就结束；不等待会导致更新提示几乎永远来不及展示。
        /// </summary>
        private static readonly TimeSpan CompletionGrace = TimeSpan.FromSeconds(3);

        /// <summary>
        /// 下载单文件版本的超时。12MB 在慢速网络上可能要几分钟，
        /// 与检查请求的 10 秒不可共用同一个值。
        /// </summary>

        /// <summary>
        /// 后台任务的产出：检查结果（可能为 null）+ 是否已把更新下好。
        /// 下载放在同一个后台任务里，与用户输入、测密全程并行——
        /// 晚到测试结束才下载，短测试会让用户白等一整个下载窗口，长测试则把 12MB 堆到退出前。
        /// </summary>
        private sealed record BackgroundOutcome(UpgradeCheckResult? Check, bool Downloaded);

        /// <summary>后台进行中的检查+下载（null 表示本次启动无需检查）</summary>
        private static Task<BackgroundOutcome>? pendingCheck;

        /// <summary>
        /// 配置文件放在用户本地应用数据目录：原先用相对路径写在当前工作目录，
        /// 从不同目录启动就会到处生成 config.json。
        /// </summary>
        private static string ConfigFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ConfigFolderName,
            ConfigFileName);

        /// <summary>
        /// 是否到该发起网络检查的时间（纯函数，便于单测）。
        /// </summary>
        internal static bool IsCheckDue(DateTime lastCheck, DateTime now) =>
            now - lastCheck >= CheckInterval;

        /// <summary>
        /// 是否应当向用户提示更新（纯函数，便于单测）：
        /// 线上 tag 确实更新，且与上次已提示过的版本不同。
        /// </summary>
        internal static bool ShouldPrompt(
            string? latestTag,
            int[] currentVersion,
            string currentVersionType,
            string? lastNotifiedVersion)
        {
            if (string.IsNullOrWhiteSpace(latestTag))
            {
                return false;
            }

            if (string.Equals(latestTag, lastNotifiedVersion, StringComparison.OrdinalIgnoreCase))
            {
                // 同一版本已提示过：不重复骚扰（这是把请求节流缩短到 1 小时的前提）
                return false;
            }

            return IsNewerVersion(latestTag, currentVersion, currentVersionType);
        }

        /// <summary>
        /// 启动时调用：距上次**尝试**满 1 小时才在后台发起检查（不阻塞、不打印）。
        /// 时间戳在本次尝试时就写入（无论成败），用于约束重试频率——
        /// 否则离线用户每次启动都要白等一个等待窗口。
        /// </summary>
        public static void StartBackgroundCheck()
        {
            try
            {
                if (Environment.GetEnvironmentVariable(DisableEnvVar) == "1")
                {
                    return;
                }

                // 0.0.0 是未注入版本号的本地开发构建（见 Program.Version）：
                // 它必然「旧于」任何线上发布版，检查只会产生无意义的更新提示
                if (IsDevelopmentBuild())
                {
                    return;
                }

                var config = LoadConfig();
                if (!IsCheckDue(config.LastCheckUpgrade, DateTime.Now))
                {
                    return;
                }

                // 记录本次尝试（保留已提示版本），失败也会被节流 1 小时
                config.LastCheckUpgrade = DateTime.Now;
                SaveConfig(config);

                pendingCheck = Task.Run(CheckAndDownload);
            }
            catch
            {
                // 尽力而为：读配置失败等一律跳过
                pendingCheck = null;
            }
        }

        /// <summary>
        /// 后台任务的执行体：查最新版本；确认有更新且当前环境允许自动更新时，顺手把包下好。
        /// <para>
        /// 全程**静默**：此刻测密界面正在刷新（Spectre Live 区），任何控制台输出都会撕裂画面。
        /// 成败只通过返回值的 <see cref="BackgroundOutcome.Downloaded"/> 交给主线程去说。
        /// </para>
        /// <para>
        /// 门户条件与 <see cref="CompleteBackgroundCheck"/> 保持一致（同一版本只处置一次、
        /// 重定向不下、未认证通道/无摘要不自动替换）：后台先自查一遍，是为了不在
        /// 「本不该自动更新」的情况下白下 12MB。
        /// </para>
        /// </summary>
        private static BackgroundOutcome CheckAndDownload()
        {
            UpgradeCheckResult? check = FetchLatestRelease();

            try
            {
                if (check?.Info is null)
                {
                    return new BackgroundOutcome(check, false);
                }

                var info = check.Info;
                var config = LoadConfig();

                if (!ShouldPrompt(info.TagName, Program.Version, Program.VersionType, config.LastNotifiedVersion)
                    || Console.IsInputRedirected
                    || !CanAutoUpdate(check.Authenticated, info.MainAsset))
                {
                    return new BackgroundOutcome(check, false);
                }

                return new BackgroundOutcome(check, DownloadPendingUpdate(info, silent: true));
            }
            catch
            {
                // 尽力而为：下载/校验的任何失败都只表示「没下好」，主线程会退回提示路径
                return new BackgroundOutcome(check, false);
            }
        }

        /// <summary>
        /// 测试结束后调用：消费后台结果并（视情况）提示更新。
        /// <para>
        /// 后台请求需要 1~2 秒，而快速测试（前几个密码就命中）往往几百毫秒就结束——
        /// 若「未完成就放弃」，更新提示几乎永远不会出现。
        /// 因此给一个有上限的等待窗口：此时测试结果面板已输出完毕，用户正在阅读结果，
        /// 短暂等待无感。重定向场景不等待（无人值守，纯属浪费）。
        /// </para>
        /// </summary>
        public static void CompleteBackgroundCheck()
        {
            // 取走任务：本方法在批处理循环内与 finally 两处都会被调用，
            // 只允许真正消费一次。用 Interlocked 取走取代「普通读 + 置空」，
            // 语义从「靠置空隐式幂等」变成「谁取到谁负责」，并发调用也不会双触发
            var task = Interlocked.Exchange(ref pendingCheck, null);

            if (task is null)
            {
                return;
            }

            if (!task.IsCompleted && !Console.IsInputRedirected)
            {
                try
                {
                    task.Wait(CompletionGrace);
                }
                catch
                {
                    // 任务内异常由下面的 IsCompletedSuccessfully 统一处理；
                    // 此处若让异常逃逸会中断调用方的 finally，连带跳过"保存测试结果"确认
                }
            }

            if (!task.IsCompletedSuccessfully)
            {
                // 未完成或失败：不写 lastNotifiedVersion，下次（1 小时后）重试
                return;
            }

            try
            {
                var outcome = task.Result;
                if (outcome.Check?.Info is null)
                {
                    // 请求失败（网络故障、或 GitHub API 限流 403）
                    return;
                }

                var info = outcome.Check.Info;
                var config = LoadConfig();
                if (!ShouldPrompt(info.TagName, Program.Version, Program.VersionType, config.LastNotifiedVersion))
                {
                    return;
                }

                // 无人值守环境不下新版、也不提示：下载 12MB 无人消费，纯属浪费
                if (Console.IsInputRedirected)
                {
                    return;
                }

                if (outcome.Downloaded)
                {
                    // 包已在后台落盘：本次退出时就会替换并重启新版本，
                    // 因此措辞是「退出即生效」而不是「下次启动」
                    Ui.WriteWarning(string.Format(Resources.UpgradeReadyRestart, info.TagName));
                    config.LastNotifiedVersion = info.TagName;
                    SaveConfig(config);
                    return;
                }

                Ui.WriteWarning(string.Format(Resources.UpgradeAvailable, info.TagName));

                // 只有「元数据经认证 + 资产带摘要」才允许自动下载替换；否则只引导到发布页。
                // 「已提示」标记只在本次确实把事办完时落下：下载失败（目录只读、断网、
                // 校验不过）要留待 1 小时后重试，否则该版本会被永久跳过。
                bool handled = GuideToReleasesPage(outcome.Check.Authenticated, info);

                if (handled)
                {
                    config.LastNotifiedVersion = info.TagName;
                    SaveConfig(config);
                }
            }
            catch
            {
                // 尽力而为：任何失败静默跳过
            }
        }

        /// <summary>
        /// 资产是否带可验证的 sha256 摘要（GitHub Release API 的 <c>digest</c> 字段）。
        /// <para>
        /// 摘要只解决「下载内容是否被改写」，它自己也是从网络上拿到的——因此只有在元数据
        /// 经**认证通道**（标准 TLS）获取时才有意义。<see cref="CanAutoUpdate"/> 把这两个条件
        /// 绑在一起：空 SNI 通道（主机名不校验）拿到的摘要可以连同 exe 一起被伪造，
        /// 单看摘要等于没有校验。
        /// </para>
        /// </summary>
        internal static bool HasSha256Digest(UpgradeAsset asset) =>
            asset.Digest is { Length: > 0 } digest
            && digest.StartsWith(Sha256DigestPrefix, StringComparison.OrdinalIgnoreCase)
            && digest.Length > Sha256DigestPrefix.Length;

        /// <summary>
        /// 是否允许根据本次检查结果自动下载并替换自身。两个条件缺一不可：
        /// <list type="number">
        /// <item>元数据来自认证通道（标准 TLS：证书链与主机名都校验过）——否则 tag 与 digest
        /// 都可以被中间人伪造，摘要兜不住；</item>
        /// <item>资产带 sha256 摘要——否则同尺寸的任意 exe 都能通过大小检查。</item>
        /// </list>
        /// 不满足时只能提示「有新版本」并引导到发布页，不把自动执行权交出去。
        /// </summary>
        internal static bool CanAutoUpdate(bool metadataAuthenticated, UpgradeAsset? asset) =>
            metadataAuthenticated && asset is not null && HasSha256Digest(asset);

        /// <summary>
        /// 不能自动更新时的引导：说明原因（未认证通道 / 无摘要）并按需打开发布页。
        /// 打开的地址由 <see cref="ChooseReleasesUrl"/> 决定——未认证通道一律用硬编码的
        /// 发布页，**不采信响应里的 <c>html_url</c>**（那条通道连主机名都不校验）。
        /// 返回 true 表示该版本已处置完，调用方可以记下「已提示」。
        /// </summary>
        private static bool GuideToReleasesPage(bool metadataAuthenticated, UpgradeReleasesInfo info)
        {
            if (!metadataAuthenticated)
            {
                Ui.WriteWarning(string.Format(Resources.UpgradeUnverifiedChannel, info.TagName));
            }
            else if (info.MainAsset is not null)
            {
                // 信任边界：有 exe 但没有摘要就不自动替换自己。GitHub 会为 Release 资产
                // 提供 digest，缺失只出现在手工/早期 Release —— 宁可让用户多点一次
                Ui.WriteWarning(Resources.UpgradeAssetUnverified);
            }

            if (InteractivePrompts.ConfirmSingleKey(Resources.UpgradeOpenReleasesPrompt, defaultYes: true))
            {
                OpenReleasesPage(ChooseReleasesUrl(metadataAuthenticated, info.HtmlUrl));
            }

            return true;
        }

        /// <summary>
        /// 决定「打开发布页」实际使用的地址（纯函数，便于单测）。
        /// <para>
        /// <c>html_url</c> 与 tag、digest 来自**同一次响应**，因此它是否可信完全取决于那次
        /// 响应走的是哪条通道：空 SNI 通道不带域名、主机名不参与校验，中间人可以整段改写 JSON，
        /// 把 <c>html_url</c> 换成任意站点。此时提示文案说的是「请前往发布页手动下载」，
        /// 打开的就必须是我们自己写死的 <see cref="ReleasesPageUrl"/>——否则「去哪里下载」
        /// 的决定权就被交回给了能被篡改的一方（钓鱼页 / 任意 URL 跳转）。
        /// </para>
        /// <para>
        /// 认证通道下也只接受 **https 绝对地址**：<see cref="OpenReleasesPage"/> 走 ShellExecute，
        /// <c>file:</c>、UNC、自定义应用协议这类形态都不该被顺手执行。
        /// </para>
        /// </summary>
        internal static string ChooseReleasesUrl(bool metadataAuthenticated, string? htmlUrl)
        {
            if (metadataAuthenticated
                && !string.IsNullOrWhiteSpace(htmlUrl)
                && Uri.TryCreate(htmlUrl, UriKind.Absolute, out Uri? uri)
                && uri.Scheme == Uri.UriSchemeHttps)
            {
                return htmlUrl;
            }

            return ReleasesPageUrl;
        }

        /// <summary>
        /// 下载新版本到主程序旁，等待下次启动时替换。
        /// 单文件发布下 exe 运行期间无法自我覆盖，故必须分两次启动完成更新。
        /// 全程尽力而为：目录不可写、校验失败等只提示不阻断退出。
        /// <para>
        /// 调用方必须先用 <see cref="CanAutoUpdate"/> 把住闸门（元数据已认证 + 资产带摘要）；
        /// 这里再挡一次是防御性回归保护，不是可放宽的降级路径。
        /// </para>
        /// </summary>
        /// <returns>
        /// 是否已「处置完」该版本（下载成功）。返回 <see langword="false"/> 时调用方
        /// 不记已提示标记，下个周期会重试。
        /// </returns>
        /// <param name="silent">
        /// 为 <see langword="true"/> 时不往控制台写任何东西（后台任务调用）。
        /// 后台下载与 Spectre 的 Live 区并行，此时输出会撕裂画面，且成功提示本身
        /// 也要等测试结束才有意义（由 <see cref="CompleteBackgroundCheck"/> 说）。
        /// </param>
        private static bool DownloadPendingUpdate(UpgradeReleasesInfo info, bool silent = false)
        {
            UpgradeAsset? asset = info.MainAsset;
            if (asset is null || !HasSha256Digest(asset))
            {
                return false;
            }

            try
            {
                // 先下到临时名，校验通过才改成 .new：避免半截文件在下个启动被当成有效更新
                string downloading = PendingUpdate.DownloadingPath;
                PendingUpdate.TryDelete(downloading);

                if (!silent)
                {
                    AnsiConsole.MarkupLine($"[grey]{Markup.Escape(Resources.UpgradeDownloading)}[/]");
                }

                DownloadFile(asset, downloading);

                string digest = VerifyDownload(downloading, asset);

                PendingUpdate.TryDelete(PendingUpdate.ReadyPath);
                PendingUpdate.TryDelete(PendingUpdate.ReadyDigestPath);

                // 先写旁车再改名：旁车落不下来就不该把文件升级成「待应用」，
                // 否则下次启动会因缺旁车判为不可信、白删一次
                PendingUpdate.WriteDigest(PendingUpdate.ReadyDigestPath, digest);
                File.Move(downloading, PendingUpdate.ReadyPath);

                if (!silent)
                {
                    Ui.WriteWarning(Resources.UpgradeReadyForNextLaunch);
                }

                return true;
            }
            catch (Exception ex)
            {
                // 目录只读（如装在 Program Files）、磁盘满、网络中断、校验失败等：提示后正常退出
                PendingUpdate.TryDelete(PendingUpdate.DownloadingPath);
                PendingUpdate.TryDelete(PendingUpdate.ReadyDigestPath);

                if (!silent)
                {
                    Ui.WriteWarning(string.Format(Resources.UpgradeDownloadFailed, ex.Message));
                }

                return false;
            }
        }

        /// <summary>
        /// 校验下载文件：比对 GitHub 提供的 digest（sha256）与大小。
        /// 不通过即抛异常——失败原因直接进入提示文案，无需另设返回值。
        /// <para>
        /// 没有摘要的文件一律拒绝：此处是下载后的最后一道闸，不再提供「只信大小」的
        /// 降级路径（下载前已由 <see cref="HasSha256Digest"/> 拦下，这里防的是绕过与回归）。
        /// </para>
        /// </summary>
        /// <returns>实际算出的 sha256（大写十六进制），供调用方落旁车，避免再算一遍 12MB</returns>
        internal static string VerifyDownload(string filePath, UpgradeAsset asset)
        {
            var file = new FileInfo(filePath);
            if (!file.Exists || file.Length == 0)
            {
                throw new InvalidDataException("downloaded file is empty");
            }

            if (asset.Size > 0 && file.Length != asset.Size)
            {
                throw new InvalidDataException($"size mismatch: expected {asset.Size}, got {file.Length}");
            }

            if (!HasSha256Digest(asset))
            {
                throw new InvalidDataException("release asset has no sha256 digest");
            }

            using var stream = File.OpenRead(filePath);
            string actual = Convert.ToHexString(SHA256.HashData(stream));
            string expected = asset.Digest![Sha256DigestPrefix.Length..];

            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("sha256 mismatch");
            }

            return actual;
        }

        /// <summary>
        /// 是否为本地开发构建（未注入版本号，见 Program.VersionType）。
        /// 这类构建必然「旧于」任何线上发布版，检查只会产生无意义的更新提示。
        /// 判定依据是显式的版本类型标记而非「版本号是否为 0」：后者在版本元数据
        /// 意外缺失时会把发布版误判成开发版，从而静默关闭更新检查
        /// （CI 的发布产物实测会断言版本号，元数据丢失在流水线即暴露）。
        /// </summary>
        private static bool IsDevelopmentBuild() =>
            string.Equals(Program.VersionType, Program.DevelopmentVersionType, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 获取最新 Release：**先用标准 TLS**（证书链与主机名一起校验），失败再退回空 SNI
        /// （规避按域名嗅探阻断的中间设备），但把这种结果标记为「未认证」——
        /// 它只能用来提示有新版本，不能作为自动替换自己的依据。
        /// </summary>
        private static UpgradeCheckResult? FetchLatestRelease()
        {
            try
            {
                if (FetchLatestRelease(useEmptySni: false) is { } authenticated)
                {
                    return new UpgradeCheckResult(authenticated, Authenticated: true);
                }
            }
            catch
            {
                // 标准 TLS 失败（DNS/连接/证书链问题）→ 退回空 SNI，降级为「仅提示」
            }

            try
            {
                return FetchLatestRelease(useEmptySni: true) is { } discovered
                    ? new UpgradeCheckResult(discovered, Authenticated: false)
                    : null;
            }
            catch
            {
                return null;
            }
        }



        /// <summary>用系统默认浏览器打开发布页；失败仅提示</summary>
        private static void OpenReleasesPage(string url)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Ui.WriteError(string.Format(Resources.OpenBrowserFailed, ex.Message));
            }
        }

        private static UpgradeConfig LoadConfig()
        {
            try
            {
                string path = ConfigFilePath;
                if (File.Exists(path))
                {
                    var config = JsonSerializer.Deserialize(File.ReadAllText(path), UpgradeJsonContext.Default.UpgradeConfig);
                    if (config is not null)
                    {
                        return config;
                    }
                }
            }
            catch
            {
                // 配置损坏视为首次运行
            }

            return new UpgradeConfig();
        }

        private static void SaveConfig(UpgradeConfig config)
        {
            try
            {
                string path = ConfigFilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(config, UpgradeJsonContext.Default.UpgradeConfig));
            }
            catch
            {
                // 只读/无权限等场景静默（下次启动会重查一次，可接受）
            }
        }


        /// <summary>判断 tag 版本是否比当前版本新（兼容入口；实现见 <see cref="UpgradeVersion"/>）。</summary>
        internal static bool IsNewerVersion(string tagName, int[] currentVersion, string currentVersionType) =>
            UpgradeVersion.IsNewerVersion(tagName, currentVersion, currentVersionType);
    }
}
