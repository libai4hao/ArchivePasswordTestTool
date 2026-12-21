using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using ArchivePasswordTestTool.Proof;

namespace ProofServer;

/// <summary>ProofServer 运行时配置（测试可逐项覆盖：小 PoW 参数、较短的超时、较低的上限）。</summary>
internal sealed class ProofServerOptions
{
    public string Url { get; set; } = "http://127.0.0.1:8080/";

    public required PasswordStore Store { get; set; }

    /// <summary>请求体字节上限（默认 8 MiB，覆盖 header 1 MiB + sample + PoW 的 base64 与 JSON 外壳）</summary>
    public long MaxBodyBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>同时处理的请求数上限；超过直接 503，而不是无限开线程</summary>
    public int MaxConcurrentRequests { get; set; } = 32;

    /// <summary>读请求体时单次等待数据的空闲超时</summary>
    public TimeSpan BodyIdleTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>读完整请求体的总时长上限</summary>
    public TimeSpan BodyTotalTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>每个来源 IP 每分钟最多提交多少次回传；&lt;= 0 关闭限流（仅测试用）</summary>
    public int MaxRequestsPerMinutePerIp { get; set; } = 30;

    /// <summary>PoW 参数；生产为 4 GiB，测试可注入小块数参数</summary>
    public PowParameters Pow { get; set; } = PowParameters.Production;

    /// <summary>日志输出（默认丢弃；Program 注入带时间戳的 Console.WriteLine）</summary>
    public Action<string>? Log { get; set; }
}

/// <summary>
/// 参考实现的事件循环：
/// <list type="bullet">
/// <item>每个连接在线程池任务中处理，互不阻塞（慢速滴灌一个连接不会卡住其它 GET）；</item>
/// <item>并发槽位有上限（<see cref="SemaphoreSlim"/>），读请求体前先按 IP 限流；</item>
/// <item>请求体边读边计字节，chunked/无长度请求同样受 <see cref="ProofServerOptions.MaxBodyBytes"/> 约束；</item>
/// <item>字段长度在 base64 解码之前检查，超限直接 400。</item>
/// </list>
/// </summary>
internal sealed class ProofServerHost : IDisposable
{
    /// <summary>header 的 base64 字符数上限（含填充，对应 1 MiB 原始字节）</summary>
    internal const int MaxHeaderBase64Chars = ((ProofLimits.HeaderMaxBytes + 2) / 3) * 4;

    /// <summary>sample 的 base64 字符数上限（对应 1056 字节原始数据）</summary>
    internal const int MaxSampleBase64Chars = ((ProofLimits.SampleMaxBytes + 2) / 3) * 4;

    /// <summary>密码长度上限（UTF-16 字符数）：远大于任何真实密码，防止靠超长字符串拖慢 PoW/落盘</summary>
    internal const int MaxPasswordChars = 4096;

    /// <summary>PoW 证明 base64 字符数上限：生产证明 269 KiB → base64 约 367 KiB，留足余量</summary>
    internal const int MaxPowBase64Chars = 512 * 1024;

    private readonly ProofServerOptions options;
    private readonly HttpListener listener = new();
    private readonly SemaphoreSlim slots;
    private readonly ConcurrentDictionary<string, RateWindow> rateLimits = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stopping = new();
    private Task? acceptLoop;
    private int activeRequests;
    private bool disposed;

