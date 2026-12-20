namespace ArchivePasswordTestTool.Core
{
    /// <summary>
    /// 任务失败的稳定分类。用户可见的错误文本可以随本地化/文案调整，
    /// 但这个枚举属于机器可读契约：测试、账本与上层编排按它判断失败性质，
    /// 不再依赖异常消息字符串。
    /// </summary>
    internal enum FailureKind
    {
        /// <summary>没有失败（正常完成或仅未找到密码）。</summary>
        None = 0,

        /// <summary>用户输入或归档前置条件不满足：路径不存在、格式不支持、截断/缺卷、无候选源等。</summary>
        Input = 1,

        /// <summary>归档格式或密码校验层拒绝（例如 <c>ArchivePasswordException</c>）。</summary>
        Archive = 2,

        /// <summary>权限或文件系统访问被拒绝。</summary>
        AccessDenied = 3,

        /// <summary>运行环境或外部依赖不可用（缺少 7z.dll、外部工具失败、IO 错误等）。</summary>
        Environment = 4,

        /// <summary>超时。</summary>
        Timeout = 5,

        /// <summary>被取消。</summary>
        Cancelled = 6,

        /// <summary>未归类异常，视为程序内部缺陷。</summary>
        Internal = 7,
    }
}