using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArchivePasswordTestTool.Proof;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 在线密码共享服务客户端（契约见 <c>docs/ONLINE-SHARE-PROOF.md</c>）。
    /// <para>
    /// 与旧契约的关键差别：请求里<b>没有归档哈希</b>。索引键由服务端从验证材料自己重算，
    /// 因此「拿到别人的 id 就能投毒」这条路不存在——要污染真实 id，必须持有真实归档的字节。
    /// 客户端也因此不必把整个压缩包读一遍（旧契约要算整文件 SHA-256）。
    /// </para>
    /// <para>
    /// 两个功能均为尽力而为：失败（网络/超时/服务端错误）只给出黄色提示，
    /// 不影响本地测试流程；可用 -NoQuery / -NoReport 参数分别关闭，
    /// 地址可用 -Api 参数覆盖，默认地址在 <see cref="DefaultServiceUrl"/> 一处修改。
    /// </para>
    /// 服务端契约：
    /// - 查询  GET {url}?id={proofId} → 200 + {"password":"..."}（404/空=无记录）
    /// - 回传  POST {url} body {"format","header","sample","password","pow","result"} → 2xx + {"id":"..."}
    /// </summary>
    internal static class OnlineService
    {
        /// <summary>
        /// 在线服务默认地址。部署实际服务后在此一处修改；
        /// 当前占位地址指向本机保留端口（连接立即失败），保证离线时快速回退到本地字典。
        /// </summary>
        public const string DefaultServiceUrl = "http://127.0.0.1:1";

        /// <summary>请求超时：两个功能都是尽力而为，宁可快速放弃也不要拖慢测密</summary>
        private const int RequestTimeoutSeconds = 5;

        /// <summary>
        /// 该地址是否以明文送出敏感数据（需要提示用户）。
        /// <para>
        /// 回传内容含「验证材料 + 明文密码」：非 HTTPS 时这些内容在网络上是可读的，
        /// 对端是谁都无法验证。环回地址除外——本机回环不出网卡，提示只是噪音。
        /// 判定保持纯函数，便于单测与复用。
        /// </para>
        /// </summary>
        internal static bool ShouldWarnInsecure(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return false;
            }

            try
            {
                var uri = new Uri(url, UriKind.Absolute);

                // 仅 https 视为安全；其余协议（http/自定义 scheme）只要不是环回都提示
                return uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback;
            }
            catch
            {
                // 解析不了不在这里报错：真正的请求会给出更具体的失败原因
                return false;
            }
        }

        /// <summary>
        /// 统一由 <see cref="HttpTransport"/> 构造（出站请求都带版本标识的 User-Agent）。
        /// 这里必须用标准 TLS 客户端而不能复用更新检查那条「空 SNI」路径：
        /// 本服务地址可由 -Api 指向任意端点，空 SNI 会豁免证书域名不匹配，
        /// 等于对任意地址放宽校验。
        /// </summary>
        private static readonly HttpClient Http =
            HttpTransport.CreateStandardClient(TimeSpan.FromSeconds(RequestTimeoutSeconds));

        /// <summary>
        /// 查询 id 对应的共享密码；无记录（404/空）返回 null，服务端/网络错误抛异常
        /// </summary>
        public static string? QueryPassword(string url, string id)
        {
            var queryUrl = $"{url.TrimEnd('/')}?id={Uri.EscapeDataString(id)}";
            using var response = Http.GetAsync(queryUrl).GetAwaiter().GetResult();

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();

            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var reply = JsonSerializer.Deserialize(body, OnlineJsonContext.Default.OnlinePasswordReply);
            return string.IsNullOrEmpty(reply?.Password) ? null : reply.Password;
        }

        /// <summary>
        /// 回传找到的密码。返回服务端重算的 id（可能与本地不同——那是两端规范化漂移的唯一实时信号）。
        /// 非 2xx 抛异常。
        /// <para>
        /// 提交前先算一份内存硬工作量证明：生产参数要 4 GiB 峰值内存、数十秒墙钟，
        /// 而服务端验它只要常数内存 + 几百次块压缩。分配不到内存时抛
        /// <see cref="InvalidOperationException"/>，由调用方降级成一条提示，不影响本地测密。
        /// </para>
        /// <para>
        /// <paramref name="powParameters"/> 只给测试用（用小参数跑通契约），生产路径不传。
        /// </para>
        /// </summary>
        public static string? ReportPassword(
            string url,
            ProofMaterial material,
            string password,
            bool found,
            PowParameters? powParameters = null)
        {
            var request = new OnlineReportRequest
            {
                Format = (int)material.Format,
                Header = Convert.ToBase64String(material.Header),
                Sample = Convert.ToBase64String(material.Sample),
                Password = password,
                Pow = MemoryHardPow.ComputeProof(powParameters ?? MemoryHardPow.Production, material.Id, password),
                Result = found ? "ok" : "wrong",
            };

            var json = JsonSerializer.Serialize(request, OnlineJsonContext.Default.OnlineReportRequest);

            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = Http.PostAsync(url, content).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();

            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var reply = JsonSerializer.Deserialize(body, OnlineJsonContext.Default.OnlineReportReply);
            return reply?.Id;
        }
    }

    /// <summary>查询响应：该 id 对应的共享密码</summary>
    internal sealed class OnlinePasswordReply
    {
        [JsonPropertyName("password")]
        public string Password { get; set; } = string.Empty;
    }

    /// <summary>回传请求：验证材料 + 密码 + 工作量证明 + 本地结果</summary>
    internal sealed class OnlineReportRequest
    {
        /// <summary><see cref="Proof.ProofFormat"/> 的数值（协议里是 u8，不能重排）</summary>
        [JsonPropertyName("format")]
        public int Format { get; set; }

        /// <summary>Base64（只用于传输，不参与 id：服务端先解码再规范化）</summary>
        [JsonPropertyName("header")]
        public string Header { get; set; } = string.Empty;

        /// <summary>Base64；该格式不需要 sample 时为空串</summary>
        [JsonPropertyName("sample")]
        public string Sample { get; set; } = string.Empty;

        [JsonPropertyName("password")]
        public string Password { get; set; } = string.Empty;

        /// <summary>工作量证明：base64（约 275 KB），服务端用常数内存校验</summary>
        [JsonPropertyName("pow")]
        public string Pow { get; set; } = string.Empty;

        /// <summary><c>ok</c>（本地完整解包成功）或 <c>wrong</c>（负票）</summary>
        [JsonPropertyName("result")]
        public string Result { get; set; } = string.Empty;
    }

    /// <summary>回传响应：服务端从材料重算出的 id，客户端比对不一致即告警</summary>
    internal sealed class OnlineReportReply
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;
    }

    /// <summary>
    /// JSON 源生成：管道/网络序列化不依赖反射，IL 裁剪后可用
    /// </summary>
    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(OnlinePasswordReply))]
    [JsonSerializable(typeof(OnlineReportRequest))]
    [JsonSerializable(typeof(OnlineReportReply))]
    internal partial class OnlineJsonContext : JsonSerializerContext
    {
    }
}
