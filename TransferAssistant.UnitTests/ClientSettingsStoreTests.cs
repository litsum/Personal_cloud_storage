using System.Text;
using TransferAssistant.Core;

namespace TransferAssistant.UnitTests;

public sealed class ClientSettingsStoreTests : IDisposable
{
    private readonly string _directory;
    private readonly string _path;

    public ClientSettingsStoreTests()
    {
        _directory = Path.Combine(
            AppContext.BaseDirectory, ".tmp-tests", "ta-unit-" + Guid.NewGuid().ToString("N"));
        _path = Path.Combine(_directory, "settings.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void SaveThenLoadRoundTripsEveryField()
    {
        var store = new ClientSettingsStore(_path);
        var expected = new ClientSettings("http://127.0.0.1:5077", "  云 key  ", RememberLogin: true);

        store.Save(expected);

        Assert.Equal(expected, store.Load());
    }

    [Fact]
    public void SaveLeavesOnlyTheTargetFile()
    {
        var store = new ClientSettingsStore(_path);

        store.Save(new ClientSettings("http://127.0.0.1:5077", "key", true));

        var files = Directory.GetFiles(_directory);
        Assert.Single(files);
        Assert.Equal(Path.GetFullPath(_path), Path.GetFullPath(files[0]));
    }

    [Fact]
    public void MissingFileFallsBackToDefaultWithoutCreatingAnything()
    {
        var store = new ClientSettingsStore(_path);

        var loaded = store.Load();

        Assert.Equal(ServerDefaults.Url, loaded.Url);
        Assert.Null(loaded.SavedKey);
        Assert.False(loaded.RememberLogin);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void CorruptFileFallsBackToDefaultAndIsPreserved()
    {
        Directory.CreateDirectory(_directory);
        const string corrupt = "{ this is not valid json";
        File.WriteAllText(_path, corrupt, Encoding.UTF8);
        var store = new ClientSettingsStore(_path);

        var loaded = store.Load();

        Assert.Equal(ServerDefaults.Url, loaded.Url);
        Assert.Equal(corrupt, File.ReadAllText(_path, Encoding.UTF8));
    }

    [Fact]
    public void BlankUrlFallsBackToDefault()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(_path, """{"Url":"   ","SavedKey":"key","RememberLogin":true}""", Encoding.UTF8);
        var store = new ClientSettingsStore(_path);

        var loaded = store.Load();

        Assert.Equal(ServerDefaults.Url, loaded.Url);
    }
}
