using System.Diagnostics;
using System.Text;

namespace ArchivePasswordTestTool.Tests.Infrastructure;

/// <summary>
/// 以真实进程运行主程序的测试辅助：启动、超时、UTF-8 解码与输出归档集中在这里。
/// <para>
/// 端到端用例与专项集成用例共用同一份实现——各抄一份必然出现「一处改了另一处没改」，
/// 而这类差异最终会表现为「同一个产品行为，两个测试给出不同结论」。
/// </para>
/// </summary>
internal static class TestProcessRunner
{
    /// <summary>运行主程序并返回退出码与合并输出（stdout + stderr）</summary>
    public static (int ExitCode, string Output) RunTool(
        string arguments,
        ITestOutputHelper? output = null,
        int timeoutMs = 120_000,
        params (string Key, string Value)[] env)
    {
        Assert.True(File.Exists(TestPaths.MainExePath), $"主程序不存在：{TestPaths.MainExePath}");

        var startInfo = new ProcessStartInfo(TestPaths.MainExePath, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // 主程序在输出重定向时把 stdout/stderr 改为 UTF-8（见 Program.Main）：
            // 默认编码是系统 OEM 代码页，非中文界面（法语重音/俄语西里尔）会变 '?'
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var (key, value) in env)
        {
            startInfo.EnvironmentVariables[key] = value;
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"无法启动进程：{TestPaths.MainExePath} {arguments}");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(timeoutMs))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"主程序执行超时：{arguments}");
        }

        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();

        output?.WriteLine($"args: {arguments}");
        output?.WriteLine($"exit: {process.ExitCode}");
        output?.WriteLine($"stdout: {stdout}");
        output?.WriteLine($"stderr: {stderr}");

        return (process.ExitCode, stdout + stderr);
    }
}
