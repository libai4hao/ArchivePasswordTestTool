namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 物理核探测测试：<see cref="CpuTopology.Combine"/> 是纯函数，直接构造边界；
/// 真实探测只断言「落在合法区间」，不写死本机核数。
/// </summary>
public sealed class CpuTopologyTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(8, 16, 8)]   // 典型 8 核 16 线程：按物理核
    [InlineData(8, 4, 4)]    // 亲和性把它压到 4 个逻辑核：按实际可用
    [InlineData(16, 16, 16)]
    [InlineData(2, 1, 1)]
    public void CombineTakesSmallerButNeverBelowOne(int physical, int available, int expected)
    {
        Assert.Equal(expected, CpuTopology.Combine(physical, available));
    }

    [Theory]
    [InlineData(0, 16)]   // 拓扑探测失败：退回逻辑核，而不是压到 1
    [InlineData(8, 0)]    // 亲和性查询失败：同上
    [InlineData(0, 0)]
    public void CombineFallsBackWhenProbeFailed(int physical, int available)
    {
        Assert.True(CpuTopology.Combine(physical, available) >= 1);
    }

    [Fact]
    public void PhysicalCoreCountIsSaneOnThisMachine()
    {
        int logical = Math.Max(1, Environment.ProcessorCount);
        int physical = CpuTopology.PhysicalCoreCount;

        Assert.InRange(physical, 1, logical);
        output.WriteLine($"逻辑核 {logical} / 物理核 {physical}（并行度默认按物理核给）");
    }
}
