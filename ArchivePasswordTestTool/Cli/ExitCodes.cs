namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 批量退出码计算。两种模式刻意并存：
    /// <list type="bullet">
    /// <item><b>默认</b>（历史语义，不可静默改动）：<c>0</c> = 本次运行正常结束（**包含「未找到密码」**），
    /// <c>1</c> = 包错误 / 期望答案不符，<c>130</c> = Ctrl+C 且有更新待应用（由 Program 返回）。
    /// 计划任务普遍把 0 当「任务执行完毕」，把「未找到」改成非 0 会让别人的脚本悄悄改变分支。</item>
    /// <item><b>-StrictExitCodes</b>：<c>0</c> 全命中 / <c>1</c> 部分命中 / <c>2</c> 全未命中（含全部跳过）/
    /// <c>3</c> 运行或校验错误。给「只想看一个数」的调用方用；需要精确到每个包的原因时读账本
    /// （-Json）或失败清单。</item>
    /// </list>
    /// <para>
    /// 未加密的包（<see cref="TestOutcome.Encrypted"/> 为 false）属于「跳过」，不计入可测目标：
    /// 把它算进「未命中」会让「文件夹里混了几个没加密的包」变成失败，而那不是失败。
    /// </para>
    /// </summary>
    internal static class ExitCodes
    {
        /// <summary>运行期错误或期望答案不符时，两种模式下的错误码不同（默认 1，严格 3）</summary>
        public static int Compute(IReadOnlyList<TestOutcome> outcomes, bool strict)
        {
            bool anyError = outcomes.Any(outcome => outcome.Error is not null);
            bool anyMismatch = outcomes.Any(outcome => outcome.Status == StageStatus.PasswordMismatch);

            if (!strict)
            {
                return anyError || anyMismatch ? 1 : 0;
            }

            // 错误优先于命中统计：一个包崩了，另一个包找到了密码，本次运行整体仍不可信
            if (anyError || anyMismatch)
            {
                return 3;
            }

            var testable = outcomes
                .Where(outcome => outcome.Encrypted)
                .ToList();

            // 全部跳过（未加密 / 目录里没有可测包）：没有「找到」这回事，按未命中处理
            if (testable.Count == 0)
            {
                return 2;
            }

            int found = testable.Count(outcome => !string.IsNullOrEmpty(outcome.Password));

            if (found == testable.Count)
            {
                return 0;
            }

            return found > 0 ? 1 : 2;
        }
    }
}
