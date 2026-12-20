using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ArchivePasswordTestTool.Proof;
using ArchivePasswordTestTool.Properties;
using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 在线服务功能端到端测试：本地 HttpListener 模拟服务端。
/// 新契约（索引键由服务端从材料重算，不用整文件哈希）：
/// GET {url}?id={proofId} → {"password":"..."}（无记录 404）；
/// POST {url} body {"format","header","sample","password","pow","result"} → {"id":"..."}。
/// 验证：在线下发的共享密码被优先测试（本地字典不含正确密码也能破出）；
/// 找到密码后自动回传，且回传的材料能让服务端重算出同一个 id、PoW 能验过；
/// 两个功能都是显式 opt-in（-OnlineLookup / -ShareFoundPassword）：只给 -Api 而未给开关时零网络请求，
/// -NoQuery / -NoReport 仍可显式关闭且优先。
/// <para>
/// <b>代价提示</b>：回传要算生产参数的内存硬证明（4 GiB / 数十秒），所以这两条端到端用例
/// 各自会吃掉一次这样的成本——这是被移植行为本身的代价，不是测试写慢了。
/// </para>
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class OnlineServiceTests(TestDataFixture fx)
{
    /// <summary>
    /// Fake 服务端：GET 返回共享密码（null → 404 无记录），POST 把请求体交给
    /// <paramref name="onReport"/> 处理（默认回空对象）。
    /// 返回 (端口, 请求数, POST 体, User-Agent, 查询串, 停止)
    /// </summary>
    private static (int Port, Func<int> RequestCount, Func<List<string>> CapturedBodies, Func<List<string>> CapturedUserAgents, Func<List<string>> CapturedQueries, Action Stop) StartFakeServer(
        string? onlinePassword,
        int reportStatus = 200,
        Func<string, string?>? onReport = null)
    {
        // 用 TcpListener 抢一个空闲端口，再让 HttpListener 绑定同一端口
        int port;
        var listener = new HttpListener();

        while (true)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                break;
            }
            catch (HttpListenerException)
            {
                // 端口竞争，换一个重试
            }
        }

        var requestCount = 0;
        var capturedBodies = new List<string>();
        var capturedUserAgents = new List<string>();
        var capturedQueries = new List<string>();

        var serverTask = Task.Run(() =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = listener.GetContext();
                }
                catch (Exception)
                {
                    return;
                }

                try
                {
                    Interlocked.Increment(ref requestCount);

                    // 出站请求必须带版本标识（HttpTransport 统一装配，漏写即丢失版本信息）
                    lock (capturedUserAgents)
                    {
                        capturedUserAgents.Add(context.Request.UserAgent ?? string.Empty);
                    }

                    if (context.Request.HttpMethod == "GET")
                    {
                        lock (capturedQueries)
                        {
                            capturedQueries.Add(context.Request.Url?.Query ?? string.Empty);
                        }

                        context.Response.StatusCode = onlinePassword is null
                            ? (int)HttpStatusCode.NotFound
                            : (int)HttpStatusCode.OK;

                        var json = "{\"password\":" + JsonSerializer.Serialize(onlinePassword) + "}";
                        var buffer = Encoding.UTF8.GetBytes(json);
                        context.Response.ContentType = "application/json";
                        context.Response.ContentLength64 = buffer.Length;
                        context.Response.OutputStream.Write(buffer);
                    }
                    else
                    {
                        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                        string body = reader.ReadToEnd();
                        lock (capturedBodies)
                        {
                            capturedBodies.Add(body);
                        }

                        string reply = (onReport is null ? null : onReport(body)) ?? "{}";

                        context.Response.StatusCode = reportStatus;
                        if (reportStatus == (int)HttpStatusCode.OK)
                        {
                            var buffer = Encoding.UTF8.GetBytes(reply);
                            context.Response.ContentType = "application/json";
                            context.Response.ContentLength64 = buffer.Length;
                            context.Response.OutputStream.Write(buffer);
                        }
                        else
                        {
                            context.Response.ContentLength64 = 0;
                        }
                    }

                    context.Response.OutputStream.Close();
                }
                catch
                {
                    // 客户端提前断开等，忽略单个请求的写回错误
                }
            }
        });

        return (
            port,
            () => Interlocked.CompareExchange(ref requestCount, 0, 0),
            () => capturedBodies,
            () => capturedUserAgents,
            () => capturedQueries,
            () =>
            {
                try
                {
                    listener.Stop();
                    listener.Close();
                }
                catch
                {
                }

                try
                {
                    serverTask.Wait(2000);
                }
                catch
                {
                }
            }
        );
    }

    /// <summary>
    /// 服务端侧验算：从回传的材料重算 id，再用同一份密码校验 PoW。
    /// 这等于把服务端的判据（§5）在本机实现一份——客户端算的 id 与证明必须真的自洽。
    /// </summary>
    private static (string Id, bool PowValid) VerifyReport(string body, PowParameters parameters)
    {
        using var document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;

        var format = (ProofFormat)root.GetProperty("format").GetInt32();
        byte[] header = Convert.FromBase64String(root.GetProperty("header").GetString() ?? string.Empty);
        byte[] sample = Convert.FromBase64String(root.GetProperty("sample").GetString() ?? string.Empty);
        string password = root.GetProperty("password").GetString() ?? string.Empty;
        string pow = root.GetProperty("pow").GetString() ?? string.Empty;

        ProofMaterial? material = ProofMaterial.TryCreate(format, header, sample);
        if (material is null)
        {
            return (string.Empty, false);
        }

        return (material.Id, MemoryHardPow.Verify(parameters, material.Id, password, pow));
    }

    /// <summary>
    /// 本地破出密码 → 回传：请求体带材料与可验证的 PoW，且客户端查询用的 id 与服务端
    /// 从材料重算的 id 一致（两端规范化自洽）。服务端这里故意「无记录」：否则密码会来自服务端，
    /// 按设计就不再回传了（见后一条用例）。
    /// </summary>
    [Fact]
    public void LocallyFoundPasswordIsReportedWithValidProof()
    {
        // 服务端用材料重算 id：能验过 PoW 才回真实 id，否则回一个不可能的 id（客户端会告警）
        var (port, requestCount, capturedBodies, capturedUserAgents, capturedQueries, stop) = StartFakeServer(
            null,
            onReport: body =>
            {
                var (id, powValid) = VerifyReport(body, MemoryHardPow.Production);
                return "{\"id\":\"" + (powValid ? id : "pow-mismatch") + "\"}";
            });

        try
        {
            var (exitCode, output) = RunWithApi(
                $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -OnlineLookup -ShareFoundPassword -Api http://127.0.0.1:{port}");

            Assert.Equal(0, exitCode);
            Assert.Contains(TestDataFixture.CorrectPassword, output);

            // 回传必须成功结束：输出不得出现任何语言版本的失败提示，也不得出现 id 漂移告警。
            // 文案直接取自各语言资源，新增语言时自动纳入覆盖——
            // 写死少数几种语言会在其它 UI 语言下漏检（曾经的实现只查中文+英文，
            // 在日/法/俄系统上这条断言等于失效，失败被 2xx 之外的错误静默吞掉）。
            AssertNoLocalizedText(output, "OnlineReportFailed");
            AssertNoLocalizedText(output, "OnlineIdMismatch");

            // 回传前必须先说明「要算几十秒」：这段停顿必然存在，不给提示就等于卡死
            string normalized = NormalizeWhitespace(output);
            Assert.Contains(
                LocalizedPrefixes("OnlinePowComputing"),
                prefix => normalized.Contains(prefix, StringComparison.Ordinal));

            // GET 1 次（查询，无记录），POST 1 次（回传）
            Assert.Equal(2, requestCount());

            var body = Assert.Single(capturedBodies());
            Assert.Contains(TestDataFixture.CorrectPassword, body);
            Assert.Contains("\"pow\":", body);
            Assert.Contains("\"result\":\"ok\"", body);
            Assert.DoesNotContain("sha256", body, StringComparison.OrdinalIgnoreCase);

            // 服务端重算的 id 必须与客户端查询时用的 id 完全一致（两端规范化自洽）
            var (serverId, powValid) = VerifyReport(body, MemoryHardPow.Production);
            Assert.True(powValid, "服务端没能验过回传的工作量证明");
            Assert.False(string.IsNullOrEmpty(serverId));

            string query = Assert.Single(capturedQueries());
            Assert.Contains("?id=" + serverId, query, StringComparison.Ordinal);

            // 查询与回传都必须带统一版本标识：HttpTransport 是唯一装配点，
            // 任何绕过工厂自建 HttpClient 的写法都会在这里暴露（历史上 OnlineService 就漏了 UA）
            string expectedUserAgent =
                $"ArchivePasswordTestTool {string.Join('.', Program.Version)}-{Program.VersionType}";
            var userAgents = capturedUserAgents();
            Assert.Equal(2, userAgents.Count);
            Assert.All(userAgents, userAgent => Assert.Equal(expectedUserAgent, userAgent));
        }
        finally
        {
            stop();
        }
    }

    /// <summary>
    /// 密码来自服务端时不得回传：那只是把服务端自己写的记录再写一遍，
    /// 却要付一次 4 GiB / 数十秒的工作量证明（上游行为，本仓改掉）。
    /// </summary>
    [Fact]
    public void ServerProvidedPasswordIsNotReportedBack()
    {
        var (port, requestCount, capturedBodies, _, _, stop) = StartFakeServer(TestDataFixture.CorrectPassword);
        try
        {
            // 本地字典只有错误密码：能破出正确密码只可能来自服务端下发的那个
            string localDictPath = Path.Combine(Path.GetTempPath(), $"ApttOnlineCache{Guid.NewGuid():N}.txt");
            File.WriteAllLines(localDictPath, ["LocalWrong1", "LocalWrong2"]);

            try
            {
                var (exitCode, output) = RunWithApi(
                    $"-D \"{localDictPath}\" -F \"{fx.Archive("Secret.7z")}\" -OnlineLookup -ShareFoundPassword -Api http://127.0.0.1:{port}");

                Assert.Equal(0, exitCode);
                Assert.Contains(TestDataFixture.CorrectPassword, output);

                // 只有 GET，没有 POST
                Assert.Equal(1, requestCount());
                Assert.Empty(capturedBodies());

                string normalized = NormalizeWhitespace(output);
                Assert.Contains(
                    LocalizedPrefixes("OnlineReportSkippedFromServer"),
                    prefix => normalized.Contains(prefix, StringComparison.Ordinal));
            }
            finally
            {
                File.Delete(localDictPath);
            }
        }
        finally
        {
            stop();
        }
    }

    [Fact]
    public void NoQueryAndNoReportFlagsDisableServerCalls()
    {
        var (port, requestCount, capturedBodies, _, _, stop) = StartFakeServer(null);
        try
        {
            // -NoQuery -NoReport 继续兼容：与显式 opt-in 并存时也优先关闭
            var (exitCode, output) = RunWithApi(
                $"-D \"{fx.Dict("Dict7.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -NoQuery -NoReport -Api http://127.0.0.1:{port}");

            Assert.Equal(0, exitCode);
            Assert.DoesNotContain(TestDataFixture.CorrectPassword, output);
            Assert.Equal(0, requestCount());
            Assert.Empty(capturedBodies());
        }
        finally
        {
            stop();
        }
    }

    /// <summary>
    /// 正向对照：服务端对回传返回 500 时，输出**必须**出现失败提示。
    /// 这条用例证明上一条「不含失败提示」的断言真的有牙齿——否则文案变更、
    /// 语言切换导致的永不命中会变成假绿，而回传失败就此被静默吞掉。
    /// </summary>
    [Fact]
    public void ReportFailureProducesLocalizedWarning()
    {
        // 服务端「无记录」+ 本地字典含正确密码：密码来自本地，才会真的走去回传
        var (port, _, _, _, _, stop) = StartFakeServer(null, reportStatus: 500);
        try
        {
            var (exitCode, output) = RunWithApi(
                $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -OnlineLookup -ShareFoundPassword -Api http://127.0.0.1:{port}");

            // 尽力而为设计：回传失败不影响测密结果与退出码
            Assert.Equal(0, exitCode);
            Assert.Contains(TestDataFixture.CorrectPassword, output);

            string normalized = NormalizeWhitespace(output);
            Assert.Contains(
                LocalizedPrefixes("OnlineReportFailed"),
                prefix => normalized.Contains(prefix, StringComparison.Ordinal));
        }
        finally
        {
            stop();
        }
    }

    /// <summary>
    /// PR-3 核心约束：只给 -Api 而不给显式 opt-in 开关时，查询与回传都不得发出任何请求
    /// （旧版默认开启会在用户只配了地址时自动外发材料 id 与命中密码）。
    /// </summary>
    [Fact]
    public void ApiWithoutOptInFlagsSendsNothing()
    {
        var (port, requestCount, capturedBodies, _, capturedQueries, stop) = StartFakeServer(null);
        try
        {
            var (exitCode, output) = RunWithApi(
                $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -NoExtract -Api http://127.0.0.1:{port}");

            Assert.Equal(0, exitCode);
            Assert.Contains(TestDataFixture.CorrectPassword, output);
            Assert.Equal(0, requestCount());
            Assert.Empty(capturedBodies());
            Assert.Empty(capturedQueries());
        }
        finally
        {
            stop();
        }
    }

    /// <summary>只开 -OnlineLookup：允许查询（GET 一次），但找到密码后不自动回传（零 POST）。</summary>
    [Fact]
    public void OnlineLookupAloneQueriesButDoesNotReport()
    {
        var (port, requestCount, capturedBodies, _, capturedQueries, stop) = StartFakeServer(null);
        try
        {
            var (exitCode, output) = RunWithApi(
                $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -NoExtract -OnlineLookup -Api http://127.0.0.1:{port}");

            Assert.Equal(0, exitCode);
            Assert.Contains(TestDataFixture.CorrectPassword, output);
            Assert.Equal(1, requestCount());
            Assert.Single(capturedQueries());
            Assert.Empty(capturedBodies());

            // 显式开启时要说明连接到哪个地址、哪些数据会出网
            string normalized = NormalizeWhitespace(output);
            Assert.Contains(
                LocalizedPrefixes("OnlineOptInNotice"),
                prefix => normalized.Contains(prefix, StringComparison.Ordinal));
        }
        finally
        {
            stop();
        }
    }

    /// <summary>-NoQuery 优先于 -OnlineLookup：即使同时给出也不再查询（零网络请求）。</summary>
    [Fact]
    public void NoQueryOverridesOnlineLookup()
    {
        var (port, requestCount, capturedBodies, _, _, stop) = StartFakeServer(null);
        try
        {
            var (exitCode, _) = RunWithApi(
                $"-D \"{fx.Dict("Dict7.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -NoExtract -OnlineLookup -NoQuery -Api http://127.0.0.1:{port}");

            Assert.Equal(0, exitCode);
            Assert.Equal(0, requestCount());
            Assert.Empty(capturedBodies());
        }
        finally
        {
            stop();
        }
    }

    /// <summary>
    /// 非 http(s) 的 -Api 地址不发起任何请求：查询与回传两条路径都提示地址非法，
    /// 且回传不会去算 PoW（未通过地址校验前就返回）。
    /// </summary>
    [Fact]
    public void NonHttpApiUrlIsRejectedWithLocalizedWarning()
    {
        var (exitCode, output) = RunWithApi(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -NoExtract -OnlineLookup -ShareFoundPassword -Api ftp://127.0.0.1/api");

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, output);

        string normalized = NormalizeWhitespace(output);
        Assert.Contains(
            LocalizedPrefixes("OnlineInvalidUrl"),
            prefix => normalized.Contains(prefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// 契约级检查（不起子进程、用小参数算 PoW）：请求体字段齐全，
    /// 服务端能用同一份材料重算出 id 并验过证明，客户端也能读回服务端给的 id。
    /// </summary>
    [Fact]
    public void ReportCarriesMaterialAndVerifiableProof()
    {
        byte[] header = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        byte[] sample = Enumerable.Repeat((byte)0x5A, 96).ToArray();
        ProofMaterial material = ProofMaterial.TryCreate(ProofFormat.ZipCrypto, header, sample)!;

        // 测试只关心契约与自洽，用小参数（生产参数在端到端用例里已经真跑过）
        var parameters = new PowParameters(blockCount: 256, revealCount: 4, passes: 1, laneCount: 1);

        var (port, _, capturedBodies, _, _, stop) = StartFakeServer(
            null,
            onReport: body =>
            {
                var (id, powValid) = VerifyReport(body, parameters);
                return "{\"id\":\"" + (powValid ? id : "pow-mismatch") + "\"}";
            });

        try
        {
            string? serverId = OnlineService.ReportPassword(
                $"http://127.0.0.1:{port}", material, "Secret123", found: false, parameters);

            Assert.Equal(material.Id, serverId);

            using var document = JsonDocument.Parse(Assert.Single(capturedBodies()));
            JsonElement root = document.RootElement;
            Assert.Equal((int)ProofFormat.ZipCrypto, root.GetProperty("format").GetInt32());
            Assert.Equal(Convert.ToBase64String(header), root.GetProperty("header").GetString());
            Assert.Equal(Convert.ToBase64String(sample), root.GetProperty("sample").GetString());
            Assert.Equal("wrong", root.GetProperty("result").GetString());
            Assert.False(string.IsNullOrEmpty(root.GetProperty("pow").GetString()));
        }
        finally
        {
            stop();
        }
    }

    /// <summary>
    /// 受支持语言（en 为中性资源）。
    /// 新增语言时必须同步这里，否则「不含某提示」的断言会在新语言下漏检。
    /// </summary>
    private static readonly string[] SupportedCultures = ["en", "zh-CN", "ja", "fr", "ru"];

    /// <summary>
    /// 取资源键在所有受支持语言下的文案主体（<c>{0}</c> 占位符之前的部分）。
    /// </summary>
    private static string[] LocalizedPrefixes(string resourceKey)
    {
        return SupportedCultures
            .Select(culture => EmbeddedResourceManager.GetString(resourceKey, new CultureInfo(culture)))
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!.Split('{')[0].Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// 断言输出不含指定资源键的**任意**语言版本。
    /// 先归一化空白：Spectre 按终端宽度折行（重定向时宽度固定），
    /// 折行位置不同会把整段文案切成多行，直接 Contains 会漏检。
    /// </summary>
    private static void AssertNoLocalizedText(string output, string resourceKey)
    {
        string normalized = NormalizeWhitespace(output);

        foreach (string prefix in LocalizedPrefixes(resourceKey))
        {
            Assert.DoesNotContain(prefix, normalized, StringComparison.Ordinal);
        }
    }

    private static string NormalizeWhitespace(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// 明文传输提示只在"会出网的明文地址"上触发：回传内容是验证材料 + 明文密码，
    /// 环回地址不出网卡、HTTPS 已加密，两者都不该打扰用户。
    /// </summary>
    [Theory]
    [InlineData("https://example.com/api", false)]
    [InlineData("HTTPS://example.com/api", false)]
    [InlineData("http://example.com/api", true)]
    [InlineData("http://192.168.1.10:8080/api", true)]
    [InlineData("http://127.0.0.1:8080/api", false)]
    [InlineData("http://localhost:8080/api", false)]
    [InlineData("http://[::1]:8080/api", false)]
    [InlineData("", false)]
    [InlineData("not a url", false)]
    public void ShouldWarnInsecureOnlyForNonLoopbackPlaintext(string url, bool expected)
    {
        Assert.Equal(expected, OnlineService.ShouldWarnInsecure(url));
    }

    private static (int ExitCode, string Output) RunWithApi(string arguments)
    {
        var startInfo = new ProcessStartInfo(TestPaths.MainExePath, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // 主程序在输出重定向时把 stdout/stderr 改为 UTF-8（见 Program.Main）
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);

        var stdoutTask = process!.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        // 回传要算生产参数的内存硬证明（4 GiB / 本机 Debug 实测约 33 s）：
        // 超时必须给足，否则这条用例会在慢机上变成"主程序超时"的假失败
        Assert.True(process.WaitForExit(300_000), $"主程序执行超时：{arguments}");
        var output = stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult();

        return (process.ExitCode, output);
    }
}
