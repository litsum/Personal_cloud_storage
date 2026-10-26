using Avalonia.Platform.Storage;
using TransferAssistant.Core;
using TransferAssistant.Services;
using TransferAssistant.ViewModels;

namespace TransferAssistant.UnitTests;

public sealed class MainViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, ".tmp-tests", "vm-" + Guid.NewGuid().ToString("N"));

    private MainViewModel CreateViewModel()
    {
        Directory.CreateDirectory(_root);
        return new MainViewModel(
            new FakeInteraction(),
            new ClientSettingsStore(Path.Combine(_root, "settings.json")),
            "test-device");
    }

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
    public void TabCommands_SwitchTitleCollectionAndToolbar()
    {
        var vm = CreateViewModel();

        Assert.True(vm.IsClipboardTab);
        Assert.Equal("最近 10 条剪贴板", vm.SectionTitle);
        Assert.False(vm.ShowAddFile);
        Assert.Same(vm.Clips, vm.CurrentItems);

        vm.ShowFilesCommand.Execute(null);
        Assert.True(vm.IsFilesTab);
        Assert.Equal("传输文件", vm.SectionTitle);
        Assert.True(vm.ShowAddFile);
        Assert.Same(vm.Files, vm.CurrentItems);

        vm.ShowSettingsCommand.Execute(null);
        Assert.True(vm.IsSettingsTab);
        Assert.False(vm.ShowContent);
        Assert.Equal("设置", vm.SectionTitle);
    }

    [Fact]
    public void TemporaryMode_IsInverseOfRememberLogin()
    {
        var vm = CreateViewModel();

        vm.RememberLogin = true;
        Assert.False(vm.IsTemporary);

        vm.IsTemporary = true;
        Assert.False(vm.RememberLogin);
        Assert.True(vm.IsTemporary);
    }

    [Fact]
    public void Constructor_LoadsServerUrlAndStartsDisconnected()
    {
        var vm = CreateViewModel();

        Assert.Equal(ServerDefaults.Url, vm.ServerUrl);
        Assert.False(vm.IsConnected);
        Assert.True(vm.ShowConnect);
        Assert.False(vm.ShowLogout);
        Assert.False(vm.IsKeyReadOnly);
        Assert.True(vm.CanEditSessionMode);
    }

    private sealed class FakeInteraction : IUserInteraction
    {
        public Task<string?> GetClipboardTextAsync() => Task.FromResult<string?>(null);

        public Task<bool> TrySetClipboardTextAsync(string text) => Task.FromResult(true);

        public Task<IReadOnlyList<PickedFile>> PickFilesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PickedFile>>([]);

        public Task<PickedFile> CreatePickedFileAsync(
            IStorageFile file,
            CancellationToken cancellationToken) =>
            Task.FromResult(new PickedFile("file", "file"));

        public Task<SaveTarget?> PickSaveTargetAsync(
            string suggestedFileName,
            Guid itemId,
            CancellationToken cancellationToken) =>
            Task.FromResult<SaveTarget?>(null);
    }
}
