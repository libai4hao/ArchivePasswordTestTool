namespace ArchivePasswordTestTool.Core
{
    /// <summary>
    /// 把异常映射为稳定的 <see cref="FailureKind"/>。只做类型判断，不读取本地化消息，
    /// 因此不随语言或文案变化；无法识别的一律归为 <see cref="FailureKind.Internal"/>。
    /// </summary>
    internal static class FailureClassifier
    {
        public static FailureKind Classify(Exception exception)
        {
            ArgumentNullException.ThrowIfNull(exception);

            return exception switch
            {
                OperationCanceledException => FailureKind.Cancelled,
                TimeoutException => FailureKind.Timeout,
                UnauthorizedAccessException => FailureKind.AccessDenied,
                ArchivePasswordException => FailureKind.Archive,
                FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException => FailureKind.Input,
                InvalidOperationException or ArgumentException or FormatException or NotSupportedException => FailureKind.Input,
                IOException => FailureKind.Environment,
                OutOfMemoryException => FailureKind.Environment,
                _ => FailureKind.Internal,
            };
        }
    }
}