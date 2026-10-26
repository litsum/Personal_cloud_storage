using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using TransferAssistant.Views;

namespace TransferAssistant.Services;

/// <summary>Avalonia adapter for the few platform operations the view model needs.</summary>
public sealed class AvaloniaUserInteraction(MainView view) : IUserInteraction
{
    public async Task<string?> GetClipboardTextAsync()
    {
        var clipboard = TopLevel.GetTopLevel(view)?.Clipboard;
        return clipboard is null ? null : await clipboard.TryGetTextAsync();
    }

    public async Task<bool> TrySetClipboardTextAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(view)?.Clipboard;
        if (clipboard is null) return false;
        await clipboard.SetTextAsync(text);
        return true;
    }

    public async Task<IReadOnlyList<PickedFile>> PickFilesAsync(CancellationToken cancellationToken)
    {
        var picker = TopLevel.GetTopLevel(view)?.StorageProvider;
        if (picker is null) return [];

        var selected = await picker.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = true,
            Title = "选择发送文件"
        });
        var files = new List<PickedFile>(selected.Count);
        foreach (var file in selected)
            files.Add(await CreatePickedFileAsync(file, cancellationToken));
        return files;
    }

    public async Task<PickedFile> CreatePickedFileAsync(IStorageFile file, CancellationToken cancellationToken)
    {
        var localPath = file.TryGetLocalPath();
        if (localPath is not null) return new PickedFile(file.Name, localPath);

        var staging = TransferFileService.GetStagingDirectory();
        var path = await TransferFileService.GetReadablePathAsync(file, staging, cancellationToken);
        return new PickedFile(file.Name, path, path);
    }

    public async Task<SaveTarget?> PickSaveTargetAsync(
        string suggestedFileName,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        var picker = TopLevel.GetTopLevel(view)?.StorageProvider;
        if (picker is null) return null;

        var selected = await picker.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = suggestedFileName,
            Title = "接收文件"
        });
        if (selected is null) return null;

        if (selected.TryGetLocalPath() is { } localPath)
            return new SaveTarget(localPath);

        var staging = TransferFileService.GetStagingDirectory();
        var target = TransferFileService.CreateDownloadTarget(null, staging, itemId);
        return new SaveTarget(target.TargetPath, target.TemporaryPath, async (source, ct) =>
        {
            await using var input = File.OpenRead(source);
            await using var output = await selected.OpenWriteAsync();
            await input.CopyToAsync(output, ct);
            await output.FlushAsync(ct);
        });
    }
}
