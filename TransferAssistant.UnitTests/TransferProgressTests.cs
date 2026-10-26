using TransferAssistant.Core;

namespace TransferAssistant.UnitTests;

public sealed class TransferProgressTests
{
    [Fact]
    public void FractionClampsToValidRange()
    {
        Assert.Equal(0, new TransferProgress(0, 0).Fraction);
        Assert.Equal(0, new TransferProgress(-1, 10).Fraction);
        Assert.Equal(0.5, new TransferProgress(50, 100).Fraction);
        Assert.Equal(1, new TransferProgress(150, 100).Fraction);
    }

    [Fact]
    public void ResumeFlagsRequirePositiveResumedBytes()
    {
        Assert.True(new TransferProgress(80, 100, Resumed: 20).HasResume);
        Assert.Equal(0.2, new TransferProgress(80, 100, Resumed: 20).ResumeFraction, 6);
        Assert.False(new TransferProgress(80, 100).HasResume);
        Assert.False(new TransferProgress(80, 0, Resumed: 20).HasResume);
    }

    [Fact]
    public void FormatsByteUnits()
    {
        Assert.Equal("0 B", TransferProgress.FormatBytes(-1));
        Assert.Equal("512 B", TransferProgress.FormatBytes(512));
        Assert.Equal("1.0 KB", TransferProgress.FormatBytes(1024));
        Assert.Equal("1.0 MB", TransferProgress.FormatBytes(1024 * 1024));
        Assert.Equal("1.50 GB", TransferProgress.FormatBytes(1024L * 1024 * 1024 * 3 / 2));
    }

    [Fact]
    public void FormatsChunksAndRemainingTime()
    {
        var progress = new TransferProgress(4 * 1024 * 1024, 10 * 1024 * 1024);

        Assert.Equal("1 / 3 块", progress.FormatChunks(4 * 1024 * 1024));
        Assert.Equal("", progress.FormatChunks(0));
        Assert.Equal("剩 2 秒", TransferProgress.FormatRemaining(2048, 1024));
        Assert.Equal("剩 1 分 5 秒", TransferProgress.FormatRemaining(65, 1));
        Assert.Equal("剩 1 时 1 分", TransferProgress.FormatRemaining(3660, 1));
        Assert.Equal("", TransferProgress.FormatRemaining(0, 1));
    }
}
