using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TransferAssistant.Core;
using TransferAssistant.Services;

namespace TransferAssistant.ViewModels;

/// <summary>
/// Application state and commands for the main screen. The view only supplies platform
/// operations (clipboard, file pickers, drag/drop storage objects) through
/// <see cref="IUserInteraction"/>.
/// </summary>
public partial class MainViewModel : ViewModelBase
{
    private readonly IUserInteraction _ui;
    private readonly ClientSettingsStore _settingsStore;
    private readonly string _deviceId = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _fileGate = new(1, 1);
    private readonly Dictionary<Guid, CancellationTokenSource> _transfers = [];
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private RelayClient? _client;
    private LanPeerService? _lan;
    private CancellationTokenSource? _eventsStop;
    private CancellationTokenSource? _sessionStop;
    private int _sessionEpoch;
    private Guid? _latestClipboardId;
    private string? _lastLocalClipboard;
    private string? _activeKey;
    private bool _autoConnectPending;
    private bool _isDetached;
    private bool _attached;
    private bool _hubsSubscribed;

    public MainViewModel(
        IUserInteraction userInteraction,
        ClientSettingsStore? settingsStore = null,
        string? deviceId = null)
    {
        _ui = userInteraction;
        _settingsStore = settingsStore ?? new ClientSettingsStore();
        if (deviceId is not null) _deviceId = deviceId;

        var settings = _settingsStore.Load();
        ServerUrl = settings.Url;
        Key = settings.SavedKey ?? "";
        RememberLogin = settings.RememberLogin;
        _autoConnectPending = settings.RememberLogin && !string.IsNullOrEmpty(settings.SavedKey);
    }

    public ObservableCollection<TransferRow> Clips { get; } = [];
    public ObservableCollection<TransferRow> Files { get; } = [];
    public ObservableCollection<TransferRow> CurrentItems => IsFilesTab ? Files : Clips;

    [ObservableProperty]
    private string _status = "未连接";

    [ObservableProperty]
    private string _key = "";

    [ObservableProperty]
    private bool _showKey;

    [ObservableProperty]
    private bool _rememberLogin;

    [ObservableProperty]
    private string _serverUrl = ServerDefaults.Url;

    [ObservableProperty]
    private string _settingsMessage = "";

    [ObservableProperty]
    private string _messageInput = "";

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isKeyReadOnly;

    [ObservableProperty]
    private bool _showSessionMode = true;

    [ObservableProperty]
    private bool _showConnect = true;

    [ObservableProperty]
    private bool _showLogout;

    [ObservableProperty]
    private string _activeTab = "clipboard";

    [ObservableProperty]
    private string _sectionTitle = "最近 10 条剪贴板";

    public bool IsClipboardTab => ActiveTab == "clipboard";
    public bool IsFilesTab => ActiveTab == "files";
    public bool IsSettingsTab => ActiveTab == "settings";
    public bool ShowContent => !IsSettingsTab;
    public bool ShowAddFile => IsFilesTab;
    public bool CanEditSessionMode => !IsConnected;

    public bool IsTemporary
    {
        get => !RememberLogin;
        set
        {
            if (value) RememberLogin = false;
        }
    }

