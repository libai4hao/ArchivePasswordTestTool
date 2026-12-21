using System.Net;
using System.Net.Sockets;
using System.Text;
using ArchivePasswordTestTool.Proof;
using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 在线客户端传输层加固（PR-3）：
/// - 只接受 http(s) 地址（file:// 等一律拒绝）；
/// - 禁止自动跟随重定向：回传请求体带验证材料与明文密码，3xx 不得把请求带到对端指定的主机；
/// - 响应体大小有硬上限：超限立即拒绝，不把任意长度响应整体读进内存。
/// </summary>
public sealed class OnlineTransportTests
{
    [Theory]
    [InlineData("http://127.0.0.1:1", true)]
    [InlineData("http://127.0.0.1:8080/api", true)]
    [InlineData("https://example.com/api", true)]
    [InlineData("HTTPS://example.com/api", true)]
    [InlineData("ftp://example.com/api", false)]
    [InlineData("file:///C:/secret.txt", false)]
    [InlineData("/relative/path", false)]
    [InlineData("", false)]
    [InlineData("not a url", false)]
    public void IsSupportedUrlAcceptsOnlyAbsoluteHttpOrHttps(string url, bool expected)
    {
        Assert.Equal(expected, OnlineService.IsSupportedUrl(url));
    }

    [Fact]
    public void InvalidUrlThrowsBeforeAnyRequest()
    {
        byte[] header = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        byte[] sample = Enumerable.Repeat((byte)0x5A, 96).ToArray();
        ProofMaterial material = ProofMaterial.TryCreate(ProofFormat.ZipCrypto, header, sample)!;

        Assert.Throws<ArgumentException>(() => OnlineService.QueryPassword("ftp://127.0.0.1/api", material.Id));
        Assert.Throws<ArgumentException>(() => OnlineService.ReportPassword("file:///C:/x", material, "pw", found: false));
    }

    /// <summary>查询路径：3xx 不跟随、按失败处理，重定向目标收不到任何请求。</summary>
    [Fact]
    public void QueryPasswordDoesNotFollowRedirects()
    {
        int stolenCount = 0;
        var target = StartServer(context =>
        {
            Interlocked.Increment(ref stolenCount);
            WriteJson(context, "{}");
        });

        var attacker = StartServer(context =>
        {
            context.Response.StatusCode = (int)HttpStatusCode.Redirect;
            context.Response.RedirectLocation = $"http://127.0.0.1:{target.Port}/steal";
            context.Response.ContentLength64 = 0;
        });

        try
        {
            Assert.Throws<HttpRequestException>(() => OnlineService.QueryPassword($"http://127.0.0.1:{attacker.Port}", "id123"));
            Assert.Equal(0, Volatile.Read(ref stolenCount));
        }
        finally
        {
            attacker.Stop();
            target.Stop();
        }
    }

    /// <summary>
    /// 回传路径（带明文密码）：307 重定向保留请求体，若自动跟随等于把密码送给对端指定的主机；
    /// 必须按非 2xx 失败，且目标主机零请求。
    /// </summary>
    [Fact]
    public void ReportPasswordDoesNotFollowRedirects()
    {
        byte[] header = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        byte[] sample = Enumerable.Repeat((byte)0x5A, 96).ToArray();
        ProofMaterial material = ProofMaterial.TryCreate(ProofFormat.ZipCrypto, header, sample)!;
        var parameters = new PowParameters(blockCount: 256, revealCount: 4, passes: 1, laneCount: 1);

        int stolenCount = 0;
        var target = StartServer(context =>
        {
            Interlocked.Increment(ref stolenCount);
            WriteJson(context, "{}");
        });

        var attacker = StartServer(context =>
        {
            context.Response.StatusCode = (int)HttpStatusCode.TemporaryRedirect;
            context.Response.RedirectLocation = $"http://127.0.0.1:{target.Port}/steal";
            context.Response.ContentLength64 = 0;
        });

        try
        {
            Assert.Throws<HttpRequestException>(() =>
                OnlineService.ReportPassword($"http://127.0.0.1:{attacker.Port}", material, "Secret123", found: true, parameters));
            Assert.Equal(0, Volatile.Read(ref stolenCount));
        }
        finally
        {
            attacker.Stop();
            target.Stop();
        }
    }

