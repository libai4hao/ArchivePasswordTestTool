namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 固定服务端点配置（供 CLI、同步与在线客户端共用）。
    /// 放在配置模块而不是 <c>OnlineService</c> 实现类里，避免 <c>Cli</c> 反向依赖服务实现。
    /// </summary>
    internal static class ServiceEndpoints
    {
        /// <summary>
        /// 在线服务默认地址。部署实际服务后在此一处修改；
        /// 当前占位地址指向本机保留端口（连接立即失败），保证离线时快速回退到本地字典。
        /// </summary>
        public const string DefaultOnlineServiceUrl = "http://127.0.0.1:1";

        /// <summary>在线服务是否已配置真实地址：仍为占位地址视为「未部署服务」。</summary>
        internal static bool IsOnlineServiceConfigured(string url) => url != DefaultOnlineServiceUrl;
    }
}