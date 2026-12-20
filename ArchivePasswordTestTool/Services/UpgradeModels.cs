using System.Text.Json.Serialization;

namespace ArchivePasswordTestTool
{
    /// <summary>GitHub Release 最新版信息（仅提取所需字段）</summary>
    internal sealed class UpgradeReleasesInfo
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("assets")]
        public List<UpgradeAsset>? Assets { get; set; }

        /// <summary>首个可下载的 exe 资产（单文件发布的唯一产物）</summary>
        public UpgradeAsset? MainAsset =>
            Assets?.FirstOrDefault(asset =>
                asset.Name is not null
                && asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && (!string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl) || !string.IsNullOrWhiteSpace(asset.Url)));
    }

    /// <summary>Release 附件（GitHub 会自动提供 digest，用于校验下载完整性）</summary>
    internal sealed class UpgradeAsset
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }

        /// <summary>
        /// API 形式的资产地址（<c>api.github.com/.../releases/assets/{id}</c>）。
        /// 带上 <c>Accept: application/octet-stream</c> 时它直接 302 到下载 CDN，
        /// 是 <see cref="BrowserDownloadUrl"/> 走不通时的可行替代（见 <c>Upgrade.DownloadFile</c>）。
        /// </summary>
        [JsonPropertyName("url")]
        public string? Url { get; set; }

        /// <summary>形如 <c>sha256:abcdef...</c>；旧版 Release 可能为空</summary>
        [JsonPropertyName("digest")]
        public string? Digest { get; set; }
    }

    /// <summary>更新检查本地配置（config.json）</summary>
    internal sealed class UpgradeConfig
    {
        /// <summary>上次发起检查的时间（用于请求节流）</summary>
        [JsonPropertyName("lastCheckUpgrade")]
        public DateTime LastCheckUpgrade { get; set; } = DateTime.MinValue;

        /// <summary>
        /// 上次已提示过的版本 tag。用于「每个版本只提示一次」——
        /// 有了它才能把请求节流缩短到 1 小时而不重复骚扰用户。
        /// </summary>
        [JsonPropertyName("lastNotifiedVersion")]
        public string? LastNotifiedVersion { get; set; }
    }

    // 源生成序列化：IL 裁剪后反射式 JsonSerializer 被禁用
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(UpgradeConfig))]
    [JsonSerializable(typeof(UpgradeReleasesInfo))]
    internal partial class UpgradeJsonContext : JsonSerializerContext
    {
    }

    /// <summary>
    /// 一次更新检查的结果。
    /// <para>
    /// <c>Authenticated</c> 为 false 表示元数据来自空 SNI 通道：握手不带域名，
    /// 主机名不参与证书校验，tag 与 digest 都可能被中间人伪造。这种结果只能用来
    /// 「提示有新版本」，绝不能作为自动替换自身的依据（见 <see cref="Upgrade.CanAutoUpdate"/>）。
    /// </para>
    /// </summary>
    internal sealed record UpgradeCheckResult(UpgradeReleasesInfo? Info, bool Authenticated);
}
