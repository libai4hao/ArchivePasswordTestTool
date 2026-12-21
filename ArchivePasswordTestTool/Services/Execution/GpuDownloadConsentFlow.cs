using ArchivePasswordTestTool.Core;
using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// GPU 下载授权交互流程（从候选执行器中移出）：决定本次是否允许下载 hashcat，
    /// 以及是否向用户弹一次下载提议（默认 N）。输入/输出重定向与 CI 绝不下载。
    /// 是否该问、是否允许的纯判定在 <see cref="ExecutionRouter"/>，这里负责定位、终端探测与提问。
    /// </summary>
    internal sealed class GpuDownloadConsentFlow
    {
        private bool gpuOfferAsked;

        /// <summary>
        /// 是否允许本次运行下载 hashcat，以及决定是否弹一次下载提议。
        /// 规则：-UseHashcat 显式允许；已定位到可用 hashcat 不弹新提议；仅「尚无可用 hashcat
        /// （NotInstalled）+ 交互终端 + 有硬件显卡 + 进程内尚未回答过」才弹一次（默认 N）；
        /// 输入/输出重定向与 CI 绝不下载。旧手动版本过旧/缺模式不自动提议（可见报错后回退 CPU）。
        /// </summary>
        public bool DecideGpuDownload(bool explicitGpu, out string reason)
        {
            reason = string.Empty;
            HashcatLocateResult located = HashcatInstallLocator.Locate();
            if (located.Success)
            {
                return false;
            }

            if (ExecutionRouter.ShouldOfferGpuDownload(
                    explicitGpu,
                    located.Status == HashcatLocateStatus.NotInstalled,
                    gpuOfferAsked,
                    HashcatDownloadConsent.Answered,
                    IsInteractiveTerminal()))
            {
                gpuOfferAsked = true;
                HashcatDeviceInfo device = SafeDetectDevice();
                if (device.HasHardwareAdapter)
                {
                    Ui.WriteNote(string.Format(Resources.HashcatOfferDetail, device.Name));
                    bool approved = InteractivePrompts.ConfirmSingleKey(Resources.HashcatOfferPrompt, defaultYes: false);
                    HashcatDownloadConsent.Record(approved);
                }
            }

            if (ExecutionRouter.AllowGpuDownload(explicitGpu, HashcatDownloadConsent.Approved))
            {
                return true;
            }

            reason = located.Error ?? Resources.HashcatNotInstalled;
            return false;
        }

        private static bool IsInteractiveTerminal() =>
            !Console.IsInputRedirected
            && !Console.IsOutputRedirected
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));

        private static HashcatDeviceInfo SafeDetectDevice()
        {
            try
            {
                return HashcatDeviceProbe.Detect();
            }
            catch (Exception)
            {
                return HashcatDeviceInfo.None;
            }
        }
    }
}