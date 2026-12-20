namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 落盘密码脱敏（<c>-RedactPasswords</c>）：结果文件、账本 JSON、运行日志、失败清单统一走这里，
    /// 避免各个写出点各写一份掩码逻辑而漏掉某处。
    /// <para>
    /// 空密码（未加密 / 未找到）原样保留——那不是秘密，也不该被伪装成「已脱敏的密码」；
    /// 只有非空明文才替换成 <see cref="Marker"/>。控制台输出不经过这里：
    /// 用户打开终端就是为了当下看到找到的密码，脱敏只约束**落盘**副本。
    /// </para>
    /// </summary>
    internal static class SecretRedaction
    {
        /// <summary>落盘占位符：ASCII、固定字面量，便于脚本 / grep 识别</summary>
        public const string Marker = "<redacted>";

        public static string? Apply(string? password, bool enabled)
        {
            if (!enabled || string.IsNullOrEmpty(password))
            {
                return password;
            }

            return Marker;
        }
    }
}