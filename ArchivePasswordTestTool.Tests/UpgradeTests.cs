using System.Security.Cryptography;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 更新检查纯函数单测（无网络）：版本比较（tag 格式 "x.y.z-Type"）、
/// 请求节流判定、每版本只提示一次的判定，以及待应用更新的落盘约定契约。
/// </summary>
public class UpgradeTests
{
    [Theory]
    [InlineData("2.0.1-Release", true)]                       // 补丁号更高
    [InlineData("2.1.0-Release", true)]                       // 次版本号更高
    [InlineData("3.0.0-Release", true)]                       // 主版本号更高
    [InlineData("v2.1.0-Release", true)]                      // v 前缀剥离
    [InlineData("2.0.0", false)]                              // 无类型段，当前 release 平级
    [InlineData("2.0.0-Release", false)]                      // 完全相同
    [InlineData("1.9.9-Release", false)]                      // 更低
    [InlineData("2.0.0-Fixpush", true)]                       // 同版本号，热修类型更高 → 提示
    public void IsNewerVersionComparesNumbersAndType(string tag, bool expected)
    {
        Assert.Equal(expected, Upgrade.IsNewerVersion(tag, [2, 0, 0], "Release"));
    }

    [Fact]
    public void IsNewerVersionUsesTypeHierarchyForSameVersion()
    {
        // 同版本号：类型等级 fixpush > final > release > preview > beta > alpha > test
        Assert.True(Upgrade.IsNewerVersion("2.0.0-Fixpush", [2, 0, 0], "Preview"));
        Assert.False(Upgrade.IsNewerVersion("2.0.0-Beta", [2, 0, 0], "Preview"));
        Assert.True(Upgrade.IsNewerVersion("2.0.0-Final", [2, 0, 0], "Preview"));
    }

    [Theory]
    [InlineData("2.0.0.1-Release", false)]                    // 段数不一致，保守不提示
    [InlineData("not-a-version", false)]                      // 无法解析
    [InlineData("", false)]                                   // 空串
    public void IsNewerVersionIsConservativeOnInvalidTags(string tag, bool expected)
    {
        Assert.Equal(expected, Upgrade.IsNewerVersion(tag, [2, 0, 0], "Release"));
    }

    [Fact]
    public void IsNewerVersionTreatsUnknownTypeAsLowest()
    {
        // 未识别的类型按最低档：任何识别类型都更新（宁可信其有）
        Assert.True(Upgrade.IsNewerVersion("2.0.0-Whatever", [2, 0, 0], "Release"));
    }

    [Fact]
    public void IsNewerVersionMatchesRealGitHubTag()
    {
        // 仓库实际最新 Release tag 形如 "1.5.8-Release"
        Assert.True(Upgrade.IsNewerVersion("1.5.8-Release", [1, 0, 0], "Release"));
        Assert.False(Upgrade.IsNewerVersion("1.5.8-Release", [2, 0, 0], "Release"));
    }

    /// <summary>
    /// 更新提示必须先于本轮结束时的阻塞式确认（打开报告、下一轮询问）被消费。
    /// 用户若停在那里或直接关窗口，排在后面的更新提示就再也没机会出现——
    /// 这是实际被用户撞到的问题。批量编排把该顺序固定在 BatchRunner。
    /// </summary>
    [Fact]
    public void UpdatePromptIsConsumedBeforePostBatchConfirmation()
    {
        string batchRunnerPath = Path.Combine(
            TestPaths.RepoRoot, "ArchivePasswordTestTool", "Services", "BatchRunner.cs");
        string source = File.ReadAllText(batchRunnerPath);

        int updateIndex = source.IndexOf("Upgrade.CompleteBackgroundCheck()", StringComparison.Ordinal);
        int openIndex = source.IndexOf("ResultsWriter.OfferOpen(", StringComparison.Ordinal);
        int nextRoundIndex = source.IndexOf("Resources.BatchNextRoundPrompt", StringComparison.Ordinal);

        Assert.True(updateIndex >= 0, "BatchRunner.cs 中未找到 Upgrade.CompleteBackgroundCheck() 调用");
        Assert.True(openIndex >= 0, "BatchRunner.cs 中未找到 ResultsWriter.OfferOpen 调用");
        Assert.True(nextRoundIndex >= 0, "BatchRunner.cs 中未找到下一轮询问");
        Assert.True(
            updateIndex < openIndex,
            "更新提示必须排在打开报告确认之前，否则用户卡在确认时看不到更新提示");
        Assert.True(
            updateIndex < nextRoundIndex,
            "更新提示必须排在下一轮询问之前，否则用户直接关窗口时看不到更新提示");
    }

