using System.Net;
using System.Text.Json;

namespace ArchivePasswordTestTool
{
    internal static partial class Upgrade
    {
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

        /// <summary>
        /// 下载的建连/握手超时。候选择地址最多试 4 次，若沿用 10 分钟，
        /// 一个静默丢包的地址能把退出卡住半小时——建连必须快速失败。
        /// </summary>
        private static readonly TimeSpan DownloadConnectTimeout = TimeSpan.FromSeconds(30);


        private static UpgradeReleasesInfo? FetchLatestRelease(bool useEmptySni)
        {
            using var http = useEmptySni
                ? HttpTransport.CreateClient(TimeSpan.FromSeconds(10), followRedirects: false)
                : HttpTransport.CreateStandardClient(TimeSpan.FromSeconds(10));

            using var response = SendWithRedirects(http, new Uri(RepoUrl), restrictToGitHub: useEmptySni);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonSerializer.Deserialize(body, UpgradeJsonContext.Default.UpgradeReleasesInfo);
        }

        /// <summary>手动跟随重定向的最大跳数（GitHub 资产下载通常只有 1 跳）</summary>
        private const int MaxRedirects = 5;

        /// <summary>
        /// 重定向目标是否仍属于 GitHub 的下载基础设施。
        /// <para>
        /// 空 SNI 通道握手不带域名、主机名不匹配被豁免，若还允许自动跟随 302，
        /// 一次中间人重定向就能把「已验证的目标」换成任意主机且无从察觉。
        /// 因此空 SNI 模式下只允许跳到 GitHub 自己的域名（含 assets CDN）。
        /// 标准 TLS 模式仍走传输层自动跟随：那时证书链与主机名校验都在。
        /// </para>
        /// </summary>
        internal static bool IsTrustedRedirectHost(Uri uri) =>
            uri.Scheme == Uri.UriSchemeHttps
            && (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// 按重定向策略发送 GET：<paramref name="restrictToGitHub"/> 为真时手动逐跳跟随，
        /// 每一跳都要求 https 且落在 <see cref="IsTrustedRedirectHost"/> 白名单内；
        /// 为假时交给传输层的自动跟随（标准 TLS，证书校验完整）。
        /// </summary>
        private static HttpResponseMessage SendWithRedirects(
            HttpClient http,
            Uri uri,
            bool restrictToGitHub,
            bool acceptOctetStream = false)
        {
            Uri current = uri;
            HttpResponseMessage response = SendOnce(http, current, acceptOctetStream);

            for (int hop = 0; hop < MaxRedirects && IsRedirect(response.StatusCode); hop++)
            {
                Uri? location = response.Headers.Location;
                if (location is null)
                {
                    break;
                }

                Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (restrictToGitHub && !IsTrustedRedirectHost(next))
                {
                    response.Dispose();
                    throw new InvalidDataException($"redirect to untrusted host: {next.Host}");
                }

                response.Dispose();
                current = next;
                response = SendOnce(http, current, acceptOctetStream);
            }

            return response;
        }

        private static HttpResponseMessage SendOnce(HttpClient http, Uri uri, bool acceptOctetStream)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (acceptOctetStream)
            {
                // 必须显式声明：否则 api.github.com 会把资产当元数据返回 JSON（200 却下错东西）
                request.Headers.Accept.ParseAdd("application/octet-stream");
            }

            return http.Send(request, HttpCompletionOption.ResponseHeadersRead);
        }

        private static bool IsRedirect(HttpStatusCode status) =>
            status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

        /// <summary>
        /// 下载资产到指定路径：多个候选地址 × 两种 TLS 模式的兜底矩阵，任一成功即返回。
        /// <para>
        /// 候选一：API 资产地址（<c>api.github.com/.../releases/assets/{id}</c> + 
        /// <c>Accept: application/octet-stream</c>，会 302 到下载 CDN）。它比
        /// <c>browser_download_url</c> 更可靠：部分网络环境只阻断 <c>github.com</c>
        /// 而 <c>api.github.com</c> 可用（实测：能查到新版本、却卡在下载握手）。
        /// </para>
        /// <para>
        /// 两种 TLS 模式：空 SNI 优先（防按域名嗅探），失败回退标准握手——不对称就会出现
        /// 「发现得了却下不下来」。空 SNI 下主机名不匹配无从察觉，但**元数据已由
        /// <see cref="CanAutoUpdate"/> 保证来自认证通道**、摘要可信，所以即使这条通道被劫持，
        /// 换掉的 exe 也过不了 <see cref="VerifyDownload"/> 的 sha256 比对：这里守住的是
        /// 「内容没被改」，身份认证在上一步就完成了。
        /// 空 SNI 下也不让传输层自动跟随 302：改由 <see cref="SendWithRedirects"/>
        /// 手动逐跳跟随，只允许跳到 GitHub 自己的域名。
        /// </para>
        /// </summary>
        private static void DownloadFile(UpgradeAsset asset, string destination)
        {
            Exception? lastError = null;

            // 空 SNI 通道不认主机名，因此只在摘要可信（→ 能比对内容）时才启用；
            // 无摘要时只走标准 TLS，别把「绕过嗅探」的便利变成放宽校验的通道
            bool[] tlsModes = HasSha256Digest(asset) ? [true, false] : [false];

            foreach ((string? Url, bool AcceptOctetStream) candidate in DownloadCandidates(asset))
            {
                foreach (bool useEmptySni in tlsModes)
                {
                    try
                    {
                        DownloadFile(candidate.Url!, destination, useEmptySni, candidate.AcceptOctetStream);
                        return;
                    }
                    catch (Exception ex)
                    {
                        // 半截文件必须清掉：下一次尝试会重新 File.Create 覆盖，
                        // 但残留文件可能在全部失败后被误认为下载成功
                        lastError = ex;
                        PendingUpdate.TryDelete(destination);
                    }
                }
            }

            throw lastError ?? new InvalidOperationException("no download url in release asset");
        }

        /// <summary>候选下载地址，按可靠性降序（API 地址在前）</summary>
        private static IEnumerable<(string? Url, bool AcceptOctetStream)> DownloadCandidates(UpgradeAsset asset)
        {
            if (!string.IsNullOrWhiteSpace(asset.Url))
            {
                yield return (asset.Url, true);
            }

            if (!string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
            {
                yield return (asset.BrowserDownloadUrl, false);
            }
        }

        private static void DownloadFile(string url, string destination, bool useEmptySni, bool acceptOctetStream)
        {
            using var http = useEmptySni
                ? HttpTransport.CreateClient(DownloadTimeout, DownloadConnectTimeout, followRedirects: false)
                : HttpTransport.CreateStandardClient(DownloadTimeout, DownloadConnectTimeout);

            using var response = SendWithRedirects(
                http, new Uri(url, UriKind.Absolute), restrictToGitHub: useEmptySni, acceptOctetStream);
            response.EnsureSuccessStatusCode();

            using var source = response.Content.ReadAsStream();
            using var target = File.Create(destination);
            source.CopyTo(target);
        }

    }
}
