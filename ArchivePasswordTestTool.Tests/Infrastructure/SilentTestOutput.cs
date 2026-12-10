namespace ArchivePasswordTestTool.Tests.Infrastructure;

/// <summary>
/// 吞掉输出的 <see cref="ITestOutputHelper"/>：只断言退出码与关键串的端到端用例用，
/// 避免把整段控制台输出写进测试日志（内容长且含转义序列）。
/// </summary>
internal sealed class SilentTestOutput : ITestOutputHelper
{
    public void WriteLine(string message)
    {
    }

    public void WriteLine(string format, params object[] args)
    {
    }
}