    /// <summary>响应体超过上限（64 KiB）立即拒绝，不整体读入。</summary>
    [Fact]
    public void OversizedQueryResponseIsRejected()
    {
        string huge = "{\"password\":\"" + new string('a', OnlineService.MaxResponseBytes + 1024) + "\"}";
        var server = StartServer(context => WriteJson(context, huge));
        try
        {
            var ex = Assert.Throws<InvalidDataException>(() =>
                OnlineService.QueryPassword($"http://127.0.0.1:{server.Port}", "id123"));
            Assert.Equal(Resources.OnlineResponseTooLarge, ex.Message);
        }
        finally
        {
            server.Stop();
        }
    }

    /// <summary>正常大小的响应仍能解析（超限测试的正向对照）。</summary>
    [Fact]
    public void NormalQueryResponseIsAccepted()
    {
        var server = StartServer(context => WriteJson(context, "{\"password\":\"SharedPw123\"}"));
        try
        {
            Assert.Equal("SharedPw123", OnlineService.QueryPassword($"http://127.0.0.1:{server.Port}", "id123"));
        }
        finally
        {
            server.Stop();
        }
    }

    private static void WriteJson(FakeHttpContext context, string json)
    {
        byte[] buffer = Encoding.UTF8.GetBytes(json);
        context.Response.StatusCode = (int)HttpStatusCode.OK;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = buffer.Length;
        context.Response.OutputStream.Write(buffer, 0, buffer.Length);
    }

    private sealed class FakeHttpRequest(string method, string target)
    {
        public string Method { get; } = method;

        public string Target { get; } = target;
    }

    private sealed class FakeHttpResponse
    {
        public int StatusCode { get; set; } = (int)HttpStatusCode.OK;

        public string? ContentType { get; set; }

        public string? RedirectLocation { get; set; }

        /// <summary>仅保留与 HttpListenerResponse 同名的赋值接口；实际长度以写入 OutputStream 的字节为准。</summary>
        public long ContentLength64 { get; set; }

        public MemoryStream OutputStream { get; } = new();
    }

    private sealed class FakeHttpContext(FakeHttpRequest request)
    {
        public FakeHttpRequest Request { get; } = request;

        public FakeHttpResponse Response { get; } = new();
    }

    /// <summary>
    /// 最小假 HTTP 服务端（环回随机端口，直接走 TcpListener）。
    /// <para>
    /// 不用 HttpListener：它依赖 Windows HTTP.sys，CI 上偶发请求迟迟不返回，客户端只能等 5 秒
    /// 超时并抛 TaskCanceledException 掩盖真实断言；裸 TCP 每次显式写响应头、Content-Length 与
    /// Connection: close，行为确定。handler 抛异常时返回 500 并带异常文本，便于定位。
    /// </para>
    /// <para>
    /// 验收与每条连接都用独立后台线程，不占线程池：<see cref="OnlineService"/> 同步阻塞等待静态
    /// <see cref="HttpClient"/>（5 秒超时），并行跑全量测试时线程池可能被其它同步阻塞用例占满，
    /// 若假服务端也排在线程池上，回环响应会晚于 5 秒，表现为本类用例偶发超时。
    /// </para>
    /// </summary>
    private static (int Port, Action Stop) StartServer(Action<FakeHttpContext> handler)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource();
        var workers = new List<Thread>();
        var workersLock = new object();

