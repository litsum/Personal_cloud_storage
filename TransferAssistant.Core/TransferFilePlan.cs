namespace TransferAssistant.Core;

/// <summary>Where a downloaded file should be written, plus the staging copy used when the
/// picker cannot provide a local path (for example Android's document provider).</summary>
public sealed record DownloadTarget(string TargetPath, string? TemporaryPath);

/// <summary>Filesystem-only transfer planning rules, kept free of Avalonia so they are unit testable.</summary>
public static class TransferFilePlan
{
    public static string GetStagingDirectory(string? localApplicationData = null)
    {
        var root = localApplicationData ??
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var directory = Path.Combine(root, "TransferAssistant", "staging");
        Directory.CreateDirectory(directory);
        return directory;
    }

    public static DownloadTarget CreateDownloadTarget(
        string? pickedPath, string stagingDirectory, Guid itemId)
    {
        if (!string.IsNullOrWhiteSpace(pickedPath))
            return new DownloadTarget(pickedPath, null);

        var stagedPath = Path.Combine(stagingDirectory, itemId.ToString("N"));
        return new DownloadTarget(stagedPath, stagedPath);
    }

    public static TransferItem CreatePendingFileItem(
        string deviceId, string fileName, DateTimeOffset? createdAt = null) =>
        new(Guid.NewGuid(), "file", deviceId, null, fileName, 0,
            createdAt ?? DateTimeOffset.UtcNow, "上传中", "中继");

    public static void DeleteQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
