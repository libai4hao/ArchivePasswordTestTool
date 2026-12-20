using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Hashcat;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// P4a GPU 掩码：掩码规格转换、hashcat 状态行解析，以及「什么算真正测过」的记账口径。
/// 这些都不需要 hashcat 在场：真正调用 GPU 的用例在 EndToEndTests 里按工具是否存在跳过。
/// </summary>
public sealed class GpuMaskTests
{
    [Fact]
    public void MaskSpecKeepsMaskAndCustomSets()
    {
        var options = new Options
        {
            Mask = "?1?1?d",
            CustomCharsets = ["ab", null, null, "xy"],
        };

        MaskSource source = Assert.IsType<MaskSource>(options.BuildExplicitSources()[0]);
        MaskSpec spec = MaskSpec.From(source);

        Assert.Equal("?1?1?d", spec.Mask);
        Assert.Equal("ab", spec.CustomSets[0]);
        Assert.Equal(string.Empty, spec.CustomSets[1]);
        Assert.Equal("xy", spec.CustomSets[3]);

        // -4 有内容时必须给 hashcat 传到 -4，中间的 -3 空着也要占位
        Assert.Equal(4, spec.CustomSetCount);
    }

    [Fact]
    public void MaskSpecWithoutCustomSetsIsZero()
    {
        MaskSpec spec = MaskSpec.From(new MaskSource("?d?d?d?d"));

        Assert.Equal(0, spec.CustomSetCount);
        Assert.All(spec.CustomSets, set => Assert.Empty(set));
    }

    [Fact]
    public void MaskSpecKeepsLiteralQuestionMark()
    {
        MaskSpec spec = MaskSpec.From(new MaskSource("??a?a"));

        // ?? 在两边都是字面问号，可以原样交给 hashcat
        Assert.Equal("??a?a", spec.Mask);
    }

    [Fact]
    public void StatusJsonProgressIsRead()
    {
        const string line =
            "{\"session\":\"hashcat\",\"guess\":{\"guess_base\":\"\",\"guess_base_offset\":0,\"guess_base_count\":0}," +
            "\"status\":3,\"target\":\"$7z$...\",\"progress\":[735091890625,735091890625]," +
            "\"recovered_hashes\":[0,1],\"devices\":[{\"device_id\":1,\"speed\":12398}]}";

        Assert.True(HashcatRunner.TryParseStatusJson(line, out HashcatStatusSnapshot snapshot));
        Assert.NotNull(snapshot.Progress);
        Assert.Equal(735091890625L, snapshot.Progress![0]);
        Assert.Equal(735091890625L, snapshot.Progress[1]);
    }

    [Fact]
    public void NonStatusLinesAreIgnored()
    {
        Assert.False(HashcatRunner.TryParseStatusJson("hashcat (v8.0.0) starting in backend mode...", out _));
        Assert.True(HashcatRunner.TryParseStatusJson("{}", out HashcatStatusSnapshot empty));
        Assert.Null(empty.Progress);
        Assert.True(HashcatRunner.TryParseStatusJson("{\"status\":3}", out _));
        Assert.True(HashcatRunner.TryParseStatusJson("{\"progress\":[]}", out _));
    }

    [Fact]
    public void SkippedArchivesDoNotCountAsParticipated()
    {
        // 未加密被跳过：一个候选都没试，不能记进字典命中率的分母
        Assert.False(BatchRunner.ShouldCountAsParticipated(Outcome(tested: 0)));

        // 截断/缺卷报错：同样没试过任何候选
        Assert.False(BatchRunner.ShouldCountAsParticipated(Outcome(tested: 0)));

        Assert.True(BatchRunner.ShouldCountAsParticipated(Outcome(tested: 1)));
    }

    private static TestOutcome Outcome(long tested) =>
        new("a.7z", true, true, null, tested, TimeSpan.Zero, "h", null);
}