    /// <summary>
    /// 请求节流 1 小时：既避免每次启动都打 GitHub（未认证配额 60 次/小时），
    /// 又保证新版本发布后最多 1 小时就能被发现——早期 24 小时节流会让
    /// 「发布紧跟上次检查」的用户整整一天看不到提示。
    /// </summary>
    [Fact]
    public void CheckIsDueAfterOneHour()
    {
        var now = new DateTime(2025, 1, 1, 12, 0, 0);

        Assert.True(Upgrade.IsCheckDue(now.AddHours(-1), now));
        Assert.True(Upgrade.IsCheckDue(now.AddDays(-3), now));
        Assert.False(Upgrade.IsCheckDue(now.AddMinutes(-59), now));
        Assert.False(Upgrade.IsCheckDue(now, now));
    }

    [Fact]
    public void FirstRunIsAlwaysDue()
    {
        // DateTime.MinValue 是「从未检查过」的初始值
        Assert.True(Upgrade.IsCheckDue(DateTime.MinValue, DateTime.Now));
    }

    [Fact]
    public void ShouldPromptSkipsVersionAlreadyNotified()
    {
        // 同一版本只提示一次：这是把请求节流缩短到 1 小时而不重复骚扰的前提
        Assert.False(Upgrade.ShouldPrompt("2.1.0-Release", [2, 0, 0], "Release", "2.1.0-Release"));
        Assert.True(Upgrade.ShouldPrompt("2.1.0-Release", [2, 0, 0], "Release", "2.0.0-Release"));
        Assert.True(Upgrade.ShouldPrompt("2.1.0-Release", [2, 0, 0], "Release", null));
    }

