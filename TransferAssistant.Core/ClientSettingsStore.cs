using System.Security;
using System.Text.Json;

namespace TransferAssistant.Core;

public sealed record ClientSettings(string Url, string? SavedKey = null, bool RememberLogin = false);

public sealed class ClientSettingsStore
{
    private readonly string _path;
    private readonly object _writeLock = new();

    public ClientSettingsStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TransferAssistant", "settings.json");
    }

    // 缺失、损坏或不可读的设置一律回退到默认值；磁盘上的原始文件保持不动，不会被静默删除。
    public ClientSettings Load()
    {
        try
        {
            var json = File.ReadAllText(_path);
            if (JsonSerializer.Deserialize<ClientSettings>(json) is { } settings &&
                !string.IsNullOrWhiteSpace(settings.Url))
                return settings;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (SecurityException) { }
        catch (JsonException) { }
        catch (NotSupportedException) { }
        catch (ArgumentException) { }
        return new ClientSettings(ServerDefaults.Url);
    }

    // 先写同目录临时文件并落盘，再原子替换目标文件；任一步失败都会清理临时文件并保持旧设置不变。
    public void Save(ClientSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_writeLock)
        {
            var targetPath = Path.GetFullPath(_path);
            var directory = Path.GetDirectoryName(targetPath)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(
                directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 4096, FileOptions.WriteThrough))
                {
                    JsonSerializer.Serialize(stream, settings);
                    stream.Flush(flushToDisk: true);
                }
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(temporaryPath, targetPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(temporaryPath);
                throw;
            }
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(targetPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
