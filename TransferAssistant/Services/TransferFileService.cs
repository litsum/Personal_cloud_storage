using Avalonia.Platform.Storage;
using TransferAssistant.Core;

namespace TransferAssistant.Services;

/// <summary>
/// Avalonia-facing adapter for file transfers. Pure path/planning rules live in
/// <see cref="TransferFilePlan"/> so they can be unit tested without a UI.
/// </summary>
public static class TransferFileService
{
    public static string GetStagingDirectory(string? localApplicationData = null) =>
        TransferFilePlan.GetStagingDirectory(localApplicationData);

    public static DownloadTarget CreateDownloadTarget(
        string? pickedPath, string? stagingDirectory, Guid itemId) =>
        TransferFilePlan.CreateDownloadTarget(pickedPath, stagingDirectory, itemId);

    public static TransferItem CreatePendingFileItem(
        string deviceId, string fileName, DateTimeOffset? createdAt = null) =>
        TransferFilePlan.CreatePendingFileItem(deviceId, fileName, createdAt);

    /// <summary>Returns a path the relay client can read, staging non-local picker files first.</summary>
    public static async Task<string> GetReadablePathAsync(
        IStorageFile file, string stagingDirectory, CancellationToken cancellationToken)
    {
        if (file.TryGetLocalPath() is { } path) return path;

        var directory = Path.Combine(stagingDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var staged = Path.Combine(directory, Path.GetFileName(file.Name));
        await using var input = await file.OpenReadAsync();
        await using var output = File.Create(staged);
        await input.CopyToAsync(output, cancellationToken);
        return staged;
    }

    public static void DeleteQuietly(string? path) => TransferFilePlan.DeleteQuietly(path);
}