        var acceptThread = new Thread(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch (Exception)
                {
                    return;
                }

                var worker = new Thread(() => ServeOnce(client, handler))
                {
                    IsBackground = true,
                    Name = "OnlineTransportTests-fake-http",
                };
                lock (workersLock)
                {
                    workers.Add(worker);
                }
                worker.Start();
            }
        })
        {
            IsBackground = true,
            Name = "OnlineTransportTests-accept",
        };
        acceptThread.Start();

        return (port, () =>
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }

            try
            {
                listener.Stop();
            }
            catch
            {
            }

            try
            {
                acceptThread.Join(2000);
            }
            catch
            {
            }

            Thread[] snapshot;
            lock (workersLock)
            {
                snapshot = [.. workers];
            }
            foreach (Thread worker in snapshot)
            {
                try
                {
                    worker.Join(2000);
                }
                catch
                {
                }
            }

            cts.Dispose();
        });
    }

    private static void ServeOnce(TcpClient client, Action<FakeHttpContext> handler)
    {
        using (client)
        {
            try
            {
                using NetworkStream stream = client.GetStream();
                stream.ReadTimeout = 5000;
                stream.WriteTimeout = 5000;

                if (!TryReadRequest(stream, out string method, out string target))
                {
                    return;
                }

                var context = new FakeHttpContext(new FakeHttpRequest(method, target));
                try
                {
                    handler(context);
                }
                catch (Exception ex)
                {
                    context.Response.StatusCode = 500;
                    context.Response.OutputStream.SetLength(0);
                    byte[] error = Encoding.UTF8.GetBytes(ex.ToString());
                    context.Response.OutputStream.Write(error, 0, error.Length);
                }

                byte[] body = context.Response.OutputStream.ToArray();
                var head = new StringBuilder();
                head.Append("HTTP/1.1 ").Append(context.Response.StatusCode).Append(' ')
                    .Append(ReasonPhrase(context.Response.StatusCode)).Append("\r\n");
                if (context.Response.ContentType is not null)
                {
                    head.Append("Content-Type: ").Append(context.Response.ContentType).Append("\r\n");
                }

                if (context.Response.RedirectLocation is not null)
                {
                    head.Append("Location: ").Append(context.Response.RedirectLocation).Append("\r\n");
                }

                head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
                head.Append("Connection: close\r\n\r\n");

                byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
                stream.Write(headBytes, 0, headBytes.Length);
                if (body.Length > 0)
                {
                    stream.Write(body, 0, body.Length);
                }

                stream.Flush();
                client.Client.Shutdown(SocketShutdown.Send);
            }
            catch
            {
                // 客户端提前断开等：忽略单个连接的读写异常
            }
        }
    }

    private static bool TryReadRequest(NetworkStream stream, out string method, out string target)
    {
        method = string.Empty;
        target = string.Empty;

        var headerBuffer = new MemoryStream();
        byte[] chunk = new byte[1024];
        int headerEnd = -1;

        while (headerEnd < 0 && headerBuffer.Length < 64 * 1024)
        {
            int read = stream.Read(chunk, 0, chunk.Length);
            if (read <= 0)
            {
                return false;
            }

            headerBuffer.Write(chunk, 0, read);
            headerEnd = FindHeaderEnd(headerBuffer.GetBuffer(), (int)headerBuffer.Length);
        }

        if (headerEnd < 0)
        {
            return false;
        }

        byte[] raw = headerBuffer.ToArray();
        string headerText = Encoding.ASCII.GetString(raw, 0, headerEnd);
        string[] lines = headerText.Split("\r\n");
        if (lines.Length == 0)
        {
            return false;
        }

        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2)
        {
            return false;
        }

        method = requestLine[0];
        target = requestLine[1];

        int contentLength = 0;
        foreach (string line in lines)
        {
            const string prefix = "Content-Length:";
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line[prefix.Length..].Trim(), out int parsed)
                && parsed > 0)
            {
                contentLength = parsed;
            }
        }

        int bodyBytesRead = raw.Length - (headerEnd + 4);
        int remainingBody = Math.Max(0, contentLength - bodyBytesRead);
        while (remainingBody > 0)
        {
            int read = stream.Read(chunk, 0, Math.Min(chunk.Length, remainingBody));
            if (read <= 0)
            {
                return false;
            }

            remainingBody -= read;
        }

        return true;
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (int i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static string ReasonPhrase(int statusCode) => statusCode switch
    {
        200 => "OK",
        302 => "Found",
        307 => "Temporary Redirect",
        500 => "Internal Server Error",
        _ => "Status",
    };
}