    public ProofServerHost(ProofServerOptions options)
    {
        this.options = options;
        slots = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentRequests));
    }

    /// <summary>当前正在处理的请求数（测试用：验证并发槽位会释放）</summary>
    public int ActiveRequests => Volatile.Read(ref activeRequests);

    public void Start()
    {
        listener.Prefixes.Add(options.Url);
        listener.Start();
        acceptLoop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().WaitAsync(stopping.Token).ConfigureAwait(false);
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => ProcessAsync(context));
        }
    }

    private async Task ProcessAsync(HttpListenerContext context)
    {
        if (!slots.Wait(0))
        {
            Log("并发已满 → 503");
            TryWriteJson(context, HttpStatusCode.ServiceUnavailable, new ErrorReply("服务繁忙，请稍后重试"), closeConnection: true);
            return;
        }

        Interlocked.Increment(ref activeRequests);
        try
        {
            await HandleAsync(context, stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryWriteJson(context, HttpStatusCode.RequestTimeout, new ErrorReply("请求超时"), closeConnection: true);
        }
        catch (Exception ex)
        {
            // 单个连接的解析/校验失败只影响该请求
            Log($"请求处理异常：{ex.Message}");
            TryWriteJson(context, HttpStatusCode.InternalServerError, new ErrorReply("服务器内部错误"), closeConnection: true);
        }
        finally
        {
            Interlocked.Decrement(ref activeRequests);
            slots.Release();
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string method = context.Request.HttpMethod;

        if (method == "GET")
        {
            HandleQuery(context);
            return;
        }

        if (method == "POST")
        {
            await HandleReportAsync(context, cancellationToken).ConfigureAwait(false);
            return;
        }

        TryWriteJson(context, HttpStatusCode.MethodNotAllowed, new ErrorReply("只支持 GET / POST"), closeConnection: true);
    }

    /// <summary>查询：?id=xxx → 200 {"password"} 或 404（无记录与 id 形状不合法都算无记录）</summary>
    private void HandleQuery(HttpListenerContext context)
    {
        string? id = context.Request.QueryString["id"];

        if (string.IsNullOrEmpty(id) || !ProofCanonical.IsWellFormedId(id))
        {
            TryWriteJson<ErrorReply>(context, HttpStatusCode.NotFound, null);
            return;
        }

        string? password = options.Store.Find(id);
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
    /// 回传：限流 → 字节上限 → 字段长度 → JSON → 重算 id → 验 PoW → 记一票。
    /// <para>
    /// 顺序不能换：<b>先重算 id 再验 PoW</b>。PoW 的 seed 里含 id，用请求里的 id 去验等于让提交方
    /// 自己指定索引键——那正是旧契约被投毒的原因。
    /// </para>
    /// </summary>
    private async Task HandleReportAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string remote = context.Request.RemoteEndPoint?.Address?.ToString() ?? "unknown";
        if (!TryConsumeRateLimit(remote))
        {
            Log($"回传 {remote} → 触发限流");
            try
            {
                context.Response.Headers["Retry-After"] = "60";
            }
            catch (Exception)
            {
                // 响应头写入失败不影响回 429
            }

            TryWriteJson(context, HttpStatusCode.TooManyRequests, new ErrorReply("请求过于频繁，请稍后重试"), closeConnection: true);
            return;
        }

        // 已知长度：不读一个字节就拒绝
        if (context.Request.ContentLength64 > options.MaxBodyBytes)
        {
            Log("回传 → 请求体过大（Content-Length），拒绝");
            TryWriteJson(context, HttpStatusCode.RequestEntityTooLarge, new ErrorReply("请求体过大"), closeConnection: true);
            return;
        }

        BodyReadResult bodyResult = await RequestBodyReader.ReadAsync(
            context.Request.InputStream,
            options.MaxBodyBytes,
            options.BodyIdleTimeout,
            options.BodyTotalTimeout,
            cancellationToken,
            abortOnTimeout: () => AbortConnection(context)).ConfigureAwait(false);

        if (bodyResult.Status == BodyReadStatus.TooLarge)
        {
            Log("回传 → 请求体过大（流式读取超限），拒绝");
            TryWriteJson(context, HttpStatusCode.RequestEntityTooLarge, new ErrorReply("请求体过大"), closeConnection: true);
            return;
        }

        if (bodyResult.Status == BodyReadStatus.TimedOut)
        {
            // 连接已在超时点被强制中断：尽力写一次 408（多数情况下客户端只看到连接关闭），然后释放槽位
            Log("回传 → 读取请求体超时，断开连接");
            TryWriteJson(context, HttpStatusCode.RequestTimeout, new ErrorReply("读取请求体超时"), closeConnection: true);
            return;
        }

        OnlineReportRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(bodyResult.Body!, SourceGenerationContext.Default.OnlineReportRequest);
        }
        catch (JsonException ex)
        {
            Log($"回传 → JSON 解析失败：{ex.Message}");
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("请求体不是合法 JSON"), closeConnection: true);
            return;
        }

        if (request is null)
        {
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("请求体为空"), closeConnection: true);
            return;
        }

        // 字段长度检查放在 base64 解码之前：避免为一个超长字段先分配数 MiB 的解码缓冲
        if (request.Header is { Length: > MaxHeaderBase64Chars }
            || request.Sample is { Length: > MaxSampleBase64Chars }
            || request.Pow is { Length: > MaxPowBase64Chars }
            || request.Password is { Length: > MaxPasswordChars })
        {
            Log("回传 → 字段超长，拒绝");
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("字段超长"), closeConnection: true);
            return;
        }

        if (request.Format is < 1 or > byte.MaxValue || !Enum.IsDefined(typeof(ProofFormat), (byte)request.Format))
        {
            Log($"回传 → 未知格式 {request.Format}");
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("验证材料不合法"), closeConnection: true);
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
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("header/sample 必须是 base64"), closeConnection: true);
            return;
        }

        // 材料尺寸由客户端的同一份实现判定，服务端不做第二套规则
        ProofMaterial? material = ProofMaterial.TryCreate((ProofFormat)request.Format, header, sample);
        if (material is null)
        {
            Log($"回传 → 材料不合法（format={request.Format} header={header.Length} sample={sample.Length}）");
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("验证材料不合法"), closeConnection: true);
            return;
        }

        string password = request.Password ?? string.Empty;
        if (password.Length == 0)
        {
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("密码为空"), closeConnection: true);
            return;
        }

        // 常数内存、毫秒级：这是让「批量伪造」不可行的关键不对称。
        // Verify 自己会处理 base64 与结构非法（一律返回 false），所以这里不再单独解码。
        if (!MemoryHardPow.Verify(options.Pow, material.Id, password, request.Pow ?? string.Empty))
        {
            Log($"回传 {Short(material.Id)} → 工作量证明校验失败");
            TryWriteJson(context, HttpStatusCode.BadRequest, new ErrorReply("工作量证明校验失败"), closeConnection: true);
            return;
        }

        string result = request.Result == "ok" ? "ok" : "wrong";
        PutOutcome put = options.Store.Put(material.Id, password, result);
        if (put.Stored)
        {
            Log($"回传 {Short(material.Id)} → {(put.CreatedEntry ? "新建条目" : put.AddedCandidate ? "新增候选" : "追加投票")}"
                + $"（result={result} ok={put.OkVotes} wrong={put.WrongVotes}，共 {options.Store.Count} 条）");
        }
        else
        {
            Log($"回传 {Short(material.Id)} → 候选已满（{PasswordStore.MaxCandidatesPerId}），拒绝新候选");
        }

        TryWriteJson(context, HttpStatusCode.OK, new ReportReply(material.Id), closeConnection: true);
    }

    private bool TryConsumeRateLimit(string ip)
    {
        int limit = options.MaxRequestsPerMinutePerIp;
        if (limit <= 0)
        {
            return true;
        }

        DateTime now = DateTime.UtcNow;
        RateWindow window = rateLimits.GetOrAdd(ip, _ => new RateWindow { Start = now });
        lock (window)
        {
            if (now - window.Start >= TimeSpan.FromMinutes(1))
            {
                window.Start = now;
                window.Count = 0;
            }

            if (window.Count >= limit)
            {
                return false;
            }

            window.Count++;
        }

        if (rateLimits.Count > 4096)
        {
            // 来源 IP 很多时顺手清理过期窗口，避免字典无限增长
            foreach (KeyValuePair<string, RateWindow> pair in rateLimits)
            {
                if (now - pair.Value.Start >= TimeSpan.FromMinutes(2))
                {
                    rateLimits.TryRemove(pair);
                }
            }
        }

        return true;
    }

    /// <summary>超时/拒绝时强制断开底层连接，解除阻塞中的请求体读取</summary>
    private static void AbortConnection(HttpListenerContext context)
    {
        try
        {
            context.Response.Abort();
        }
        catch (Exception)
        {
            // 连接可能已断开
        }
    }

    private static void TryWriteJson<T>(HttpListenerContext context, HttpStatusCode status, T? payload, bool closeConnection = false)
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

            if (closeConnection)
            {
                // 拒绝类响应（413/408/429/400）不排空未读请求体：直接关连接，避免半开连接拖住服务
                context.Response.KeepAlive = false;
                context.Response.Close();
            }
            else
            {
                context.Response.OutputStream.Close();
            }
        }
        catch
        {
            // 客户端提前断开：单个请求的写回失败不值得中断服务
        }
    }

    /// <summary>日志里只打 id 前 12 位：完整 id 不是秘密，但没必要时时刷屏</summary>
    private static string Short(string id) => id.Length <= 12 ? id : id[..12];

    private void Log(string message) => options.Log?.Invoke(message);

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        stopping.Cancel();
        try
        {
            listener.Stop();
            listener.Close();
        }
        catch (Exception)
        {
            // 已经停止/关闭
        }

        try
        {
            acceptLoop?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
            // 取消引发的异常无需处理
        }

        stopping.Dispose();
        slots.Dispose();
    }

    private sealed class RateWindow
    {
        public DateTime Start;
        public int Count;
    }
}