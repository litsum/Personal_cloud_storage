using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using TransferAssistant.Core;

namespace TransferAssistant.Views;

public partial class MainView : UserControl
{
    private readonly string _deviceId = Guid.NewGuid().ToString("N");
    private readonly ObservableCollection<TransferRow> _clips = [];
    private readonly ObservableCollection<TransferRow> _files = [];
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _fileGate = new(1, 1);
    private readonly ClientSettingsStore _settingsStore = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _transfers = [];
    private RelayClient? _client;
    private LanPeerService? _lan;
    private CancellationTokenSource? _eventsStop;
    private CancellationTokenSource? _sessionStop;
    private int _sessionEpoch;
    private string _serverUrl = ServerDefaults.Url;
    private Guid? _latestClipboardId;
    private string? _lastLocalClipboard;
    private string? _activeKey;
    private bool _settingsLoaded;
    private bool _autoConnectPending;
    private bool _showingFiles;
    private bool _isDetached;
    private bool _hubsSubscribed;

    public MainView()
    {
        InitializeComponent();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, FilesDragOver);
        AddHandler(DragDrop.DropEvent, FilesDropped);
        ItemList.ItemsSource = _clips;
        var settings = _settingsStore.Load();
        _serverUrl = settings.Url;
        ServerUrlBox.Text = _serverUrl;
        SaveLoginMode.IsChecked = settings.RememberLogin;
        TemporaryMode.IsChecked = !settings.RememberLogin;
        if (settings.RememberLogin && !string.IsNullOrEmpty(settings.SavedKey))
        {
            KeyBox.Text = settings.SavedKey;
            _autoConnectPending = true;
        }
        _settingsLoaded = true;
        RefreshButton.IsVisible = true;
        AttachedToVisualTree += (_, _) =>
        {
            _isDetached = false;
            SubscribeHubs();
            if (!_autoConnectPending) return;
            _autoConnectPending = false;
            _ = RunSafeAsync(ConnectAsync, "连接");
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _isDetached = true;
            UnsubscribeHubs();
            DisconnectCore();
            ResetSessionUi();
        };
        SubscribeHubs();
    }

    // ---- guarded async plumbing -------------------------------------------------

    private async Task RunSafeAsync(Func<Task> action, string operation)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { SetStatus(operation + "失败: " + error.Message); }
    }

    private void SetStatus(string text)
    {
        if (Dispatcher.UIThread.CheckAccess()) ConnectionStatus.Text = text;
        else Dispatcher.UIThread.Post(() => ConnectionStatus.Text = text);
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

    // ---- connection lifecycle ---------------------------------------------------

    private async void ConnectClicked(object? sender, RoutedEventArgs e) =>
        await RunSafeAsync(ConnectAsync, "连接");

    private async Task ConnectAsync()
    {
        var key = KeyBox.Text;
        if (string.IsNullOrEmpty(key))
        {
            SetStatus("请输入密钥");
            return;
        }
        if (!await _connectGate.WaitAsync(0)) return;
        ConnectButton.IsEnabled = false;
        RelayClient? pendingClient = null;
        try
        {
            var pin = _serverUrl.TrimEnd('/').Equals(ServerDefaults.Url, StringComparison.OrdinalIgnoreCase)
                ? ServerDefaults.CertificateSha256 : null;
            var client = new RelayClient(_serverUrl, key, _deviceId, pin,
                enableHttp3: IsFlagEnabled(Environment.GetEnvironmentVariable("TRANSFER_HTTP3")));
            pendingClient = client;
            // Snapshot the mode before the request: the radio buttons are still visible until the
            // session attaches, and PersistSettings runs after _activeKey is set.
            var rememberLogin = SaveLoginMode.IsChecked == true;
            var items = await client.GetItemsAsync();
            // The previous client is still live if the request above failed; only swap on success.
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
            SetStatus("连接失败: 无法访问 " + _serverUrl + " （" + DescribeTransportError(error) + "）");
        }
        catch (Exception error) { SetStatus("连接失败: " + error.Message); }
        finally
        {
            pendingClient?.Dispose();
            ConnectButton.IsEnabled = true;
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
        try { _lastLocalClipboard = await ReadClipboardAsync(); }
        catch (Exception error) { warnings.Add("剪贴板读取失败: " + error.Message); }
        if (latest is not null && latest.Sender != _deviceId && latest.Text is not null)
        {
            _lastLocalClipboard = latest.Text;
            try
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } connectedClipboard)
                    await connectedClipboard.SetTextAsync(latest.Text);
            }
            catch (Exception error) { warnings.Add("剪贴板写入失败: " + error.Message); }
        }
        Display(items);
        LogoutButton.IsVisible = true;
        SessionModePanel.IsVisible = false;
        ConnectButton.IsVisible = false;
        KeyBox.IsReadOnly = true;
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
            try { MobileSyncHub.StartSession?.Invoke(new MobileSyncSession(_serverUrl, key, _deviceId, pin, _latestClipboardId)); }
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
                Dispatcher.UIThread.Post(() => { _ = RunSafeAsync(RefreshAsync, "同步"); });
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
        LogoutButton.IsVisible = false;
        SessionModePanel.IsVisible = true;
        ConnectButton.IsVisible = true;
        ConnectButton.IsEnabled = true;
        KeyBox.IsReadOnly = false;
    }

    private void OnLanSendProgress(Guid id, TransferProgress progress)
    {
        if (_lan is null) return;
        var row = _files.FirstOrDefault(value => value.Item.Id == id);
        if (row is not null) row.Report(progress);
        SetStatus($"直连发送中 {progress.Fraction:P0}");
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

    /// <summary>
    /// Creates the progress sink for one transfer attempt. The returned sink reports into the row
    /// only while its session is current, so a late report from a cancelled session is dropped.
    /// </summary>
    private IProgress<TransferProgress> CreateProgress(TransferRow row, int epoch) =>
        new Progress<TransferProgress>(progress =>
        {
            if (epoch != _sessionEpoch) return;
            row.Report(progress);
            SetStatus($"传输中 {progress.Fraction:P0}");
        });

    /// <summary>Registers a per-row cancellation source for a running transfer.</summary>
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
    }    // ---- clipboard / mobile sync ------------------------------------------------

    private void OnClipboardChanged() =>
        Dispatcher.UIThread.Post(() => { _ = RunSafeAsync(PushClipboardAsync, "剪贴板同步"); });

    private void OnRemoteChanged() =>
        Dispatcher.UIThread.Post(() => { _ = RunSafeAsync(RefreshAsync, "同步"); });

    private void OnForegrounded() =>
        Dispatcher.UIThread.Post(() => { _ = RunSafeAsync(ForegroundedAsync, "同步"); });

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
            var clipboard = await ReadClipboardAsync();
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
            var clipboard = await ReadClipboardAsync();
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

    private async void RefreshClicked(object? sender, RoutedEventArgs e) =>
        await RunSafeAsync(RefreshFromButtonAsync, "刷新");

    private async Task RefreshFromButtonAsync()
    {
        RefreshButton.IsEnabled = false;
        try { await RefreshAsync(); }
        finally { RefreshButton.IsEnabled = true; }
    }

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
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } service)
                        await service.SetTextAsync(latest.Text);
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

    private async Task<string?> ReadClipboardAsync() =>
        TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;

    private string ConnectedStatus() => OperatingSystem.IsAndroidVersionAtLeast(29)
        ? "已连接 · 后台接收；本机复制需打开应用"
        : _lan is null ? "已连接 · 中继同步" : "已连接 · 自动同步";

    private void Display(IReadOnlyList<TransferItem> items)
    {
        _clips.Clear();
        foreach (var item in items.Where(item => item.Kind == "text").Take(10))
            _clips.Add(new TransferRow(item, item.Text ?? "", $"{item.CreatedAt.ToLocalTime():MM-dd HH:mm} · {item.Status}", "复制"));
        var incoming = items.Where(item => item.Kind == "file")
            .DistinctBy(item => item.Id)
            .ToArray();
        // Drop rows the server no longer reports (history eviction or room switch).
        foreach (var stale in _files.Where(row => incoming.All(item => item.Id != row.Item.Id)).ToArray())
            _files.Remove(stale);
        foreach (var item in incoming)
        {
            // Reuse the existing row so an SSE-driven refresh does not wipe the progress bar of a
            // transfer that is still running.
            var row = _files.FirstOrDefault(existing => existing.Item.Id == item.Id);
            if (row is null)
            {
                row = new TransferRow(item, item.FileName ?? "文件", "", "接收");
                _files.Add(row);
            }
            else row.Refresh(item);
            row.UpdateDetail($"{item.Size / 1024d / 1024d:F2} MB · {item.Transport} · {item.Status}");
        }
    }

    // ---- tabs / settings (synchronous UI state) ---------------------------------

    private void ClipboardTabClicked(object? sender, RoutedEventArgs e) => SelectTab(false);
    private void FilesTabClicked(object? sender, RoutedEventArgs e) => SelectTab(true);
    private void SettingsTabClicked(object? sender, RoutedEventArgs e)
    {
        ContentPanel.IsVisible = false;
        SettingsPanel.IsVisible = true;
        SettingsTab.Foreground = Avalonia.Media.Brushes.SeaGreen;
        ClipboardTab.Foreground = Avalonia.Media.Brushes.Black;
        FilesTab.Foreground = Avalonia.Media.Brushes.Black;
    }

    private void SelectTab(bool files)
    {
        _showingFiles = files;
        ItemList.ItemsSource = files ? _files : _clips;
        ContentPanel.IsVisible = true;
        SettingsPanel.IsVisible = false;
        SectionTitle.Text = files ? "传输文件" : "最近 10 条剪贴板";
        AddFileButton.IsVisible = files;
        FilesTab.Foreground = files ? Avalonia.Media.Brushes.SeaGreen : Avalonia.Media.Brushes.Black;
        ClipboardTab.Foreground = files ? Avalonia.Media.Brushes.Black : Avalonia.Media.Brushes.SeaGreen;
        SettingsTab.Foreground = Avalonia.Media.Brushes.Black;
    }

    private void SessionModeChanged(object? sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded || _activeKey is not null || (sender as RadioButton)?.IsChecked != true) return;
    }

    private void ShowKeyChanged(object? sender, RoutedEventArgs e) =>
        KeyBox.RevealPassword = ShowKeyBox.IsChecked == true;

    /// <summary>
    /// Persists the current server URL and, depending on the mode chosen before connecting, the key.
    /// The mode is passed in because <see cref="_activeKey"/> is already set when this runs after a
    /// successful connect, which would make "read the radio buttons" fragile.
    /// </summary>
    private void PersistSettings(bool? rememberLogin = null)
    {
        var save = rememberLogin ?? (SaveLoginMode.IsChecked == true);
        _settingsStore.Save(new ClientSettings(
            _serverUrl,
            save && _activeKey is not null ? _activeKey : null,
            save && _activeKey is not null));
    }

    private async void CopyKeyClicked(object? sender, RoutedEventArgs e) =>
        await RunSafeAsync(CopyKeyAsync, "复制");

    private async Task CopyKeyAsync()
    {
        var key = KeyBox.Text;
        if (string.IsNullOrEmpty(key)) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        _lastLocalClipboard = key;
        await clipboard.SetTextAsync(key);
        SetStatus("密钥已复制");
    }

    private void LogoutClicked(object? sender, RoutedEventArgs e)
    {
        string? stopError = null;
        DisconnectCore();
        try { MobileSyncHub.StopSession?.Invoke(); }
        catch (Exception error) { stopError = error.Message; }
        KeyBox.Text = null;
        TemporaryMode.IsChecked = true;
        ResetSessionUi();
        Display([]);
        try
        {
            PersistSettings();
            SetStatus(stopError is null ? "已退出" : "已退出，但停止后台同步失败: " + stopError);
        }
        catch (Exception error) { SetStatus("已退出，但清除保存密钥失败: " + error.Message); }
    }

    private void SaveServerClicked(object? sender, RoutedEventArgs e)
    {
        var candidate = ServerUrlBox.Text?.Trim().TrimEnd('/');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            SettingsMessage.Text = "请输入有效的 HTTP 或 HTTPS 地址";
            return;
        }
        if (uri.Scheme == "http" && !uri.IsLoopback &&
            !(uri.Host.StartsWith("10.") || uri.Host.StartsWith("192.168.") || uri.Host.StartsWith("172.")))
        {
            SettingsMessage.Text = "公网地址必须使用 HTTPS";
            return;
        }
        var previousUrl = _serverUrl;
        _serverUrl = candidate!;
        try { PersistSettings(); }
        catch (Exception error)
        {
            _serverUrl = previousUrl;
            SettingsMessage.Text = "保存失败: " + error.Message;
            return;
        }
        DisconnectCore();
        try { MobileSyncHub.StopSession?.Invoke(); }
        catch (Exception) { /* A failed stop is already reported by the next connect attempt. */ }
        ResetSessionUi();
        SetStatus("服务器地址已更新，请重新连接");
        SettingsMessage.Text = "已保存";
    }

    // ---- text / file transfer ---------------------------------------------------

    private async void SendTextClicked(object? sender, RoutedEventArgs e) =>
        await RunSafeAsync(SendMessageAsync, "发送");

    private async Task SendMessageAsync()
    {
        if (_client is not { } client) { SetStatus("请先连接"); return; }
        var text = MessageInput.Text;
        if (string.IsNullOrEmpty(text)) return;
        var epoch = _sessionEpoch;
        var token = SessionToken;
        SendTextButton.IsEnabled = false;
        try
        {
            await client.SendTextAsync(text, token);
            MessageInput.Text = "";
            await RefreshAsync();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { if (epoch == _sessionEpoch) SetStatus("发送失败: " + error.Message); }
        finally { SendTextButton.IsEnabled = true; }
    }

    private void FilesDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = !OperatingSystem.IsAndroid() && _showingFiles && _client is not null &&
            e.DataTransfer.TryGetFiles()?.Any(file => file is IStorageFile) == true ? DragDropEffects.Copy : DragDropEffects.None;
    }

    // Drag-drop callbacks must be void; the guarded helper provides the catch boundary.
    private async void FilesDropped(object? sender, DragEventArgs e) =>
        await RunSafeAsync(() => DropFilesAsync(e), "发送文件");

    private async Task DropFilesAsync(DragEventArgs e)
    {
        if (OperatingSystem.IsAndroid() || !_showingFiles || _client is null) return;
        var files = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().ToArray();
        if (files is null) return;
        foreach (var file in files) await SendFileAsync(file);
    }

    private async void SendFileClicked(object? sender, RoutedEventArgs e) =>
        await RunSafeAsync(PickAndSendFileAsync, "发送文件");

    private async Task PickAndSendFileAsync()
    {
        if (_client is null) { SetStatus("请先连接"); return; }
        var picker = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (picker is null) return;
        AddFileButton.IsEnabled = false;
        try
        {
            var selected = await picker.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false, Title = "选择发送文件" });
            if (selected.Count == 0) return;
            await SendFileAsync(selected[0]);
        }
        finally { AddFileButton.IsEnabled = true; }
    }

    private async Task SendFileAsync(IStorageFile file)
    {
        if (_client is not { } client) { SetStatus("请先连接"); return; }
        var epoch = _sessionEpoch;
        var row = new TransferRow(
            new TransferItem(Guid.NewGuid(), "file", _deviceId, null, file.Name, 0, DateTimeOffset.UtcNow, "上传中", "中继"),
            file.Name,
            "准备上传…",
            "发送");
        row.Begin("准备上传…");
        _files.Insert(0, row);
        TrackTransfer(row);
        if (!await TryEnterAsync(_fileGate, row.TransferToken))
        {
            UntrackTransfer(row);
            return;
        }
        try
        {
            if (epoch != _sessionEpoch) return;
            var path = await GetReadablePathAsync(file, row.TransferToken);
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
        }
    }

    private async void CancelItemClicked(object? sender, RoutedEventArgs e) =>
        await RunSafeAsync(async () =>
        {
            if ((sender as Button)?.Tag is not TransferRow row) return;
            if (!_transfers.TryGetValue(row.Item.Id, out var stop)) return;
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            row.UpdateProgressText("正在取消…");
            SetStatus("正在取消");
            await Task.CompletedTask;
        }, "取消");

    private async void ItemActionClicked(object? sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => ActOnItemAsync(sender), "操作");

    private async Task ActOnItemAsync(object? sender)
    {
        if ((sender as Button)?.Tag is not TransferRow row) return;
        var button = sender as Button;
        if (button is not null) button.IsEnabled = false;
        try
        {
            if (row.Item.Kind == "text")
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && row.Item.Text is not null)
                {
                    _lastLocalClipboard = row.Item.Text;
                    await clipboard.SetTextAsync(row.Item.Text);
                    SetStatus("已复制");
                }
                return;
            }
            if (_client is not { } client) { SetStatus("请先连接"); return; }
            var epoch = _sessionEpoch;
            var picker = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (picker is null) return;
            var selected = await picker.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = row.Item.FileName, Title = "接收文件" });
            if (selected is null) return;
            var path = selected.TryGetLocalPath();
            var temporaryPath = path is null ? Path.Combine(GetStagingDirectory(), Guid.NewGuid().ToString("N")) : null;
            path ??= temporaryPath!;
            if (!await TryEnterAsync(_fileGate, row.TransferToken)) return;
            row.Begin("正在接收");
            TrackTransfer(row);
            try
            {
                var token = row.TransferToken;
                if (row.Item.Transport == "局域网直连")
                {
                    if (_lan is null) throw new IOException("局域网直连当前不可用");
                    await _lan.DownloadAsync(row.Item.Sender, row.Item.Id, path, row.Item.Sha256, CreateProgress(row, epoch), token);
                }
                else await client.DownloadAsync(row.Item.Id, path, CreateProgress(row, epoch), markReceived: false,
                    cancellationToken: token, expectedSha256: row.Item.Sha256, expectedSize: row.Item.Size);
                if (temporaryPath is not null)
                {
                    await using var input = File.OpenRead(temporaryPath);
                    await using var output = await selected.OpenWriteAsync();
                    await input.CopyToAsync(output);
                    await output.FlushAsync();
                }
                await client.MarkReceivedAsync(row.Item.Id, row.TransferToken);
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
                if (temporaryPath is not null && File.Exists(temporaryPath))
                {
                    try { File.Delete(temporaryPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        finally
        {
            if (button is not null) button.IsEnabled = true;
        }
    }

    private static string GetStagingDirectory()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TransferAssistant", "staging");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static async Task<string> GetReadablePathAsync(IStorageFile file, CancellationToken cancellationToken)
    {
        if (file.TryGetLocalPath() is { } path) return path;
        var directory = Path.Combine(GetStagingDirectory(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var staged = Path.Combine(directory, Path.GetFileName(file.Name));
        await using var input = await file.OpenReadAsync();
        await using var output = File.Create(staged);
        await input.CopyToAsync(output, cancellationToken);
        return staged;
    }
}

/// <summary>
/// One row of the transfer list. Implements change notification so a running transfer can update
/// its own progress bar without rebuilding the whole list.
/// </summary>
public sealed class TransferRow(TransferItem item, string title, string detail, string actionLabel) : INotifyPropertyChanged
{
    private readonly object _sync = new();
    private long _lastBytes;
    private DateTimeOffset _lastSample = DateTimeOffset.MinValue;
    private double _bytesPerSecond;
    private CancellationTokenSource? _transferStop;
    private double _percent;
    private string _progressText = "";
    private string _detail = detail;
    private string _errorText = "";
    private bool _isBusy;

    public event PropertyChangedEventHandler? PropertyChanged;

    public TransferItem Item { get; private set; } = item;
    public string Title { get; } = title;
    public string ActionLabel { get; } = actionLabel;

    public string Detail => _detail;
    public double Percent => _percent;
    public string ProgressText => _progressText;
    public string ErrorText => _errorText;
    public bool HasError => _errorText.Length > 0;
    public bool IsBusy => _isBusy;

    /// <summary>Cancellation token that a running transfer should honour.</summary>
    public CancellationToken TransferToken
    {
        get
        {
            lock (_sync)
            {
                _transferStop ??= new CancellationTokenSource();
                return _transferStop.Token;
            }
        }
    }

    public void Refresh(TransferItem updated)
    {
        if (updated.Id != Item.Id) return;
        Item = updated;
    }

    public void UpdateDetail(string text) => Set(() => _detail, text, ref _detail, nameof(Detail));

    public void UpdateProgressText(string text) => Set(() => _progressText, text, ref _progressText, nameof(ProgressText));

    public void Begin(string text)
    {
        Set(() => _isBusy, true, ref _isBusy, nameof(IsBusy));
        UpdateDetail(text);
        Set(() => _errorText, "", ref _errorText, nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        UpdateProgressText("");
        Set(() => _percent, 0, ref _percent, nameof(Percent));
    }

    public void Complete(string text)
    {
        Set(() => _percent, 1, ref _percent, nameof(Percent));
        UpdateProgressText(text);
        UpdateDetail(text);
        Set(() => _isBusy, false, ref _isBusy, nameof(IsBusy));
    }

    public void Fail(string message)
    {
        Set(() => _errorText, message, ref _errorText, nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        UpdateProgressText("");
        UpdateDetail("失败 · 可重试");
        Set(() => _isBusy, false, ref _isBusy, nameof(IsBusy));
    }

    /// <summary>Releases the per-row cancellation source once a transfer attempt finished.</summary>
    public void EndTransfer()
    {
        lock (_sync)
        {
            if (_transferStop is { } stop)
            {
                _transferStop = null;
                try { stop.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
        _lastSample = DateTimeOffset.MinValue;
        _bytesPerSecond = 0;
    }

    public void Report(TransferProgress progress)
    {
        if (!_isBusy) return;
        var now = DateTimeOffset.UtcNow;
        double speed;
        lock (_sync)
        {
            if (_lastSample != DateTimeOffset.MinValue && progress.Transferred > _lastBytes)
            {
                var elapsed = (now - _lastSample).TotalSeconds;
                if (elapsed > 0.2)
                {
                    var sample = (progress.Transferred - _lastBytes) / elapsed;
                    // Smooth the instantaneous speed so the label does not flicker.
                    _bytesPerSecond = _bytesPerSecond <= 0 ? sample : _bytesPerSecond * 0.6 + sample * 0.4;
                    _lastSample = now;
                    _lastBytes = progress.Transferred;
                }
            }
            else
            {
                _lastSample = now;
                _lastBytes = progress.Transferred;
            }
            speed = _bytesPerSecond;
        }

        Set(() => _percent, progress.Fraction, ref _percent, nameof(Percent));
        var parts = new List<string>();
        if (progress.Total > 0)
        {
            parts.Add($"{progress.Fraction:P0}");
            parts.Add(progress.FormatTransferred());
            if (!progress.Legacy && progress.Total > TransferProgress.DefaultChunkSize)
                parts.Add(progress.FormatChunks(TransferProgress.DefaultChunkSize));
        }
        if (speed > 0) parts.Add(TransferProgress.FormatSpeed(speed));
        if (progress.Total > 0 && speed > 0)
            parts.Add(TransferProgress.FormatRemaining(progress.Total - progress.Transferred, speed));
        if (progress.HasResume) parts.Add($"已续传 {progress.Resumed} 字节起（{progress.ResumeFraction:P0}）");
        UpdateProgressText(string.Join(" · ", parts));
    }

    private void Set<T>(Func<T> read, T value, ref T field, string name)
    {
        if (EqualityComparer<T>.Default.Equals(read(), value)) return;
        field = value;
        OnPropertyChanged(name);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
