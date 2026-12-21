using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ArchivePasswordTestTool.Proof;

namespace ProofServer.Tests;

/// <summary>HTTP 层：候选/票数防投毒、PoW 门禁、字节上限、字段上限、超时/并发/限流。</summary>
public sealed class ProofServerHostTests
{
    internal static readonly PowParameters FastPow = new(256, 4, 1u, laneCount: 1);

    internal sealed class TestServer : IDisposable
    {
        private readonly string _dir;
        private readonly string _url;

        public List<string> Logs { get; } = [];

        public TestServer(Action<ProofServerOptions>? configure = null)
        {
            _dir = Path.Combine(Path.GetTempPath(), "ApttProofSrvTest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            StorePath = Path.Combine(_dir, "passwords.json");
            Store = new PasswordStore(StorePath);
            int port = FreePort();
            _url = $"http://127.0.0.1:{port}/";
            Port = port;
            var options = new ProofServerOptions
            {
                Url = _url,
                Store = Store,
                Pow = FastPow,
                MaxRequestsPerMinutePerIp = 0,
                Log = message =>
                {
                    lock (Logs)
                    {
                        Logs.Add(message);
                    }
                },
            };
            configure?.Invoke(options);
            Options = options;
            Host = new ProofServerHost(options);
            Host.Start();
            Client = new HttpClient { BaseAddress = new Uri(_url), Timeout = TimeSpan.FromSeconds(20) };
        }

        public string StorePath { get; }
        public PasswordStore Store { get; }
        public ProofServerHost Host { get; }
        public ProofServerOptions Options { get; }
        public HttpClient Client { get; }
        public int Port { get; }
        public string Url => _url;

        private static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public void Dispose()
        {
            Client.Dispose();
            Host.Dispose();
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static string ErrorOf(string body)
    {
        using JsonDocument parsed = JsonDocument.Parse(body);
        return parsed.RootElement.GetProperty("error").GetString()!;
    }

    internal static ProofMaterial CreateMaterial(byte seed = 1)
    {
        byte[] header = new byte[48];
        for (int i = 0; i < header.Length; i++)
        {
            header[i] = (byte)(seed + i);
        }

        byte[] sample = [(byte)(seed * 3), (byte)(seed * 5 + 1), (byte)(seed * 7 + 2)];
        ProofMaterial? material = ProofMaterial.TryCreate(ProofFormat.SevenZip, header, sample);
        Assert.NotNull(material);
        return material!;
    }

    internal static string BuildPow(ProofMaterial material, string password) =>
        MemoryHardPow.ComputeProof(FastPow, material.Id, password);

    internal static string ReportJson(
        ProofMaterial material, string password, string result, string pow, string? headerOverride = null, int format = 1)
    {
        return JsonSerializer.Serialize(new
        {
            format,
            header = headerOverride ?? Convert.ToBase64String(material.Header),
            sample = Convert.ToBase64String(material.Sample),
            password,
            pow,
            result,
        });
    }

    internal static async Task<(HttpStatusCode Status, string Body)> PostReportAsync(
        TestServer server, ProofMaterial material, string password, string result, bool validPow = true)
    {
        string pow = validPow ? BuildPow(material, password) : "AAAA";
        using var content = new StringContent(ReportJson(material, password, result, pow), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await server.Client.PostAsync(server.Url, content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<string> ReadResponseHeadAsync(NetworkStream stream, TimeSpan timeout)
    {
        var text = new StringBuilder();
        byte[] buffer = new byte[4096];
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer, cts.Token);
                if (read == 0)
                {
                    break;
                }

                text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                if (text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }

        return text.ToString();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                Assert.Fail("等待条件超时");
            }

            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task ReportThenQueryReturnsPasswordAndId()
    {
        using var server = new TestServer();
        ProofMaterial material = CreateMaterial();

        var (status, body) = await PostReportAsync(server, material, "Correct123!", "ok");
        Assert.Equal(HttpStatusCode.OK, status);
        using (JsonDocument report = JsonDocument.Parse(body))
        {
            Assert.Equal(material.Id, report.RootElement.GetProperty("id").GetString());
        }

        using HttpResponseMessage reply = await server.Client.GetAsync(server.Url + "?id=" + material.Id);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        using JsonDocument query = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        Assert.Equal("Correct123!", query.RootElement.GetProperty("password").GetString());
    }

    [Fact]
    public async Task InvalidPowIsRejectedAndNothingIsStored()
    {
        using var server = new TestServer();
        ProofMaterial material = CreateMaterial();

        var (status, body) = await PostReportAsync(server, material, "Correct123!", "ok", validPow: false);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("工作量证明", ErrorOf(body));
        Assert.Equal(0, server.Store.Count);
        Assert.Null(server.Store.Find(material.Id));
    }

    [Fact]
    public async Task WrongOnlyReportIsNotServed()
    {
        using var server = new TestServer();
        ProofMaterial material = CreateMaterial();

        var (status, _) = await PostReportAsync(server, material, "not-it", "wrong");
        Assert.Equal(HttpStatusCode.OK, status);

        using HttpResponseMessage reply = await server.Client.GetAsync(server.Url + "?id=" + material.Id);
        Assert.Equal(HttpStatusCode.NotFound, reply.StatusCode);
    }

    [Fact]
    public async Task WrongVoteCannotOverwriteConfirmedPasswordOverHttp()
    {
        using var server = new TestServer();
        ProofMaterial material = CreateMaterial();

        Assert.Equal(HttpStatusCode.OK, (await PostReportAsync(server, material, "good", "ok")).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostReportAsync(server, material, "evil", "wrong")).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostReportAsync(server, material, "evil", "wrong")).Status);

        using HttpResponseMessage reply = await server.Client.GetAsync(server.Url + "?id=" + material.Id);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        using JsonDocument query = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        Assert.Equal("good", query.RootElement.GetProperty("password").GetString());
        Assert.Equal(2, server.Store.ListCandidates(material.Id).Count);
    }

    [Fact]
    public async Task UnknownFormatAndMalformedJsonAreRejected()
    {
        using var server = new TestServer();
        ProofMaterial material = CreateMaterial();

        string pow = BuildPow(material, "x");
        var (unknownFormat, body) = await PostReport(server, ReportJson(material, "x", "ok", pow, format: 999));
        Assert.Equal(HttpStatusCode.BadRequest, unknownFormat);
        Assert.Contains("材料", ErrorOf(body));

        using var invalid = new StringContent("{ not json", Encoding.UTF8, "application/json");
        using HttpResponseMessage reply = await server.Client.PostAsync(server.Url, invalid);
        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostReport(TestServer server, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await server.Client.PostAsync(server.Url, content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OversizedContentLengthIsRejectedBeforeReadingBody()
    {
        using var server = new TestServer(options => options.MaxBodyBytes = 1024);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
        using NetworkStream stream = tcp.GetStream();
        // 只发头、不发 2048 字节正文：服务端若真的不读正文就拒绝，应当立刻回 413
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 2048\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n"));

        string response = await ReadResponseHeadAsync(stream, TimeSpan.FromSeconds(5));
        Assert.StartsWith("HTTP/1.1 413", response);
    }

    [Fact]
    public async Task OversizedChunkedBodyIsRejectedMidStream()
    {
        using var server = new TestServer(options => options.MaxBodyBytes = 1024);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
        using NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n"));

        // 三段各 3500 字节的 chunk（共 10500 > 8192 读取块，更远超 1024 上限），不发结束块：
        // 服务端读到超限就必须立刻回 413，而不是等结束块或读完整个流
        string chunk = "DAC\r\n" + new string('a', 3500) + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(chunk + chunk + chunk));

        string response = await ReadResponseHeadAsync(stream, TimeSpan.FromSeconds(5));
        Assert.StartsWith("HTTP/1.1 413", response);
    }

    [Fact]
    public async Task OversizedFieldIsRejectedBeforeBase64Decode()
    {
        using var server = new TestServer();
        ProofMaterial material = CreateMaterial();

        // 字段长度超限但请求体仍小于 8 MiB：必须在解码/验 PoW 前以 400「字段超长」拒绝
        string tooLongHeader = new string('A', ProofServerHost.MaxHeaderBase64Chars + 4);
        var (status, body) = await PostReport(server, ReportJson(material, "x", "ok", "AAAA", headerOverride: tooLongHeader));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("字段超长", ErrorOf(body));
    }

    [Fact]
    public async Task SlowChunkedPostDoesNotBlockConcurrentGet()
    {
        using var server = new TestServer(options => options.BodyIdleTimeout = TimeSpan.FromSeconds(5));
        ProofMaterial material = CreateMaterial();

        using var slow = new TcpClient();
        await slow.ConnectAsync(IPAddress.Loopback, server.Port);
        using NetworkStream slowStream = slow.GetStream();
        await slowStream.WriteAsync(Encoding.ASCII.GetBytes(
            "POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\n\r\n"));
        await slowStream.WriteAsync(Encoding.ASCII.GetBytes("5\r\nhello\r\n"));
        await WaitUntilAsync(() => server.Host.ActiveRequests >= 1);

        var watch = Stopwatch.StartNew();
        using HttpResponseMessage response = await server.Client.GetAsync(server.Url + "?id=" + material.Id);
        watch.Stop();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.5), $"并发 GET 被慢 POST 阻塞了 {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task SlowPostTimesOutAndReleasesConcurrencySlot()
    {
        using var server = new TestServer(options =>
        {
            options.MaxConcurrentRequests = 1;
            options.BodyIdleTimeout = TimeSpan.FromMilliseconds(300);
            options.BodyTotalTimeout = TimeSpan.FromSeconds(5);
        });
        ProofMaterial material = CreateMaterial();

        using var slow = new TcpClient();
        await slow.ConnectAsync(IPAddress.Loopback, server.Port);
        using NetworkStream slowStream = slow.GetStream();
        await slowStream.WriteAsync(Encoding.ASCII.GetBytes(
            "POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\n\r\n"));
        await slowStream.WriteAsync(Encoding.ASCII.GetBytes("5\r\nhello\r\n"));
        await WaitUntilAsync(() => server.Host.ActiveRequests == 1);

        // 超过空闲超时后服务端会强制断开连接（连接被中断，收不到 HTTP 响应体），关键是槽位被释放、后续请求可继续
        var watch = Stopwatch.StartNew();
        await ReadResponseHeadAsync(slowStream, TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => server.Host.ActiveRequests == 0);
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2.5), $"慢请求超时未及时释放槽位：{watch.ElapsedMilliseconds} ms");

        using HttpResponseMessage response = await server.Client.GetAsync(server.Url + "?id=" + material.Id);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ConcurrencyLimitReturns503InsteadOfUnboundedGrowth()
    {
        using var server = new TestServer(options =>
        {
            options.MaxConcurrentRequests = 1;
            options.BodyIdleTimeout = TimeSpan.FromSeconds(10);
            options.BodyTotalTimeout = TimeSpan.FromSeconds(20);
        });
        ProofMaterial material = CreateMaterial();

        using var slow = new TcpClient();
        await slow.ConnectAsync(IPAddress.Loopback, server.Port);
        using NetworkStream slowStream = slow.GetStream();
        await slowStream.WriteAsync(Encoding.ASCII.GetBytes(
            "POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\n\r\n"));
        await slowStream.WriteAsync(Encoding.ASCII.GetBytes("5\r\nhello\r\n"));
        await WaitUntilAsync(() => server.Host.ActiveRequests == 1);

        using HttpResponseMessage response = await server.Client.GetAsync(server.Url + "?id=" + material.Id);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task SubmissionRateLimitReturns429()
    {
        using var server = new TestServer(options => options.MaxRequestsPerMinutePerIp = 2);

        var first = await PostReport(server, "{}");
        var second = await PostReport(server, "{}");
        var third = await PostReport(server, "{}");

        Assert.Equal(HttpStatusCode.BadRequest, first.Status);
        Assert.Equal(HttpStatusCode.BadRequest, second.Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.Status);
    }

    [Fact]
    public void NonLoopbackListenAddressIsRefused()
    {
        Assert.False(Program.IsLoopbackUrl("http://0.0.0.0:8080/", out _));
        Assert.False(Program.IsLoopbackUrl("http://192.168.1.10:8080/", out _));
        Assert.False(Program.IsLoopbackUrl("ftp://127.0.0.1/", out _));
        Assert.True(Program.IsLoopbackUrl("http://127.0.0.1:8080/", out _));
        Assert.True(Program.IsLoopbackUrl("http://localhost:8080/", out _));
        Assert.True(Program.IsLoopbackUrl("http://[::1]:8080/", out _));
    }
}