using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 诊断提示的发射点约定（源码级守护，防止后续重构把修复改回去）：
/// 1. 「完全加密」提示只能出现在 Runner —— Plan 在 hashcat 失败回退时会被再次调用，
///    留在 Plan 里就会重复打印；
/// 2. 交互取消不能再用 Environment.Exit —— 它跳过所有 finally，窗口标题会停在进度上。
/// </summary>
public sealed class DiagnosticWiringTests
{
    [Fact]
    public void FullyEncryptedWarningIsEmittedOnceFromRunner()
    {
        string planner = ReadSource("Services", "Planner.cs");
        string runner = ReadSource("Services", "Runner.cs");

        Assert.DoesNotContain("FullyEncryptedArchiveWarning", planner, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(runner, "FullyEncryptedArchiveWarning"));
    }

    [Fact]
    public void InteractiveCancelRestoresTitleInsteadOfHardExit()
    {
        string prompts = ReadSource("Ui", "InteractivePrompts.cs");

        // 断言的是"调用"而不是注释里提到的名字：注释会解释为什么不能用它
        Assert.DoesNotContain("Environment.Exit(", prompts, StringComparison.Ordinal);
        Assert.Contains("OperationCanceledException", prompts, StringComparison.Ordinal);

        // 取消异常必须由入口统一收尾：还标题 + 130 退出码
        string program = ReadSource("Program.cs");
        Assert.Contains("catch (OperationCanceledException)", program, StringComparison.Ordinal);
        Assert.Contains("ConsoleTitle.Restore()", program, StringComparison.Ordinal);
    }

    private static string ReadSource(params string[] segments)
    {
        return File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "ArchivePasswordTestTool", Path.Combine(segments)));
    }

    private static int CountOccurrences(string text, string needle)
    {
        int count = 0;
        int index = 0;

        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}
