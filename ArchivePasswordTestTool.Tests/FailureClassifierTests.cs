using ArchivePasswordTestTool.Core;

namespace ArchivePasswordTestTool.Tests;

public sealed class FailureClassifierTests
{
    [Theory]
    [InlineData(typeof(OperationCanceledException), (int)FailureKind.Cancelled)]
    [InlineData(typeof(TaskCanceledException), (int)FailureKind.Cancelled)]
    [InlineData(typeof(TimeoutException), (int)FailureKind.Timeout)]
    [InlineData(typeof(UnauthorizedAccessException), (int)FailureKind.AccessDenied)]
    [InlineData(typeof(ArchivePasswordException), (int)FailureKind.Archive)]
    [InlineData(typeof(FileNotFoundException), (int)FailureKind.Input)]
    [InlineData(typeof(DirectoryNotFoundException), (int)FailureKind.Input)]
    [InlineData(typeof(InvalidOperationException), (int)FailureKind.Input)]
    [InlineData(typeof(ArgumentException), (int)FailureKind.Input)]
    [InlineData(typeof(FormatException), (int)FailureKind.Input)]
    [InlineData(typeof(IOException), (int)FailureKind.Environment)]
    [InlineData(typeof(OutOfMemoryException), (int)FailureKind.Environment)]
    [InlineData(typeof(Exception), (int)FailureKind.Internal)]
    public void ClassifyUsesExceptionTypeNotLocalizedMessage(Type exceptionType, int expected)
    {
        Exception exception = exceptionType == typeof(ArchivePasswordException)
            ? new ArchivePasswordException(unchecked((int)0x80004005))
            : (Exception?)Activator.CreateInstance(exceptionType)
                ?? (Exception)Activator.CreateInstance(exceptionType, "test")!;

        Assert.Equal((FailureKind)expected, FailureClassifier.Classify(exception));
    }

    [Fact]
    public void FailedOutcomeCarriesFailureKind()
    {
        TestOutcome outcome = TestOutcome.Failed("broken.7z", "archive truncated", FailureKind.Input);

        Assert.Equal(FailureKind.Input, outcome.FailureKind);
        Assert.Equal("broken.7z", outcome.ArchivePath);
        Assert.NotNull(outcome.Error);
    }

    [Fact]
    public void FailedOutcomeDefaultsToNoneForLegacyCallers()
    {
        TestOutcome outcome = TestOutcome.Failed("broken.7z", "legacy");

        Assert.Equal(FailureKind.None, outcome.FailureKind);
    }
}