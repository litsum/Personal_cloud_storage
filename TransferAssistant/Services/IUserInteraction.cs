using Avalonia.Platform.Storage;

namespace TransferAssistant.Services;

/// <summary>A file picked for upload. <see cref="CleanupPath"/> is set when a non-local
/// picker result had to be staged to a temporary local file.</summary>
public sealed record PickedFile(string Name, string Path, string? CleanupPath = null);

/// <summary>A destination chosen for a download. When the picker cannot expose a local path,
/// <see cref="TemporaryPath"/> is the staging file and <see cref="CopyFromAsync"/> writes it to
/// the provider-backed destination chosen by the user.</summary>
public sealed record SaveTarget(
    string TargetPath,
    string? TemporaryPath = null,
    Func<string, CancellationToken, Task>? CopyFromAsync = null);

/// <summary>View/platform operations that cannot live in a view model: clipboard access and
/// native file pickers. Keeping this narrow makes the view model unit testable.</summary>
public interface IUserInteraction
{
    Task<string?> GetClipboardTextAsync();

    Task<bool> TrySetClipboardTextAsync(string text);

    Task<IReadOnlyList<PickedFile>> PickFilesAsync(CancellationToken cancellationToken);

    Task<PickedFile> CreatePickedFileAsync(IStorageFile file, CancellationToken cancellationToken);

    Task<SaveTarget?> PickSaveTargetAsync(
        string suggestedFileName,
        Guid itemId,
        CancellationToken cancellationToken);
}
