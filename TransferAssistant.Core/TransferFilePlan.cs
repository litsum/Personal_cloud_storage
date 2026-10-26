namespace TransferAssistant.Core;

/// <summary>Where a downloaded file should be written, plus the staging copy used when the
/// picker cannot provide a local path (for example Android's document provider).</summary>
public sealed record DownloadTarget(string TargetPath, string? TemporaryPath);

/// <summary>Filesystem-only transfer planning rules, kept free of Avalonia so they are unit testable.</summary>
public static class TransferFilePlan
{
    public static string GetStagingDirectory(string? localApplicationData = null)
    {
        // Tests and custom hosts can pass an explicit root. In the app, keep the normal
        // LocalApplicationData location but degrade to a writable fallback when that
        // location is blocked by a sandbox or a locked-down profile.
        if (!string.IsNullOrWhiteSpace(localApplicationData))
            return CreateDirectory(Path.Combine(localApplicationData, "TransferAssistant", "staging"));

        var configured = Environment.GetEnvironmentVariable("TRANSFER_STAGING_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
            return CreateDirectory(Path.Combine(configured, "TransferAssistant", "staging"));

        var candidates = new[]
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TransferAssistant", "staging"),
            Path.Combine(Path.GetTempPath(), "TransferAssistant", "staging"),
            Path.Combine(AppContext.BaseDirectory, "staging")
        };
        Exception? lastError = null;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try { return CreateDirectory(candidate); }
            catch (Exception error) when (
                error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                lastError = error;
            }
        }
        throw new IOException("无法创建文件暂存目录，请设置 TRANSFER_STAGING_DIR 到可写目录。", lastError);
    }

    private static string CreateDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        return directory;
    }

    public static DownloadTarget CreateDownloadTarget(
        string? pickedPath, string? stagingDirectory, Guid itemId)
    {
        if (!string.IsNullOrWhiteSpace(pickedPath))
            return new DownloadTarget(pickedPath, null);

        if (string.IsNullOrWhiteSpace(stagingDirectory))
            throw new ArgumentException("A staging directory is required when the picker has no local path.",
                nameof(stagingDirectory));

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
