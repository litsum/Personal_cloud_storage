using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using TransferAssistant.Core;

namespace TransferAssistant.Android;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class ClipboardSyncService : Service
{
    public const string ServerUrlExtra = "serverUrl";
    public const string KeyExtra = "key";
    public const string DeviceIdExtra = "deviceId";
    public const string CertificateExtra = "certificate";
    public const string LatestIdExtra = "latestId";

    private const string ChannelId = "clipboard_sync";
    private const int NotificationId = 1001;
    private CancellationTokenSource? _stop;
    private RelayClient? _client;
    private global::Android.Content.ClipboardManager? _clipboard;
    private ClipboardListener? _listener;
    private Guid? _latestId;
    private string? _lastWrittenText;
    private string? _lastSentText;
    private string? _deviceId;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        StartForeground(NotificationId, CreateNotification());
        StopSession();
        var serverUrl = intent?.GetStringExtra(ServerUrlExtra);
        var key = intent?.GetStringExtra(KeyExtra);
        _deviceId = intent?.GetStringExtra(DeviceIdExtra);
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(_deviceId))
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        _latestId = Guid.TryParse(intent?.GetStringExtra(LatestIdExtra), out var id) ? id : null;
        _clipboard = GetSystemService(Context.ClipboardService) as global::Android.Content.ClipboardManager;
        _stop = new CancellationTokenSource();
        _client = new RelayClient(serverUrl, key, _deviceId, intent?.GetStringExtra(CertificateExtra));
        if (!OperatingSystem.IsAndroidVersionAtLeast(29) && _clipboard is not null)
        {
            _listener = new ClipboardListener(this);
            _clipboard.AddPrimaryClipChangedListener(_listener);
        }
        _ = WatchAsync(_client, _stop.Token);
        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        StopSession();
        base.OnDestroy();
    }

    private void StopSession()
    {
        _stop?.Cancel();
        if (_listener is not null) _clipboard?.RemovePrimaryClipChangedListener(_listener);
        _listener = null;
        _client?.Dispose();
        _client = null;
        _stop?.Dispose();
        _stop = null;
    }

    private Notification CreateNotification()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            var channel = new NotificationChannel(ChannelId, "剪贴板同步", NotificationImportance.Low);
            (GetSystemService(NotificationService) as NotificationManager)?.CreateNotificationChannel(channel);
        }
        var launch = new Intent(this, typeof(MainActivity));
        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(23)) flags |= PendingIntentFlags.Immutable;
        var pending = PendingIntent.GetActivity(this, 0, launch, flags);
        var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
        return builder.SetContentTitle("跨端传输")
            .SetContentText("正在接收跨设备剪贴板")
            .SetSmallIcon(global::Android.Resource.Drawable.StatNotifySync)
            .SetContentIntent(pending)
            .SetOngoing(true)
            .Build();
    }

    private async Task WatchAsync(RelayClient client, CancellationToken cancellationToken)
    {
        await client.WatchAsync(async () =>
        {
            var latest = (await client.GetItemsAsync(cancellationToken)).FirstOrDefault(item => item.Kind == "text");
            cancellationToken.ThrowIfCancellationRequested();
            if (latest is null || latest.Id == _latestId) return;
            _latestId = latest.Id;
            if (latest.Sender != _deviceId && latest.Text is not null && !MobileSyncHub.IsAppForeground)
            {
                _lastWrittenText = latest.Text;
                MobileSyncHub.LastRemoteText = latest.Text;
                if (_clipboard is not null) _clipboard.PrimaryClip = ClipData.NewPlainText("跨端传输", latest.Text);
            }
            if (MobileSyncHub.IsAppForeground) MobileSyncHub.NotifyRemoteChanged();
        }, cancellationToken);
    }

    private async void OnLocalClipboardChanged()
    {
        if (MobileSyncHub.IsAppForeground || _client is null || _clipboard?.PrimaryClip?.ItemCount is not > 0) return;
        var text = _clipboard.PrimaryClip.GetItemAt(0)?.CoerceToText(this)?.ToString();
        if (string.IsNullOrEmpty(text) || text == _lastWrittenText || text == _lastSentText) return;
        _lastSentText = text;
        try { await _client.SendTextAsync(text, _stop?.Token ?? CancellationToken.None); }
        catch (Exception) { _lastSentText = null; }
    }

    private sealed class ClipboardListener(ClipboardSyncService service) : Java.Lang.Object,
        global::Android.Content.ClipboardManager.IOnPrimaryClipChangedListener
    {
        public void OnPrimaryClipChanged() => service.OnLocalClipboardChanged();
    }
}
