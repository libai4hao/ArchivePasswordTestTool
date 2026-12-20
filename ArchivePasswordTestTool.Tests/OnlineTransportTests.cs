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

    private static void WriteJson(HttpListenerContext context, string json)
    {
        byte[] buffer = Encoding.UTF8.GetBytes(json);
        context.Response.StatusCode = (int)HttpStatusCode.OK;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = buffer.Length;
        context.Response.OutputStream.Write(buffer);
    }

    /// <summary>最小 HttpListener 假服务端（环回随机端口），handler 处理每个请求。</summary>
    private static (int Port, Action Stop) StartServer(Action<HttpListenerContext> handler)
    {
        int port;
        HttpListener listener;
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
                    handler(context);
                    context.Response.OutputStream.Close();
                }
                catch
                {
                    // 客户端提前断开等，忽略单个请求的写回错误
                }
            }
        });

        return (port, () =>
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
        });
    }
}