    partial void OnRememberLoginChanged(bool value)
    {
        OnPropertyChanged(nameof(IsTemporary));
    }

    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditSessionMode));
    }

    partial void OnActiveTabChanged(string value)
    {
        SectionTitle = value switch
        {
            "files" => "传输文件",
            "settings" => "设置",
            _ => "最近 10 条剪贴板"
        };
        OnPropertyChanged(nameof(IsClipboardTab));
        OnPropertyChanged(nameof(IsFilesTab));
        OnPropertyChanged(nameof(IsSettingsTab));
        OnPropertyChanged(nameof(ShowContent));
        OnPropertyChanged(nameof(ShowAddFile));
        OnPropertyChanged(nameof(CurrentItems));
    }

    // ---- view lifecycle ---------------------------------------------------------

    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        _isDetached = false;
        SubscribeHubs();
        if (!_autoConnectPending) return;
        _autoConnectPending = false;
        _ = RunSafeAsync(ConnectAsync, "连接");
    }

    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _isDetached = true;
        UnsubscribeHubs();
        DisconnectCore();
        ResetSessionUi();
    }

    public void ReportError(string message) => SetStatus(message);

    // ---- tab commands -----------------------------------------------------------

    [RelayCommand]
    private void ShowClipboard() => ActiveTab = "clipboard";

    [RelayCommand]
    private void ShowFiles() => ActiveTab = "files";

    [RelayCommand]
    private void ShowSettings() => ActiveTab = "settings";

    // ---- connection lifecycle ---------------------------------------------------

    [RelayCommand]
    private async Task ConnectAsync()
    {
        var key = Key;
        if (string.IsNullOrEmpty(key))
        {
            SetStatus("请输入密钥");
            return;
        }
        if (!await _connectGate.WaitAsync(0)) return;
        RelayClient? pendingClient = null;
        try
        {
            var pin = ServerUrl.TrimEnd('/').Equals(ServerDefaults.Url, StringComparison.OrdinalIgnoreCase)
                ? ServerDefaults.CertificateSha256 : null;
            var client = new RelayClient(ServerUrl, key, _deviceId, pin,
                enableHttp3: IsFlagEnabled(Environment.GetEnvironmentVariable("TRANSFER_HTTP3")));
            pendingClient = client;
            // Snapshot the mode before the request: the radio buttons are still visible until the
            // session attaches, and PersistSettings runs after _activeKey is set.
            var rememberLogin = RememberLogin;
            var items = await client.GetItemsAsync();
            if (_isDetached) return;
            pendingClient = null;
            await AttachClientAsync(client, key, items, pin, rememberLogin);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized)
        {
            SetStatus("连接失败: 服务端拒绝了密钥摘要，请检查服务端地址是否为本站服务");
        }
        catch (HttpRequestException error)
        {
            SetStatus("连接失败: 无法访问 " + ServerUrl + " （" + DescribeTransportError(error) + "）");
        }
        catch (Exception error) { SetStatus("连接失败: " + error.Message); }
        finally
        {
            pendingClient?.Dispose();
            _connectGate.Release();
        }
    }

    /// <summary>
    /// Turns the common .NET transport exceptions into the two failures users actually hit:
    /// the server is not running (locally: forgot to start it) or the URL is wrong.
    /// </summary>
    private static string DescribeTransportError(HttpRequestException error)
    {
        var inner = error.InnerException;
        if (inner is System.Net.Sockets.SocketException socket)
        {
            return socket.SocketErrorCode switch
            {
                System.Net.Sockets.SocketError.ConnectionRefused => "连接被拒绝，服务端未启动或端口不对",
                System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData =>
                    "找不到该主机，请检查地址",
                System.Net.Sockets.SocketError.TimedOut => "连接超时，请检查网络或防火墙",
                System.Net.Sockets.SocketError.NetworkUnreachable or System.Net.Sockets.SocketError.HostUnreachable =>
                    "网络不可达，请检查网络或防火墙",
                _ => socket.SocketErrorCode.ToString(),
            };
        }
        if (error.InnerException is System.Security.Authentication.AuthenticationException)
            return "TLS 证书校验失败，服务器证书可能已更换";
        return error.Message;
    }

    private async Task AttachClientAsync(RelayClient client, string key, IReadOnlyList<TransferItem> items, string? pin,
        bool rememberLogin)
    {
        var warnings = new List<string>();
        DisconnectCore();
        _sessionStop = new CancellationTokenSource();
        _client = client;
        _activeKey = key;
        var latest = items.FirstOrDefault(item => item.Kind == "text");
        _latestClipboardId = latest?.Id;
        try { _lastLocalClipboard = await _ui.GetClipboardTextAsync(); }
        catch (Exception error) { warnings.Add("剪贴板读取失败: " + error.Message); }
        if (latest is not null && latest.Sender != _deviceId && latest.Text is not null)
        {
            _lastLocalClipboard = latest.Text;
            try
            {
                if (!await _ui.TrySetClipboardTextAsync(latest.Text))
                    warnings.Add("剪贴板写入失败: 当前平台没有可用的剪贴板");
            }
            catch (Exception error) { warnings.Add("剪贴板写入失败: " + error.Message); }
        }
        Display(items);
        RememberLogin = rememberLogin;
        IsConnected = true;
        IsKeyReadOnly = true;
        ShowSessionMode = false;
        ShowConnect = false;
        ShowLogout = true;
        try { PersistSettings(rememberLogin); }
        catch (Exception error) { warnings.Add("保存失败: " + error.Message); }
        try
        {
            _lan = new LanPeerService(key, _deviceId);
            _lan.SendProgress += OnLanSendProgress;
        }
        catch (Exception) { _lan = null; }
        if (OperatingSystem.IsAndroid())
        {
            try
            {
                MobileSyncHub.StartSession?.Invoke(
                    new MobileSyncSession(ServerUrl, key, _deviceId, pin, _latestClipboardId));
            }
            catch (Exception error) { warnings.Add("后台同步启动失败: " + error.Message); }
        }
        else
        {
            StartWatch(client);
        }
        var status = ConnectedStatus();
        if (warnings.Count > 0) status += " · " + string.Join("；", warnings);
        SetStatus(status);
    }

    private void StartWatch(RelayClient client)
    {
        var stop = new CancellationTokenSource();
        _eventsStop = stop;
        _ = WatchLoopAsync(client, stop);
    }

    private async Task WatchLoopAsync(RelayClient client, CancellationTokenSource stop)
    {
        try
        {
            await client.WatchAsync(() =>
            {
                Post(() => _ = RunSafeAsync(RefreshAsync, "同步"));
                return Task.CompletedTask;
            }, stop.Token);
        }
        catch (Exception) { /* The watch loop reports through the UI, not through exceptions. */ }
        finally
        {
            try { stop.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private void DisconnectCore()
    {
        _sessionEpoch++;
        var events = _eventsStop;
        _eventsStop = null;
        if (events is not null)
        {
            try { events.Cancel(); } catch (ObjectDisposedException) { }
        }
        var session = _sessionStop;
        _sessionStop = null;
        if (session is not null)
        {
            try { session.Cancel(); } catch (ObjectDisposedException) { }
            try { session.Dispose(); } catch (ObjectDisposedException) { }
        }
        if (_lan is not null)
        {
            _lan.SendProgress -= OnLanSendProgress;
            _lan.Dispose();
            _lan = null;
        }
        _client?.Dispose();
        _client = null;
        CancelAllTransfers();
        _latestClipboardId = null;
        MobileSyncHub.LastRemoteText = null;
    }

    private void ResetSessionUi()
    {
        _activeKey = null;
        IsConnected = false;
        IsKeyReadOnly = false;
        ShowSessionMode = true;
        ShowConnect = true;
        ShowLogout = false;
    }

    private void OnLanSendProgress(Guid id, TransferProgress progress)
    {
        Post(() =>
        {
            if (_lan is null) return;
            var row = Files.FirstOrDefault(value => value.Item.Id == id);
            row?.Report(progress);
            Status = $"直连发送中 {progress.Fraction:P0}";
        });
    }

    // ---- transfer tracking ------------------------------------------------------

    private void CancelAllTransfers()
    {
        foreach (var stop in _transfers.Values)
        {
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            try { stop.Dispose(); } catch (ObjectDisposedException) { }
        }
        _transfers.Clear();
    }

    private IProgress<TransferProgress> CreateProgress(TransferRow row, int epoch) =>
        new Progress<TransferProgress>(progress =>
        {
            if (epoch != _sessionEpoch) return;
            row.Report(progress);
            SetStatus($"传输中 {progress.Fraction:P0}");
        });

    private void TrackTransfer(TransferRow row)
    {
        var stop = new CancellationTokenSource();
        CancelAllOf(row);
        _transfers[row.Item.Id] = stop;
    }

    private void CancelAllOf(TransferRow row)
    {
        if (!_transfers.Remove(row.Item.Id, out var previous)) return;
        try { previous.Cancel(); } catch (ObjectDisposedException) { }
        try { previous.Dispose(); } catch (ObjectDisposedException) { }
    }

    private void UntrackTransfer(TransferRow row)
    {
        if (_transfers.Remove(row.Item.Id, out var stop))
        {
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            try { stop.Dispose(); } catch (ObjectDisposedException) { }
        }
        row.EndTransfer();
    }

    // ---- clipboard / mobile sync ------------------------------------------------

    private void SubscribeHubs()
    {
        if (_hubsSubscribed) return;
        _hubsSubscribed = true;
        ClipboardChangeHub.Changed += OnClipboardChanged;
        MobileSyncHub.RemoteChanged += OnRemoteChanged;
        MobileSyncHub.Foregrounded += OnForegrounded;
    }

    private void UnsubscribeHubs()
    {
        if (!_hubsSubscribed) return;
        _hubsSubscribed = false;
        ClipboardChangeHub.Changed -= OnClipboardChanged;
        MobileSyncHub.RemoteChanged -= OnRemoteChanged;
        MobileSyncHub.Foregrounded -= OnForegrounded;
    }

    private void OnClipboardChanged() =>
        Post(() => _ = RunSafeAsync(PushClipboardAsync, "剪贴板同步"));

    private void OnRemoteChanged() =>
        Post(() => _ = RunSafeAsync(RefreshAsync, "同步"));

    private void OnForegrounded() =>
        Post(() => _ = RunSafeAsync(ForegroundedAsync, "同步"));

    private async Task ForegroundedAsync()
    {
        if (_client is null) return;
        await SyncLocalClipboardAsync();
        await RefreshAsync();
    }

    private async Task PushClipboardAsync()
    {
        if (_client is not { } client) return;
        var epoch = _sessionEpoch;
        var token = SessionToken;
        try
        {
            var clipboard = await _ui.GetClipboardTextAsync();
            if (OperatingSystem.IsAndroid() && clipboard == MobileSyncHub.LastRemoteText)
            {
                _lastLocalClipboard = clipboard;
                return;
            }
            if (string.IsNullOrEmpty(clipboard) || clipboard == _lastLocalClipboard) return;
            _lastLocalClipboard = clipboard;
            await client.SendTextAsync(clipboard, token);
            await RefreshAsync();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { if (epoch == _sessionEpoch) SetStatus("剪贴板同步失败: " + error.Message); }
    }

    private async Task SyncLocalClipboardAsync()
    {
        if (_client is not { } client) return;
        var epoch = _sessionEpoch;
        var token = SessionToken;
        try
        {
            var clipboard = await _ui.GetClipboardTextAsync();
            if (clipboard == MobileSyncHub.LastRemoteText) { _lastLocalClipboard = clipboard; return; }
            if (string.IsNullOrEmpty(clipboard) || clipboard == _lastLocalClipboard) return;
            _lastLocalClipboard = clipboard;
            await client.SendTextAsync(clipboard, token);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { if (epoch == _sessionEpoch) SetStatus("剪贴板同步失败: " + error.Message); }
    }

    // ---- list refresh -----------------------------------------------------------

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var epoch = _sessionEpoch;
        if (_client is not { } client) return;
        var token = SessionToken;
        if (!await TryEnterAsync(_refreshGate, token)) return;
        try
        {
            if (epoch != _sessionEpoch) return;
            var items = await client.GetItemsAsync(token);
            if (epoch != _sessionEpoch) return;
            var latest = items.FirstOrDefault(item => item.Kind == "text");
            if (latest is not null && latest.Id != _latestClipboardId)
            {
                _latestClipboardId = latest.Id;
                if (latest.Sender != _deviceId && latest.Text is not null)
                {
                    _lastLocalClipboard = latest.Text;
                    await _ui.TrySetClipboardTextAsync(latest.Text);
                    if (epoch != _sessionEpoch) return;
                }
            }
            Display(items);
            SetStatus(ConnectedStatus());
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { if (epoch == _sessionEpoch) SetStatus("同步失败: " + error.Message); }
        finally { _refreshGate.Release(); }
    }

    private string ConnectedStatus() => OperatingSystem.IsAndroidVersionAtLeast(29)
        ? "已连接 · 后台接收；本机复制需打开应用"
        : _lan is null ? "已连接 · 中继同步" : "已连接 · 自动同步";

    private void Display(IReadOnlyList<TransferItem> items)
    {
        Clips.Clear();
        foreach (var item in items.Where(item => item.Kind == "text").Take(10))
            Clips.Add(new TransferRow(item, item.Text ?? "",
                $"{item.CreatedAt.ToLocalTime():MM-dd HH:mm} · {item.Status}", "复制"));
        var incoming = items.Where(item => item.Kind == "file")
            .DistinctBy(item => item.Id)
            .ToArray();
        foreach (var stale in Files.Where(row => incoming.All(item => item.Id != row.Item.Id)).ToArray())
            Files.Remove(stale);
        foreach (var item in incoming)
        {
            var row = Files.FirstOrDefault(existing => existing.Item.Id == item.Id);
            if (row is null)
            {
                row = new TransferRow(item, item.FileName ?? "文件", "", "接收");
                Files.Add(row);
            }
            else row.Refresh(item);
            row.UpdateDetail($"{item.Size / 1024d / 1024d:F2} MB · {item.Transport} · {item.Status}");
        }
    }

    // ---- settings / session -----------------------------------------------------

    [RelayCommand]
    private async Task CopyKeyAsync()
    {
        if (string.IsNullOrEmpty(Key)) return;
        if (!await _ui.TrySetClipboardTextAsync(Key)) return;
        _lastLocalClipboard = Key;
        SetStatus("密钥已复制");
    }

    [RelayCommand]
    private void Logout()
    {
        string? stopError = null;
        DisconnectCore();
        try { MobileSyncHub.StopSession?.Invoke(); }
        catch (Exception error) { stopError = error.Message; }
        Key = "";
        RememberLogin = false;
        ResetSessionUi();
        Display([]);
        try
        {
            PersistSettings();
            SetStatus(stopError is null ? "已退出" : "已退出，但停止后台同步失败: " + stopError);
        }
        catch (Exception error) { SetStatus("已退出，但清除保存密钥失败: " + error.Message); }
    }

    [RelayCommand]
    private void SaveServer()
    {
        var candidate = ServerUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            SettingsMessage = "请输入有效的 HTTP 或 HTTPS 地址";
            return;
        }
        if (uri.Scheme == "http" && !uri.IsLoopback &&
            !(uri.Host.StartsWith("10.") || uri.Host.StartsWith("192.168.") || uri.Host.StartsWith("172.")))
        {
            SettingsMessage = "公网地址必须使用 HTTPS";
            return;
        }
        var previousUrl = ServerUrl;
        ServerUrl = candidate;
        try { PersistSettings(); }
        catch (Exception error)
        {
            ServerUrl = previousUrl;
            SettingsMessage = "保存失败: " + error.Message;
            return;
        }
        DisconnectCore();
        try { MobileSyncHub.StopSession?.Invoke(); }
        catch (Exception) { /* A failed stop is already reported by the next connect attempt. */ }
        ResetSessionUi();
        SetStatus("服务器地址已更新，请重新连接");
        SettingsMessage = "已保存";
    }

    private void PersistSettings(bool? rememberLogin = null)
    {
        var save = rememberLogin ?? RememberLogin;
        _settingsStore.Save(new ClientSettings(
            ServerUrl,
            save && _activeKey is not null ? _activeKey : null,
            save && _activeKey is not null));
    }

    // ---- text / file transfer ---------------------------------------------------

    [RelayCommand]
    private async Task SendTextAsync()
    {
        if (_client is not { } client) { SetStatus("请先连接"); return; }
        var text = MessageInput;
        if (string.IsNullOrEmpty(text)) return;
        var epoch = _sessionEpoch;
        var token = SessionToken;
        try
        {
            await client.SendTextAsync(text, token);
            MessageInput = "";
            await RefreshAsync();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { if (epoch == _sessionEpoch) SetStatus("发送失败: " + error.Message); }
    }

    [RelayCommand]
    private async Task PickAndSendFileAsync()
    {
        try
        {
            var files = await _ui.PickFilesAsync(CancellationToken.None);
            foreach (var file in files) await SendFileAsync(file);
        }
        catch (Exception error) { SetStatus("发送文件失败: " + error.Message); }
    }

    public async Task SendFilesAsync(IReadOnlyList<PickedFile> files)
    {
        foreach (var file in files) await SendFileAsync(file);
    }

    private async Task SendFileAsync(PickedFile file)
    {
        if (_client is not { } client)
        {
            SetStatus("请先连接");
            TransferFileService.DeleteQuietly(file.CleanupPath);
            return;
        }
        var epoch = _sessionEpoch;
        var row = new TransferRow(
            TransferFileService.CreatePendingFileItem(_deviceId, file.Name),
            file.Name,
            "准备上传…",
            "发送");
        row.Begin("准备上传…");
        Files.Insert(0, row);
        TrackTransfer(row);
        if (!await TryEnterAsync(_fileGate, row.TransferToken))
        {
            UntrackTransfer(row);
            TransferFileService.DeleteQuietly(file.CleanupPath);
            return;
        }
        try
        {
            if (epoch != _sessionEpoch) return;
            var path = file.Path;
            row.UpdateDetail($"待上传 · {TransferProgress.FormatBytes(new FileInfo(path).Length)}");
            var token = row.TransferToken;
            if (_lan?.HasPeers == true)
            {
                var id = Guid.NewGuid();
                _lan.Share(id, path);
                row.UpdateDetail("局域网直连 · 等待对方接收");
                await client.PublishDirectFileAsync(id, path, token);
                if (epoch == _sessionEpoch) SetStatus("已发布 · 等待局域网设备接收");
                row.Complete("已发布 · 等待对方接收");
            }
            else
            {
                if (epoch == _sessionEpoch) SetStatus("正在上传");
                row.Begin("正在上传");
                await client.SendFileAsync(path, CreateProgress(row, epoch), token);
                if (epoch == _sessionEpoch) SetStatus("已传至服务器");
                row.Complete("已传至服务器");
            }
            await RefreshAsync();
        }
        catch (OperationCanceledException) { row.Fail(row.TransferToken.IsCancellationRequested ? "已取消" : "已中断"); }
        catch (ObjectDisposedException) { row.Fail("已中断"); }
        catch (Exception error) { row.Fail(error.Message); if (epoch == _sessionEpoch) SetStatus("上传失败: " + error.Message); }
        finally
        {
            UntrackTransfer(row);
            _fileGate.Release();
            TransferFileService.DeleteQuietly(file.CleanupPath);
        }
    }

    [RelayCommand]
    private void CancelItem(TransferRow? row)
    {
        if (row is null) return;
        if (!_transfers.TryGetValue(row.Item.Id, out var stop)) return;
        try { stop.Cancel(); } catch (ObjectDisposedException) { }
        row.UpdateProgressText("正在取消…");
        SetStatus("正在取消");
    }

    [RelayCommand]
    private async Task ActOnItemAsync(TransferRow? row)
    {
        if (row is null) return;
        if (row.Item.Kind == "text")
        {
            if (row.Item.Text is not null && await _ui.TrySetClipboardTextAsync(row.Item.Text))
            {
                _lastLocalClipboard = row.Item.Text;
                SetStatus("已复制");
            }
            return;
        }
        if (_client is not { } client) { SetStatus("请先连接"); return; }
        var epoch = _sessionEpoch;
        SaveTarget? target;
        try
        {
            target = await _ui.PickSaveTargetAsync(row.Item.FileName ?? "文件", row.Item.Id, SessionToken);
        }
        catch (Exception error)
        {
            SetStatus("接收失败: " + error.Message);
            return;
        }
        if (target is null) return;

        if (!await TryEnterAsync(_fileGate, row.TransferToken))
        {
            TransferFileService.DeleteQuietly(target.TemporaryPath);
            return;
        }
        row.Begin("正在接收");
        TrackTransfer(row);
        try
        {
            var token = row.TransferToken;
            if (row.Item.Transport == "局域网直连")
            {
                if (_lan is null) throw new IOException("局域网直连当前不可用");
                await _lan.DownloadAsync(row.Item.Sender, row.Item.Id, target.TargetPath, row.Item.Sha256,
                    CreateProgress(row, epoch), token);
            }
            else
            {
                await client.DownloadAsync(row.Item.Id, target.TargetPath, CreateProgress(row, epoch),
                    markReceived: false, cancellationToken: token,
                    expectedSha256: row.Item.Sha256, expectedSize: row.Item.Size);
            }
            if (target.CopyFromAsync is not null)
                await target.CopyFromAsync(target.TargetPath, token);
            await client.MarkReceivedAsync(row.Item.Id, token);
            if (epoch == _sessionEpoch) SetStatus("已接收");
            row.Complete("已接收");
            await RefreshAsync();
        }
        catch (OperationCanceledException) { row.Fail(row.TransferToken.IsCancellationRequested ? "已取消" : "已中断"); }
        catch (ObjectDisposedException) { row.Fail("已中断"); }
        catch (Exception error)
        {
            row.Fail(error.Message);
            if (epoch == _sessionEpoch) SetStatus("接收失败: " + error.Message);
        }
        finally
        {
            UntrackTransfer(row);
            _fileGate.Release();
            TransferFileService.DeleteQuietly(target.TemporaryPath);
        }
    }

    // ---- guarded async plumbing -------------------------------------------------

    private async Task RunSafeAsync(Func<Task> action, string operation)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { SetStatus(operation + "失败: " + error.Message); }
    }

    private void SetStatus(string text) => Post(() => Status = text);

    private void Post(Action action)
    {
        if (_uiContext is null || SynchronizationContext.Current == _uiContext) action();
        else _uiContext.Post(_ => action(), null);
    }

    private static bool IsFlagEnabled(string? value) =>
        string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> TryEnterAsync(SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        try
        {
            await gate.WaitAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    private CancellationToken SessionToken
    {
        get
        {
            try { return _sessionStop?.Token ?? CancellationToken.None; }
            catch (ObjectDisposedException) { return CancellationToken.None; }
        }
    }
}