    [Fact]
    public void ShouldPromptIgnoresTagCaseWhenDeduping()
    {
        Assert.False(Upgrade.ShouldPrompt("2.1.0-release", [2, 0, 0], "Release", "2.1.0-Release"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ShouldPromptSkipsMissingTag(string? tag)
    {
        Assert.False(Upgrade.ShouldPrompt(tag, [2, 0, 0], "Release", null));
    }

    [Fact]
    public void ShouldPromptSkipsOlderVersion()
    {
        Assert.False(Upgrade.ShouldPrompt("1.9.9-Release", [2, 0, 0], "Release", null));
    }

    /// <summary>
    /// 待应用更新必须与主程序同目录：Windows 只允许「同卷」重命名，
    /// 放到临时目录（可能在别的盘）会让替换退化成复制+删除，不再是原子的。
    /// </summary>
    [Fact]
    public void PendingUpdateFilesSitNextToExecutable()
    {
        string executable = PendingUpdate.ExecutablePath;
        string folder = Path.GetDirectoryName(executable)!;

        Assert.Equal(executable + PendingUpdate.DownloadingSuffix, PendingUpdate.DownloadingPath);
        Assert.Equal(executable + PendingUpdate.ReadySuffix, PendingUpdate.ReadyPath);
        Assert.Equal(executable + PendingUpdate.BackupSuffix, PendingUpdate.BackupPath);

        Assert.Equal(folder, Path.GetDirectoryName(PendingUpdate.ReadyPath));
        Assert.Equal(folder, Path.GetDirectoryName(PendingUpdate.BackupPath));
    }

    [Fact]
    public void PendingUpdateSuffixesAreDistinct()
    {
        string[] suffixes =
        [
            PendingUpdate.DownloadingSuffix,
            PendingUpdate.ReadySuffix,
            PendingUpdate.ReadyDigestSuffix,
            PendingUpdate.BackupSuffix,
        ];

        Assert.Equal(suffixes.Length, suffixes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(suffixes, suffix => Assert.StartsWith(".", suffix, StringComparison.Ordinal));
    }

    /// <summary>
    /// 自我替换必须发生在启动路由之前：<see cref="PendingUpdate.TryApply"/> 返回 true 时
    /// 说明已换成新版本并拉起了新进程，当前进程要立刻退出。
    /// 同时必须排除工作进程——它由主进程拉起，抢着替换会让多进程测密少一个 worker，
    /// 还会把替换后的新进程当成 worker 去跑 JSON 协议。
    /// </summary>
    [Fact]
    public void PendingUpdateIsAppliedBeforeStartupRouting()
    {
        string programPath = Path.Combine(TestPaths.RepoRoot, "ArchivePasswordTestTool", "Program.cs");
        string source = File.ReadAllText(programPath);

        int workerGuardIndex = source.IndexOf("MultiProcess.WorkerFlag", StringComparison.Ordinal);
        int applyIndex = source.IndexOf("PendingUpdate.TryApply(", StringComparison.Ordinal);
        int routeIndex = source.IndexOf("Instance.Execute(", StringComparison.Ordinal);

        Assert.True(workerGuardIndex >= 0, "Program.cs 中未找到工作进程排除条件");
        Assert.True(applyIndex >= 0, "Program.cs 中未找到 PendingUpdate.TryApply 调用");
        Assert.True(routeIndex >= 0, "Program.cs 中未找到 Instance.Execute 调用");
        Assert.True(workerGuardIndex < applyIndex, "自我替换前必须先排除工作进程");
        Assert.True(applyIndex < routeIndex, "自我替换必须排在启动路由之前");
    }

    /// <summary>
    /// 候选下载地址必须把 API 形式（<c>assets[].url</c>）排在
    /// <c>browser_download_url</c> 之前，且两者都要参与尝试。
    /// <para>
    /// 实测教训：部分网络只阻断 <c>github.com</c> 的 TLS 握手而 <c>api.github.com</c> 通畅，
    /// 此时更新检查正常但下载必失败——表现为「发现得了却下不下来」。
    /// </para>
    /// </summary>
    [Fact]
    public void DownloadCandidatesPreferApiUrlOverBrowserUrl()
    {
        string upgradePath = Path.Combine(
            TestPaths.RepoRoot, "ArchivePasswordTestTool", "Services", "Upgrade.cs");
        string source = File.ReadAllText(upgradePath);

        int candidates = source.IndexOf(
            "private static IEnumerable<(string? Url, bool AcceptOctetStream)> DownloadCandidates",
            StringComparison.Ordinal);
        Assert.True(candidates >= 0, "Upgrade.cs 中未找到 DownloadCandidates");

        int methodEnd = source.IndexOf("\n        private static void DownloadFile(", candidates, StringComparison.Ordinal);
        Assert.True(methodEnd > candidates, "未找到 DownloadCandidates 的结束边界");

        string body = source[candidates..methodEnd];
        int apiIndex = body.IndexOf("asset.Url", StringComparison.Ordinal);
        int browserIndex = body.IndexOf("asset.BrowserDownloadUrl", StringComparison.Ordinal);

        Assert.True(apiIndex >= 0, "候选地址缺少 asset.Url（API 形式）");
        Assert.True(browserIndex >= 0, "候选地址缺少 asset.BrowserDownloadUrl");
        Assert.True(apiIndex < browserIndex, "API 资产地址必须排在 browser_download_url 之前");
    }

    /// <summary>
    /// 下载必须同时具备空 SNI 与标准 TLS 两种尝试，否则在按域名嗅探阻断的网络下
    /// 会出现「更新检查能过、下载过不去」的不对称。
    /// </summary>
    [Fact]
    public void DownloadTriesBothTlsModes()
    {
        string upgradePath = Path.Combine(
            TestPaths.RepoRoot, "ArchivePasswordTestTool", "Services", "Upgrade.cs");
        string source = File.ReadAllText(upgradePath);

        int method = source.IndexOf(
            "private static void DownloadFile(string url, string destination, bool useEmptySni, bool acceptOctetStream)",
            StringComparison.Ordinal);
        Assert.True(method >= 0, "未找到下载实现");

        string body = source[method..];
        Assert.Contains("HttpTransport.CreateClient(", body, StringComparison.Ordinal);
        Assert.Contains("HttpTransport.CreateStandardClient(", body, StringComparison.Ordinal);
        // Accept 头由 SendWithRedirects/SendOnce 统一添加（两种 TLS 模式共用同一条发送路径）
        Assert.Contains("SendWithRedirects(", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>Accept: application/octet-stream</c> 只能加在 API 资产地址上：
    /// 给 <c>browser_download_url</c> 加也无害，但缺少它时 API 会返回 JSON 元数据
    /// （200 却内容不对），必须由代码显式声明。
    /// </summary>
    [Fact]
    public void ApiAssetUrlRequestsOctetStream()
    {
        string upgradePath = Path.Combine(
            TestPaths.RepoRoot, "ArchivePasswordTestTool", "Services", "Upgrade.cs");
        string source = File.ReadAllText(upgradePath);

        int candidates = source.IndexOf(
            "private static IEnumerable<(string? Url, bool AcceptOctetStream)> DownloadCandidates",
            StringComparison.Ordinal);
        Assert.True(candidates >= 0);

        int methodEnd = source.IndexOf("\n        private static void DownloadFile(", candidates, StringComparison.Ordinal);
        string body = source[candidates..methodEnd];

        Assert.Contains("yield return (asset.Url, true)", body, StringComparison.Ordinal);
        Assert.Contains("yield return (asset.BrowserDownloadUrl, false)", body, StringComparison.Ordinal);

        // Accept 头实际由 SendOnce 注入（两种 TLS 模式共用同一条发送路径）
        Assert.Contains("request.Headers.Accept.ParseAdd(\"application/octet-stream\")", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// 自更新的信任边界：没有 sha256 摘要的资产不得进入自动替换流程。
    /// GitHub 为 Release 资产提供 <c>digest</c>，缺失只出现在手工/早期 Release；
    /// 此时若仍自动替换，"同尺寸 exe" 就足以骗过校验（空 SNI 通道连主机名都不校验）。
    /// </summary>
    [Theory]
    [InlineData("sha256:0E369B0E0B2842BFC4530DABCE5FB4F0E5C1362E23F74159663BACD70F080579", true)]
    [InlineData("SHa256:abc", true)]                          // 前缀大小写不敏感
    [InlineData("sha256:", false)]                            // 只有前缀没有摘要值
    [InlineData("md5:abc", false)]                            // 非 sha256 算法
    [InlineData("", false)]
    [InlineData(null, false)]
    public void HasSha256DigestRequiresPrefixedHex(string? digest, bool expected)
    {
        Assert.Equal(expected, Upgrade.HasSha256Digest(new UpgradeAsset { Digest = digest }));
    }

    /// <summary>摘要匹配时校验通过（同时覆盖 Size 一致的路径）</summary>
    [Fact]
    public void VerifyDownloadAcceptsMatchingDigest()
    {
        string path = WriteTempPayload();
        try
        {
            var asset = new UpgradeAsset
            {
                Size = new FileInfo(path).Length,
                Digest = "sha256:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))),
            };

            Upgrade.VerifyDownload(path, asset);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// 没有摘要必须抛异常——这是"不把自动执行权交给中间人"的最后一道闸，
    /// 不允许再退化为"大小相同即通过"（旧实现正是这么做的）。
    /// </summary>
    [Fact]
    public void VerifyDownloadRejectsMissingDigest()
    {
        string path = WriteTempPayload();
        try
        {
            var asset = new UpgradeAsset { Size = new FileInfo(path).Length };

            Assert.ThrowsAny<InvalidDataException>(() => Upgrade.VerifyDownload(path, asset));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>摘要不匹配必须抛异常（下载到的是别的内容）</summary>
    [Fact]
    public void VerifyDownloadRejectsMismatchedDigest()
    {
        string path = WriteTempPayload();
        try
        {
            var asset = new UpgradeAsset
            {
                Size = new FileInfo(path).Length,
                Digest = "sha256:" + new string('0', 64),
            };

            Assert.ThrowsAny<InvalidDataException>(() => Upgrade.VerifyDownload(path, asset));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// 待应用文件要在磁盘上等到下次启动才执行，「下载时校验过」只是一句历史陈述。
    /// 旁车必须能原样读回：写入带 <c>sha256:</c> 前缀，读取时大小写不敏感剥离。
    /// </summary>
    [Fact]
    public void PendingUpdateDigestSidecarRoundTrips()
    {
        string payload = WriteTempPayload();
        string sidecar = payload + ".sha256";
        try
        {
            string hex = PendingUpdate.ComputeSha256(payload);
            PendingUpdate.WriteDigest(sidecar, hex);

            Assert.Equal(hex, PendingUpdate.ReadDigest(sidecar));
            Assert.True(PendingUpdate.ReadyMatchesDigest(payload, sidecar));
        }
        finally
        {
            File.Delete(payload);
            File.Delete(sidecar);
        }
    }

    [Fact]
    public void PendingUpdateDigestAcceptsBareHex()
    {
        string payload = WriteTempPayload();
        string sidecar = payload + ".sha256";
        try
        {
            File.WriteAllText(sidecar, PendingUpdate.ComputeSha256(payload));
            Assert.True(PendingUpdate.ReadyMatchesDigest(payload, sidecar));
        }
        finally
        {
            File.Delete(payload);
            File.Delete(sidecar);
        }
    }

    /// <summary>落盘后被改写（哪怕只多一个字节）必须判为不可信</summary>
    [Fact]
    public void PendingUpdateDigestRejectsTamperedPayload()
    {
        string payload = WriteTempPayload();
        string sidecar = payload + ".sha256";
        try
        {
            PendingUpdate.WriteDigest(sidecar, PendingUpdate.ComputeSha256(payload));
            File.AppendAllText(payload, "x");

            Assert.False(PendingUpdate.ReadyMatchesDigest(payload, sidecar));
        }
        finally
        {
            File.Delete(payload);
            File.Delete(sidecar);
        }
    }

    /// <summary>旁车缺失或内容不完整时不得凭「文件存在」放行</summary>
    [Fact]
    public void PendingUpdateDigestRejectsMissingOrMalformedSidecar()
    {
        string payload = WriteTempPayload();
        string sidecar = payload + ".sha256";
        try
        {
            Assert.False(PendingUpdate.ReadyMatchesDigest(payload, sidecar));

            File.WriteAllText(sidecar, "sha256:abc");
            Assert.Null(PendingUpdate.ReadDigest(sidecar));
            Assert.False(PendingUpdate.ReadyMatchesDigest(payload, sidecar));
        }
        finally
        {
            File.Delete(payload);
            File.Delete(sidecar);
        }
    }

    /// <summary>
    /// 空 SNI 通道不带域名、证书主机名校验被豁免，因此只允许跳到 GitHub 自己的域名。
    /// 注意 <c>github.com.evil.com</c> 这类后缀伪装必须被拒绝：匹配要求以 <c>.github.com</c> 结尾。
    /// </summary>
    [Theory]
    [InlineData("https://github.com/dawn-lc/ArchivePasswordTestTool/releases/latest", true)]
    [InlineData("https://api.github.com/repos/x/y/releases/assets/1", true)]
    [InlineData("https://objects.githubusercontent.com/abc", true)]
    [InlineData("https://release-assets.githubusercontent.com/abc", true)]
    [InlineData("https://codeload.github.com/x/y/zip/main", true)]
    [InlineData("https://evil.com/github.com", false)]
    [InlineData("https://github.com.evil.com/x", false)]              // 后缀伪装
    [InlineData("https://notgithub.com/x", false)]
    [InlineData("https://attacker.githubusercontent.com.evil.com/x", false)]
    [InlineData("http://github.com/x", false)]                        // 明文一律不跟随
    public void IsTrustedRedirectHostAllowsOnlyGitHubHosts(string url, bool expected)
    {
        Assert.Equal(expected, Upgrade.IsTrustedRedirectHost(new Uri(url)));
    }

    /// <summary>
    /// 接线守护：自更新源必须是本仓库（fork）。指向上游时，fork 构建检查到上游更高的
    /// tag 就会在本次测试结束时把自己替换成上游 exe——fork 独有能力（候选生成、回退阶梯、
    /// 自动解压）当场消失，且不报任何错。
    /// </summary>
    [Fact]
    public void UpdateSourceIsThisRepositoryNotUpstream()
    {
        Assert.Equal("libai4hao/ArchivePasswordTestTool", Upgrade.RepoSlug);
        Assert.DoesNotContain("dawn-lc", Upgrade.RepoSlug, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 接线守护：摘要核对必须发生在替换自身之前，否则旁车就只是摆设。
    /// </summary>
    [Fact]
    public void TryApplyVerifiesDigestBeforeReplacing()
    {
        string source = File.ReadAllText(UpgradeSourcePath());

        int apply = source.IndexOf("public static bool TryApply(", StringComparison.Ordinal);
        Assert.True(apply >= 0, "未找到 TryApply");

        int verify = source.IndexOf("ReadyMatchesDigest(ready, digest)", apply, StringComparison.Ordinal);
        int rename = source.IndexOf("File.Move(executable, backup", apply, StringComparison.Ordinal);

        Assert.True(verify > apply, "TryApply 必须先核对旁车摘要");
        Assert.True(rename > verify, "摘要核对必须发生在替换自身之前");
    }

    /// <summary>
    /// 空 SNI 客户端必须关闭传输层的自动重定向（改由白名单手动跟随），
    /// 且下载与检查两处都按「空 SNI 才限域」的策略发送。
    /// </summary>
    [Fact]
    public void EmptySniClientDoesNotFollowRedirectsAutomatically()
    {
        string transport = File.ReadAllText(
            Path.Combine(TestPaths.RepoRoot, "ArchivePasswordTestTool", "Services", "HttpTransport.cs"));
        string upgrade = File.ReadAllText(UpgradeSourcePath());

        Assert.Contains("AllowAutoRedirect = followRedirects", transport, StringComparison.Ordinal);
        Assert.Contains("followRedirects: false", upgrade, StringComparison.Ordinal);
        Assert.Contains("restrictToGitHub: useEmptySni", upgrade, StringComparison.Ordinal);
    }

    /// <summary>
    /// 自更新的准入判定：元数据必须来自认证通道（标准 TLS），且资产带 sha256 摘要。
    /// <para>
    /// 空 SNI 通道不带域名、主机名不参与证书校验，而 digest 恰好也来自那次响应——
    /// 攻击者可以连摘要一起伪造，摘要就只剩「完整性校验」作用，不再是身份认证。
    /// 因此未认证的检查结果只能提示，不能自动替换自身。
    /// </para>
    /// </summary>
    [Theory]
    [InlineData(true, true, true)]       // 认证通道 + 有摘要 → 允许自动更新
    [InlineData(false, true, false)]     // 空 SNI 拿到的摘要不可信 → 只提示
    [InlineData(true, false, false)]     // 认证通道但缺摘要 → 只提示
    [InlineData(false, false, false)]
    public void CanAutoUpdateRequiresAuthenticatedMetadataAndDigest(
        bool metadataAuthenticated,
        bool hasDigest,
        bool expected)
    {
        var asset = new UpgradeAsset
        {
            Size = 1024,
            Digest = hasDigest ? "sha256:" + new string('a', 64) : null,
        };

        Assert.Equal(expected, Upgrade.CanAutoUpdate(metadataAuthenticated, asset));
        Assert.False(Upgrade.CanAutoUpdate(metadataAuthenticated, null));
    }

    /// <summary>
    /// 接线守护：自动下载必须被「元数据是否认证」的判定挡在后面，
    /// 否则空 SNI 通道的检查结果仍会走到自动替换。
    /// <para>
    /// 下载移到后台任务后仍只有**一个**入口：会话结束时不再就地下载，
    /// 否则用户又要在退出前白等一个下载窗口（这正是本次移植要消灭的行为）。
    /// </para>
    /// </summary>
    [Fact]
    public void AutoUpdateIsGatedByAuthenticatedMetadata()
    {
        string source = File.ReadAllText(UpgradeSourcePath());

        int gate = source.IndexOf("CanAutoUpdate(check.Authenticated", StringComparison.Ordinal);
        int download = source.IndexOf("DownloadPendingUpdate(info, silent: true)", StringComparison.Ordinal);

        Assert.True(gate >= 0, "未找到基于认证标志的 CanAutoUpdate 判定");
        Assert.True(download > gate, "自动下载必须排在认证判定之后");
        Assert.Equal(1, source.Split("DownloadPendingUpdate(info").Length - 1);
    }

    /// <summary>
    /// 检查请求的顺序：标准 TLS 先行（它才有主机名认证），空 SNI 只做降级发现，
    /// 且降级结果必须标记为未认证。
    /// </summary>
    [Fact]
    public void MetadataIsAuthenticatedOnlyOverStandardTls()
    {
        string source = File.ReadAllText(UpgradeSourcePath());

        int standard = source.IndexOf("FetchLatestRelease(useEmptySni: false)", StringComparison.Ordinal);
        int emptySni = source.IndexOf("FetchLatestRelease(useEmptySni: true)", StringComparison.Ordinal);

        Assert.True(standard >= 0, "未找到标准 TLS 的检查请求");
        Assert.True(emptySni > standard, "标准 TLS 必须排在空 SNI 之前");
        Assert.Contains("Authenticated: false", source[emptySni..], StringComparison.Ordinal);
    }

    /// <summary>硬编码发布页（与 Upgrade.ReleasesPageUrl 同值），供地址选择用例比对</summary>
    private const string ReleasesPage = "https://github.com/libai4hao/ArchivePasswordTestTool/releases/latest";

    /// <summary>合法的 Release <c>html_url</c>（认证通道下应当被原样打开）</summary>
    private const string ReleaseTagPage =
        "https://github.com/libai4hao/ArchivePasswordTestTool/releases/tag/2.6.8-Release";

    /// <summary>
    /// 打开发布页的地址选择：只有「元数据来自认证通道」且 <c>html_url</c> 是 https 绝对地址时才采信它。
    /// <para>
    /// 回归用例：旧实现在空 SNI 通道下也照用 <c>info.HtmlUrl</c>——那条通道不带域名、
    /// 主机名不参与证书校验，整个 JSON 都可能被中间人改写。提示文案说「请前往发布页手动下载」，
    /// 点确认后却可能被带去攻击者塞进的任意站点（钓鱼 / 任意 URL 跳转）。
    /// 未认证一律回落硬编码发布页；认证通道下也只放行 https（ShellExecute 不执行 file:/自定义协议）。
    /// </para>
    /// </summary>
    [Theory]
    [InlineData(true, ReleaseTagPage, ReleaseTagPage)]                       // 认证通道 + 正常地址 → 原样使用
    [InlineData(false, "https://evil.example/aptt/download", ReleasesPage)]  // 空 SNI 通道伪造 html_url → 硬编码发布页
    [InlineData(false, null, ReleasesPage)]                                  // 空 SNI 且未给地址
    [InlineData(true, null, ReleasesPage)]                                   // 认证通道但缺字段
    [InlineData(true, "", ReleasesPage)]
    [InlineData(true, "   ", ReleasesPage)]
    [InlineData(true, "http://github.com/libai4hao/ArchivePasswordTestTool", ReleasesPage)]        // 明文
    [InlineData(true, "file:///C:/Windows/System32/cmd.exe", ReleasesPage)]                        // 本地文件
    [InlineData(true, "javascript:alert(1)", ReleasesPage)]                                        // 应用协议
    [InlineData(true, @"\\attacker\share\payload", ReleasesPage)]                                  // UNC
    public void ChooseReleasesUrlTrustsHtmlUrlOnlyOverAuthenticatedHttps(
        bool metadataAuthenticated,
        string? htmlUrl,
        string expected)
    {
        Assert.Equal(expected, Upgrade.ChooseReleasesUrl(metadataAuthenticated, htmlUrl));
    }

    /// <summary>
    /// 接线守护：引导路径必须走 <see cref="Upgrade.ChooseReleasesUrl"/>，
    /// 不得再出现「直接拿 info.HtmlUrl 兜底」的写法——那正是信任链断裂的入口。
    /// </summary>
    [Fact]
    public void GuideToReleasesPageUsesChosenUrlNotRawHtmlUrl()
    {
        string source = File.ReadAllText(UpgradeSourcePath());

        int guide = source.IndexOf("private static bool GuideToReleasesPage", StringComparison.Ordinal);
        Assert.True(guide >= 0, "Upgrade.cs 中未找到 GuideToReleasesPage");

        int end = source.IndexOf("\n        /// <summary>", guide, StringComparison.Ordinal);
        string body = end > guide ? source[guide..end] : source[guide..];

        Assert.Contains(
            "OpenReleasesPage(ChooseReleasesUrl(metadataAuthenticated, info.HtmlUrl))", body, StringComparison.Ordinal);
        Assert.DoesNotContain("info.HtmlUrl ??", body, StringComparison.Ordinal);
    }

    private static string UpgradeSourcePath() =>
        Path.Combine(TestPaths.RepoRoot, "ArchivePasswordTestTool", "Services", "Upgrade.cs");

    /// <summary>
    /// 重启参数 = 原参数原样 + 末尾一个 <see cref="PendingUpdate.RestartedFlag"/>。
    /// 原参数不能丢：用户这次带的压缩包路径与选项，就是「他刚才在做的事」，
    /// 新进程靠它复现上下文（虽然只报版本号，但命令行要能被识别为同一次调用）。
    /// </summary>
    [Fact]
    public void BuildRestartArgsAppendsMarkerAfterOriginalArgs()
    {
        string[] args = ["-f", @"D:\archives\Secret.7z", "-SeparateArchive"];

        string[] restarted = PendingUpdate.BuildRestartArgs(args);

        Assert.Equal(args.Length + 1, restarted.Length);
        Assert.Equal(args, restarted[..args.Length]);
        Assert.Equal(PendingUpdate.RestartedFlag, restarted[^1]);

        // 纯函数：不改动入参
        Assert.Equal(3, args.Length);
    }

    /// <summary>已带标记时不重复追加，且大小写不敏感（命令行参数由用户/脚本给出，不该区分大小写）</summary>
    [Fact]
    public void BuildRestartArgsDoesNotDuplicateMarker()
    {
        string[] already = ["-x", "-updaterestarted"];

        string[] restarted = PendingUpdate.BuildRestartArgs(already);

        Assert.Same(already, restarted);
        Assert.Single(restarted, a => string.Equals(
            a, PendingUpdate.RestartedFlag, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 替换与重启必须排在备用屏退出**之后**，且跳过重定向场景。
    /// <para>
    /// 顺序错了的后果：新进程的版本号被画进即将被丢弃的备用缓冲区，用户只看到闪一下；
    /// 不跳重定向的后果：脚本拿不到本次的退出码，反而被多跑一个进程。
    /// </para>
    /// </summary>
    [Fact]
    public void RestartWaitsForAlternateScreenAndSkipsRedirected()
    {
        string source = File.ReadAllText(Path.Combine(
            TestPaths.RepoRoot, "ArchivePasswordTestTool", "Services", "BatchRunner.cs"));

        int alternateScreen = source.IndexOf("RunInAlternateScreenWhenSupported", StringComparison.Ordinal);
        int restart = source.IndexOf("PendingUpdate.TryApplyAndRestart", StringComparison.Ordinal);

        Assert.True(alternateScreen >= 0, "BatchRunner 中未找到备用屏入口");
        Assert.True(restart > alternateScreen, "替换重启必须排在备用屏退出之后");

        string guard = source[alternateScreen..restart];
        Assert.Contains("Console.IsOutputRedirected", guard, StringComparison.Ordinal);
        Assert.Contains("Console.IsInputRedirected", guard, StringComparison.Ordinal);
        Assert.Contains("PendingUpdate.IsReady", guard, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ctrl+C 接管的两条不变式：没有待应用更新就交回系统默认（用户要的是「马上停」），
    /// 有更新才接管并自行退出（<see cref="Environment.Exit(int)"/> 不跑 finally，必须自己收尾）。
    /// </summary>
    [Fact]
    public void CancelKeyPressTakesOverOnlyWithReadyUpdate()
    {
        string source = File.ReadAllText(Path.Combine(
            TestPaths.RepoRoot, "ArchivePasswordTestTool", "Services", "BatchRunner.cs"));

        int handler = source.IndexOf("private static void OnCancelKeyPress", StringComparison.Ordinal);
        Assert.True(handler >= 0, "BatchRunner 中未找到 Ctrl+C 接管");

        string body = source[handler..];
        int guard = body.IndexOf("if (!PendingUpdate.IsReady)", StringComparison.Ordinal);
        int cancel = body.IndexOf("e.Cancel = true", StringComparison.Ordinal);
        int leave = body.IndexOf("Ui.LeaveAlternateScreen()", StringComparison.Ordinal);
        int exit = body.IndexOf("Environment.Exit(", StringComparison.Ordinal);

        Assert.True(guard >= 0, "接管前必须先判断是否有待应用更新");
        Assert.True(cancel > guard, "确认有更新后才可设 e.Cancel");
        Assert.True(leave > cancel, "接管后要先退回主屏再替换");
        Assert.True(exit > leave, "替换是最后一步：成功后当前进程立即退出");
    }

    /// <summary>
    /// 更新重启出来的进程只报版本号：该分支必须排在启动路由之前，且早于任何测密入口。
    /// </summary>
    [Fact]
    public void RestartedProcessReportsVersionAndStops()
    {
        string source = File.ReadAllText(Path.Combine(
            TestPaths.RepoRoot, "ArchivePasswordTestTool", "Program.cs"));

        int apply = source.IndexOf("PendingUpdate.TryApply(", StringComparison.Ordinal);
        int restarted = source.IndexOf("PendingUpdate.RestartedFlag", StringComparison.Ordinal);
        int route = source.IndexOf("Instance.Execute(", StringComparison.Ordinal);

        Assert.True(apply >= 0 && restarted > apply, "重启标记判断必须排在自我替换之后");
        Assert.True(route > restarted, "带重启标记的进程不得进入主流程");
    }

    /// <summary>写一个长度已知的临时文件，供摘要校验用例使用</summary>
    private static string WriteTempPayload()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ApttVerify{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, "aptt-upgrade-payload"u8.ToArray());
        return path;
    }
}