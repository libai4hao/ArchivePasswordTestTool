namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 可交给 hashcat <c>-a 3</c> 的掩码规格：原始掩码字符串 + 自定义字符集。
    /// <para>
    /// 为什么不自己展开再走字典：掩码的键空间动辄 10⁶–10¹¹，逐条经 stdin 灌进 hashcat
    /// 会把开销全花在进程间传输上，GPU 的优势全丢掉。直接把掩码交给 hashcat，
    /// 内核内部自己生成候选，实测 7z/11600 从约 100 H/s（本机 CPU 单进程）到 12.5 kH/s。
    /// </para>
    /// <para>
    /// 语义与 <see cref="MaskSource"/> 保持一致（同一套占位符与自定义字符集），
    /// 唯一已知差异是 <c>?b</c>：本程序按 1–255 展开，hashcat 按 0–255 生成。
    /// 多出来的那条（0x00）会被 7z.dll 判否，不影响正确性，只让「已试数」略有出入。
    /// </para>
    /// </summary>
    internal sealed record MaskSpec(string Mask, IReadOnlyList<string> CustomSets)
    {
        /// <summary>有内容的字符集个数（0–4）；用于决定是否要给 hashcat 传 -1..-4</summary>
        public int CustomSetCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < CustomSets.Count; i++)
                {
                    if (CustomSets[i].Length > 0)
                    {
                        count = i + 1;
                    }
                }

                return count;
            }
        }

        public static MaskSpec From(MaskSource source)
        {
            var sets = new string[4];
            for (int i = 0; i < sets.Length; i++)
            {
                sets[i] = source.CustomSets.TryGetValue(i + 1, out string? set) ? set : string.Empty;
            }

            return new MaskSpec(source.Mask, sets);
        }
    }
}
