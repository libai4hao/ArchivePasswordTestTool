using System.ComponentModel;
using System.Diagnostics;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// worker 进程的 Windows Job Object 包装：启用 KILL_ON_JOB_CLOSE，
    /// 关闭句柄（正常收尾、异常退出或主进程崩溃被系统回收）时强杀已分配的子进程树。
    /// <para>
    /// 分配失败时返回 <see langword="null"/> 或 false，由调用方保留原有的进程 Kill 清理路径，
    /// 不让诊断能力反过来阻断测密。
    /// </para>
    /// </summary>
    internal sealed class WorkerJobObject : IDisposable
    {
        private IntPtr handle;

        private WorkerJobObject(IntPtr handle)
        {
            this.handle = handle;
        }

        /// <summary>创建 Job Object；非 Windows 或系统调用失败返回 null</summary>
        public static WorkerJobObject? TryCreate()
        {
            IntPtr handle = WindowsNativeMethods.CreateKillOnCloseJobObject();
            return handle == IntPtr.Zero ? null : new WorkerJobObject(handle);
        }

        /// <summary>把进程分配到 Job（含其后续子进程）；进程已退出或系统拒绝时返回 false</summary>
        public bool TryAssign(Process process)
        {
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return WindowsNativeMethods.TryAssignProcessToJob(handle, process.Handle);
            }
            catch (InvalidOperationException)
            {
                // 进程在 Start 与 Assign 之间已退出（例如启动即失败）
                return false;
            }
            catch (Win32Exception)
            {
                return false;
            }
        }

        public void Dispose()
        {
            IntPtr current = Interlocked.Exchange(ref handle, IntPtr.Zero);
            if (current != IntPtr.Zero)
            {
                WindowsNativeMethods.CloseJobObject(current);
            }
        }
    }
}