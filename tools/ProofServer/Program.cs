using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArchivePasswordTestTool.Proof;

namespace ProofServer;

/// <summary>
/// 在线共享服务的**最小参考实现**：一个 id 对应一个密码，提交时校验内存硬工作量证明。
/// 协议见 <c>docs/ONLINE-SHARE-PROOF.md</c>；客户端是同一仓库里的 ArchivePasswordTestTool。
/// <para>
/// 只做三件事：<br/>
/// 1. <c>GET  ?id=</c> → 200 <c>{"password"}</c> / 404；<br/>
/// 2. <c>POST</c> → 从请求里的 <c>header</c>/<c>sample</c> **自己重算 id**（不信任请求里的任何 id），
///    用常数内存验过 PoW 才写库；<br/>
/// 3. 回 <c>{"id"}</c>：客户端拿它比对本地 id，不一致就告警——这是两端规范化漂移的唯一信号。
/// </para>
/// </summary>
internal static class Program
{
    /// <summary>请求体上限：header(≤1 MiB) + sample(≤1 KiB) + PoW(≈275 KiB) 的 base64 再加 JSON 外壳</summary>
    private const long MaxBodyBytes = 8 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static int Main(string[] args)
    {
        if (!TryParseArguments(args, out string url, out string storePath))
        {
            Console.WriteLine("""
                用法：ProofServer [--url http://127.0.0.1:8080/] [--store passwords.json]

                  --url    监听地址（必须带结尾斜杠；默认 http://127.0.0.1:8080/）
                  --store  密码库文件（默认当前目录下 passwords.json）
                """);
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

        using var listener = new HttpListener();
        listener.Prefixes.Add(url);

        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"无法监听 {url}：{ex.Message}");
            return 1;
        }

        Console.WriteLine($"监听 {url}，密码库 {Path.GetFullPath(storePath)}（已有 {store.Count} 条）");
        Console.WriteLine("Ctrl+C 结束");

        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = listener.GetContext();
            }
            catch (Exception)
            {
                // 监听被关闭（Ctrl+C）时 GetContext 抛异常，正常退出
                break;
            }

            // 单个连接的解析/校验失败只影响该请求：任何异常都回 500 并继续服务
            try
            {
                Handle(context, store);
            }
            catch (Exception ex)
            {
                TryWriteJson(context, HttpStatusCode.InternalServerError, new ErrorReply(ex.Message));
            }
        }

        return 0;
    }

    private static void Handle(HttpListenerContext context, PasswordStore store)
    {
        string method = context.Request.HttpMethod;

        if (method == "GET")
        {
            HandleQuery(context, store);
            return;
        }

        if (method == "POST")
        {
            HandleReport(context, store);
            return;
        }

        TryWriteJson(context, HttpStatusCode.MethodNotAllowed, new ErrorReply("只支持 GET / POST"));
    }

    /// <summary>查询：?id=xxx → 200 {"password"} 或 404（无记录与 id 形状不合法都算无记录）</summary>
    private static void HandleQuery(HttpListenerContext context, PasswordStore store)
    {
        string? id = context.Request.QueryString["id"];

        if (string.IsNullOrEmpty(id) || !ProofCanonical.IsWellFormedId(id))
        {
            TryWriteJson<ErrorReply>(context, HttpStatusCode.NotFound, null);
            return;
        }

        string? password = store.Find(id);
        if (password is null)
        {
            Log($"查询 {Short(id)} → 无记录");
            TryWriteJson<ErrorReply>(context, HttpStatusCode.NotFound, null);
            return;
        }

        Log($"查询 {Short(id)} → 命中");
        TryWriteJson(context, HttpStatusCode.OK, new PasswordReply(password));
    }

    /// <summary>
    /// 回传：重算 id、验 PoW、写库。
    /// <para>
    /// 顺序不能换：**先重算 id 再验 PoW**。PoW 的 seed 里含 id，用请求里的 id 去验等于让提交方
    /// 自己指定索引键——那正是旧契约被投毒的原因。
    /// </para>
    /// </summary>
    private static void HandleReport(HttpListenerContext context, PasswordStore store)
    {
        if (context.Request.ContentLength64 > MaxBodyBytes)
        {
            Log("回传 → 请求体过大，拒绝");
            TryWriteJson(context, HttpStatusCode.RequestEntityTooLarge, new ErrorReply("请求体过大"));
            return;
        }

        string body;
        using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
        {
            body = reader.ReadToEnd();
        }

        if (body.Length > MaxBodyBytes)
        {
            Log("回传 → 请求体过大，拒绝");
            TryWriteJson(context, HttpStatusCode.RequestEntityTooLarge, new ErrorReply("请求体过大"));
            return;
        }

        OnlineReportRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(body, SourceGenerationContext.Default.OnlineReportRequest);
        }
        catch (JsonException ex)
        {
            Log($"回传 → JSON 解析失败：{ex.Message}");
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("请求体不是合法 JSON"));
            return;
        }

        if (request is null)
        {
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("请求体为空"));
            return;
        }

        byte[] header;
        byte[] sample;
        try
        {
            header = Convert.FromBase64String(request.Header ?? string.Empty);
            sample = Convert.FromBase64String(request.Sample ?? string.Empty);
        }
        catch (FormatException)
        {
            Log("回传 → base64 解码失败");
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("header/sample 必须是 base64"));
            return;
        }

        // 材料尺寸与格式合法性由客户端的同一份实现判定，服务端不做第二套规则
        ProofMaterial? material = ProofMaterial.TryCreate((ProofFormat)request.Format, header, sample);
        if (material is null)
        {
            Log($"回传 → 材料不合法（format={request.Format} header={header.Length} sample={sample.Length}）");
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("验证材料不合法"));
            return;
        }

        string password = request.Password ?? string.Empty;
        if (password.Length == 0)
        {
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("密码为空"));
            return;
        }

        // 常数内存、毫秒级：这是让「批量伪造」不可行的关键不对称。
        // Verify 自己会处理 base64 与结构非法（一律返回 false），所以这里不再单独解码。
        if (!MemoryHardPow.Verify(MemoryHardPow.Production, material.Id, password, request.Pow ?? string.Empty))
        {
            Log($"回传 {Short(material.Id)} → 工作量证明校验失败");
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("工作量证明校验失败"));
            return;
        }

        string result = request.Result == "ok" ? "ok" : "wrong";
        bool created = store.Put(material.Id, password, result);
        Log($"回传 {Short(material.Id)} → {(created ? "新建" : "更新")}（result={result}，共 {store.Count} 条）");

        TryWriteJson(context, HttpStatusCode.OK, new ReportReply(material.Id));
    }

    private static void TryWriteJson<T>(HttpListenerContext context, HttpStatusCode status, T? payload)
    {
        try
        {
            context.Response.StatusCode = (int)status;

            if (payload is null)
            {
                context.Response.ContentLength64 = 0;
            }
            else
            {
                byte[] buffer = Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(payload, typeof(T), SourceGenerationContext.Default));
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = buffer.Length;
                context.Response.OutputStream.Write(buffer);
            }

            context.Response.OutputStream.Close();
        }
        catch
        {
            // 客户端提前断开：单个请求的写回失败不值得中断服务
        }
    }

    /// <summary>日志里只打 id 前 12 位：完整 id 不是秘密，但没必要时时刷屏</summary>
    private static string Short(string id) => id.Length <= 12 ? id : id[..12];

    private static void Log(string message) =>
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");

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
