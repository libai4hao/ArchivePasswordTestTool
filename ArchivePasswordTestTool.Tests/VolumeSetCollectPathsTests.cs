namespace ArchivePasswordTestTool.Tests;

public sealed class VolumeSetCollectPathsTests
{
    private static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ApttVolCollect{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Touch(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    [Fact]
    public void SingleFileReturnsItself()
    {
        string dir = NewDir();
        try
        {
            string file = Touch(dir, "single.7z");
            Assert.Equal([file], VolumeSet.CollectPaths(file));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void NumericVolumesCollectContiguousPrefix()
    {
        string dir = NewDir();
        try
        {
            string v1 = Touch(dir, "archive.7z.001");
            string v2 = Touch(dir, "archive.7z.002");
            string v3 = Touch(dir, "archive.7z.003");
            Assert.Equal([v1, v2, v3], VolumeSet.CollectPaths(v1));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void NumericVolumesStopAtGap()
    {
        string dir = NewDir();
        try
        {
            string v1 = Touch(dir, "archive.7z.001");
            string v2 = Touch(dir, "archive.7z.002");
            _ = Touch(dir, "archive.7z.004");
            Assert.Equal([v1, v2], VolumeSet.CollectPaths(v1));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RarPartsCollectAllPresentPartsSorted()
    {
        string dir = NewDir();
        try
        {
            string p1 = Touch(dir, "movie.part1.rar");
            string p2 = Touch(dir, "movie.part2.rar");
            string p3 = Touch(dir, "movie.part3.rar");
            Assert.Equal([p1, p2, p3], VolumeSet.CollectPaths(p1));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void NonFirstNumericVolumeFallsBackToItself()
    {
        string dir = NewDir();
        try
        {
            _ = Touch(dir, "archive.7z.001");
            string v2 = Touch(dir, "archive.7z.002");
            Assert.Equal([v2], VolumeSet.CollectPaths(v2));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MissingFileReturnsEmpty()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ApttMissing{Guid.NewGuid():N}.7z");
        Assert.Empty(VolumeSet.CollectPaths(path));
    }

    // ---- TryCollectPaths：续跑身份/前置检查使用的完整性契约 ----

    [Fact]
    public void TryCollectPathsSingleFileIsNotVolumeSet()
    {
        string dir = NewDir();
        try
        {
            string file = Touch(dir, "single.7z");
            Assert.True(VolumeSet.TryCollectPaths(file, out IReadOnlyList<string> paths, out VolumeCollectionState state));
            Assert.Equal(VolumeCollectionState.NotVolumeSet, state);
            Assert.Equal([file], paths);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TryCollectPathsCompleteForContiguousNumericVolumes()
    {
        string dir = NewDir();
        try
        {
            string v1 = Touch(dir, "archive.7z.001");
            string v2 = Touch(dir, "archive.7z.002");
            string v3 = Touch(dir, "archive.7z.003");
            Assert.True(VolumeSet.TryCollectPaths(v1, out IReadOnlyList<string> paths, out VolumeCollectionState state));
            Assert.Equal(VolumeCollectionState.Complete, state);
            Assert.Equal([v1, v2, v3], paths);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("archive.7z.001", "archive.7z.003")]
    [InlineData("movie.part1.rar", "movie.part3.rar")]
    public void TryCollectPathsGapIsIncomplete(string firstName, string gapName)
    {
        string dir = NewDir();
        try
        {
            string first = Touch(dir, firstName);
            _ = Touch(dir, gapName);
            Assert.False(VolumeSet.TryCollectPaths(first, out _, out VolumeCollectionState state));
            Assert.Equal(VolumeCollectionState.Incomplete, state);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>目录枚举失败不得退化成「只有首卷」：必须返回 Unknown（续跑身份据此 fail-closed）</summary>
    [Fact]
    public void TryCollectPathsEnumerationFailureIsUnknown()
    {
        string dir = NewDir();
        try
        {
            string first = Touch(dir, "archive.7z.001");
            _ = Touch(dir, "archive.7z.002");
            bool ok = VolumeSet.TryCollectPaths(
                first,
                _ => throw new UnauthorizedAccessException("directory listing denied"),
                out IReadOnlyList<string> paths,
                out VolumeCollectionState state);

            Assert.False(ok);
            Assert.Equal(VolumeCollectionState.Unknown, state);
            Assert.Empty(paths);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TryCollectPathsMissingFileIsUnknown()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ApttMissing{Guid.NewGuid():N}.7z");
        Assert.False(VolumeSet.TryCollectPaths(path, out IReadOnlyList<string> paths, out VolumeCollectionState state));
        Assert.Equal(VolumeCollectionState.Unknown, state);
        Assert.Empty(paths);
    }
}