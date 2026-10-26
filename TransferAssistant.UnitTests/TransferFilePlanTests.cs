using TransferAssistant.Core;

namespace TransferAssistant.UnitTests;

public sealed class TransferFilePlanTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, ".tmp-tests", "plan-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void UsesPickedPathWithoutStaging()
    {
        // No staging directory is needed or created when the picker already gave a local path.
        var target = TransferFilePlan.CreateDownloadTarget(
            @"C:\downloads\report.pdf", null, Guid.NewGuid());

        Assert.Equal(@"C:\downloads\report.pdf", target.TargetPath);
        Assert.Null(target.TemporaryPath);
    }

    [Fact]
    public void RequiresStagingWhenPickerHasNoLocalPath()
    {
        var error = Assert.Throws<ArgumentException>(() =>
            TransferFilePlan.CreateDownloadTarget(null, null, Guid.NewGuid()));

        Assert.Equal("stagingDirectory", error.ParamName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void StagesWhenPickerHasNoLocalPath(string? pickedPath)
    {
        var id = Guid.NewGuid();

        var target = TransferFilePlan.CreateDownloadTarget(pickedPath, _root, id);

        Assert.Equal(Path.Combine(_root, id.ToString("N")), target.TargetPath);
        Assert.Equal(target.TargetPath, target.TemporaryPath);
    }

    [Fact]
    public void PendingFileItemUsesFileKindAndUploadStatus()
    {
        var createdAt = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);

        var item = TransferFilePlan.CreatePendingFileItem("device-1", "photo.jpg", createdAt);

        Assert.NotEqual(Guid.Empty, item.Id);
        Assert.Equal("file", item.Kind);
        Assert.Equal("device-1", item.Sender);
        Assert.Equal("photo.jpg", item.FileName);
        Assert.Equal(0, item.Size);
        Assert.Equal(createdAt, item.CreatedAt);
        Assert.Equal("上传中", item.Status);
        Assert.Equal("中继", item.Transport);
    }

    [Fact]
    public void StagingDirectoryIsCreatedUnderCallerRoot()
    {
        var directory = TransferFilePlan.GetStagingDirectory(_root);

        Assert.Equal(Path.Combine(_root, "TransferAssistant", "staging"), directory);
        Assert.True(Directory.Exists(directory));
    }

    [Fact]
    public void DeleteQuietlyRemovesExistingFileAndIgnoresMissingFile()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "staged.bin");
        File.WriteAllText(path, "data");

        TransferFilePlan.DeleteQuietly(path);
        TransferFilePlan.DeleteQuietly(path);
        TransferFilePlan.DeleteQuietly(null);

        Assert.False(File.Exists(path));
    }
}
