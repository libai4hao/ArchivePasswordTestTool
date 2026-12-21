using System.Text.Json.Serialization;

namespace ProofServer;

/// <summary>
/// 在线共享服务的**最小参考实现（仅本机验证用，禁止直接暴露公网）**：
/// 一个 id 对应多个候选 + ok/wrong 票数，提交时校验内存硬工作量证明。
/// 协议见 <c>docs/ONLINE-SHARE-PROOF.md</c>；客户端是同一仓库里的 ArchivePasswordTestTool。
/// <para>
/// 只做三件事：<br/>
/// 1. <c>GET  ?id=</c> → 200 <c>{"password"}</c> / 404；<br/>
/// 2. <c>POST</c> → 从请求里的 <c>header</c>/<c>sample</c> <b>自己重算 id</b>（不信任请求里的任何 id），
///    用常数内存验过 PoW 才写库；每次提交只给自己的候选加一票，不能覆盖别的密码；<br/>
/// 3. 回 <c>{"id"}</c>：客户端拿它比对本地 id，不一致就告警——这是两端规范化漂移的唯一信号。
/// </para>
/// <para>
/// PoW 只证明提交方付出了内存成本，不证明密码正确：客户端拿到候选后仍必须自己完整解包验证。
/// </para>
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        if (!TryParseArguments(args, out string url, out string storePath))
        {
            Console.WriteLine("""
                用法：ProofServer [--url http://127.0.0.1:8080/] [--store passwords.json]

                  --url    监听地址（仅允许本机回环地址；必须带结尾斜杠；默认 http://127.0.0.1:8080/）
                  --store  密码库文件（默认当前目录下 passwords.json）
                """);
            return 2;
        }

        if (!IsLoopbackUrl(url, out string? reason))
        {
            // 参考实现没有认证/独立验密/防滥用/数据库事务，不提供公网部署开关
            Console.Error.WriteLine($"{reason}：本参考实现仅允许监听本机回环地址（127.0.0.1 / localhost / [::1]）");
            return 2;
        }

        PasswordStore store;
        try
        {
            store = new PasswordStore(storePath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        var options = new ProofServerOptions
        {
            Url = url,
            Store = store,
            Log = message => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}"),
        };

        using var host = new ProofServerHost(options);
        try
        {
            host.Start();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"无法监听 {url}：{ex.Message}");
            return 1;
        }

        Console.WriteLine($"监听 {url}，密码库 {Path.GetFullPath(storePath)}（已有 {store.Count} 条）");
        Console.WriteLine("Ctrl+C 结束");

        using var exit = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            exit.Set();
        };
        exit.Wait();

        return 0;
    }

    internal static bool IsLoopbackUrl(string url, out string? reason)
    {
        reason = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            reason = $"地址不合法：{url}";
            return false;
        }

        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("127.0.0.1", StringComparison.Ordinal)
            || uri.Host.Equals("[::1]", StringComparison.Ordinal)
            || uri.Host.Equals("::1", StringComparison.Ordinal))
        {
            return true;
        }

        reason = $"不允许监听非回环地址 {uri.Host}";
        return false;
    }

    private static bool TryParseArguments(string[] args, out string url, out string storePath)
    {
        url = "http://127.0.0.1:8080/";
        storePath = "passwords.json";

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--url" when i + 1 < args.Length:
                    url = args[++i];
                    break;
                case "--store" when i + 1 < args.Length:
                    storePath = args[++i];
                    break;
                default:
                    return false;
            }
        }

        // HttpListener 要求前缀以 "/" 结尾，缺了会以「参数无效」失败——在这里补齐，不让用户踩
        if (!url.EndsWith('/'))
        {
            url += "/";
        }

        return true;
    }
}

/// <summary>查询响应</summary>
internal sealed class PasswordReply(string password)
{
    [JsonPropertyName("password")]
    public string Password { get; } = password;
}

/// <summary>回传响应：服务端从材料重算出的 id</summary>
internal sealed class ReportReply(string id)
{
    [JsonPropertyName("id")]
    public string Id { get; } = id;
}

/// <summary>错误响应</summary>
internal sealed class ErrorReply(string error)
{
    [JsonPropertyName("error")]
    public string Error { get; } = error;
}

/// <summary>回传请求（字段名与客户端一致；多余的字段一律忽略）</summary>
internal sealed class OnlineReportRequest
{
    [JsonPropertyName("format")]
    public int Format { get; set; }

    [JsonPropertyName("header")]
    public string? Header { get; set; }

    [JsonPropertyName("sample")]
    public string? Sample { get; set; }

    [JsonPropertyName("password")]
    public string? Password { get; set; }

    [JsonPropertyName("pow")]
    public string? Pow { get; set; }

    [JsonPropertyName("result")]
    public string? Result { get; set; }
}

/// <summary>JSON 源生成：不依赖反射，裁剪/单文件场景同样可用</summary>
[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(PasswordReply))]
[JsonSerializable(typeof(ReportReply))]
[JsonSerializable(typeof(ErrorReply))]
[JsonSerializable(typeof(OnlineReportRequest))]
internal partial class SourceGenerationContext : JsonSerializerContext
{
}