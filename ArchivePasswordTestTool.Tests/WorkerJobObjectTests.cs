using System.Diagnostics;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// M10 进程树清理：Job Object 启用 KILL_ON_JOB_CLOSE，句柄关闭（正常/异常收尾或主进程崩溃）时
/// 已分配的子进程必须被内核终止，避免残留孤儿 worker 继续占 CPU/7z.dll 锁。
/// </summary>
public sealed class WorkerJobObjectTests
{
    [Fact]
    public void ClosingJobKillsAssignedChildProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WorkerJobObject? job = WorkerJobObject.TryCreate();
        Assert.NotNull(job);

        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("ping -n 30 127.0.0.1 > nul");

        using Process process = Process.Start(startInfo)!;
        Assert.NotNull(process);
        try
        {
            Assert.True(job!.TryAssign(process));
            Assert.False(process.HasExited);
        }
        finally
        {
            job!.Dispose();
        }

        Assert.True(process.WaitForExit(5000), "关闭 Job 后子进程应立即被终止");
    }
}