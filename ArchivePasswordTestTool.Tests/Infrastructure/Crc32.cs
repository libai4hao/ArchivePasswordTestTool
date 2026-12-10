namespace ArchivePasswordTestTool.Tests.Infrastructure;

/// <summary>
/// 标准 CRC-32（多项式 <c>0xEDB88320</c>，反射算法）。
/// <para>
/// 合成样本时用：RAR4 的 <c>HEAD_CRC</c> 取低 16 位、RAR5 的头与数据都用完整 32 位、
/// ZIP 的条目校验也在这里。生产代码不需要它——真实归档的校验一律由 7-Zip 给出。
/// </para>
/// </summary>
internal static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFF;
    }
}
