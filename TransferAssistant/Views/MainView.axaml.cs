using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using TransferAssistant.Services;
using TransferAssistant.ViewModels;

namespace TransferAssistant.Views;

/// <summary>
/// Thin view layer: platform integration (drag/drop and the Avalonia interaction adapter) only.
/// All application state and commands live in <see cref="MainViewModel"/>.
/// </summary>
public partial class MainView : UserControl
{
    private readonly AvaloniaUserInteraction _interaction;
    private readonly MainViewModel _viewModel;

    public MainView()
    {
        InitializeComponent();
        _interaction = new AvaloniaUserInteraction(this);
        _viewModel = new MainViewModel(_interaction);
        DataContext = _viewModel;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, FilesDragOver);
        AddHandler(DragDrop.DropEvent, FilesDropped);

        AttachedToVisualTree += (_, _) => _viewModel.Attach();
        DetachedFromVisualTree += (_, _) => _viewModel.Detach();
    }

    private void FilesDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = !OperatingSystem.IsAndroid() && _viewModel.IsFilesTab && _viewModel.IsConnected &&
            e.DataTransfer.TryGetFiles()?.Any(file => file is IStorageFile) == true
                ? DragDropEffects.Copy
                : DragDropEffects.None;
    }

    // Drag-drop callbacks must be void; the view model reports failures through Status.
    private async void FilesDropped(object? sender, DragEventArgs e)
    {
        if (OperatingSystem.IsAndroid() || !_viewModel.IsFilesTab || !_viewModel.IsConnected) return;
        var files = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().ToArray();
        if (files is null) return;
        try
        {
            var picked = new List<PickedFile>(files.Length);
            foreach (var file in files)
                picked.Add(await _interaction.CreatePickedFileAsync(file, CancellationToken.None));
            await _viewModel.SendFilesAsync(picked);
        }
        catch (Exception error)
        {
            _viewModel.ReportError("发送文件失败: " + error.Message);
        }
    }
}
