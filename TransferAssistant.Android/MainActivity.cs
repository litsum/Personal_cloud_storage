using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Avalonia;
using Avalonia.Android;

namespace TransferAssistant.Android;

[Activity(
    Label = "TransferAssistant.Android",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity<App>
{
    private global::Android.Content.ClipboardManager? _clipboard;
    private global::Android.Content.ClipboardManager.IOnPrimaryClipChangedListener? _listener;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        var context = ApplicationContext ?? this;
        MobileSyncHub.StartSession = session =>
        {
            var intent = new Intent(context, typeof(ClipboardSyncService));
            intent.PutExtra(ClipboardSyncService.ServerUrlExtra, session.ServerUrl);
            intent.PutExtra(ClipboardSyncService.KeyExtra, session.Key);
            intent.PutExtra(ClipboardSyncService.DeviceIdExtra, session.DeviceId);
            intent.PutExtra(ClipboardSyncService.CertificateExtra, session.CertificateSha256);
            intent.PutExtra(ClipboardSyncService.LatestIdExtra, session.LatestClipboardId?.ToString());
            if (System.OperatingSystem.IsAndroidVersionAtLeast(26)) context.StartForegroundService(intent);
            else context.StartService(intent);
            if (System.OperatingSystem.IsAndroidVersionAtLeast(33) &&
                CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
                RequestPermissions([global::Android.Manifest.Permission.PostNotifications], 1001);
        };
        MobileSyncHub.StopSession = () => context.StopService(new Intent(context, typeof(ClipboardSyncService)));
        base.OnCreate(savedInstanceState);
    }

    protected override void OnResume()
    {
        base.OnResume();
        MobileSyncHub.IsAppForeground = true;
        _clipboard = GetSystemService(ClipboardService) as global::Android.Content.ClipboardManager;
        _listener = new ClipboardListener();
        _clipboard?.AddPrimaryClipChangedListener(_listener);
        MobileSyncHub.NotifyForegrounded();
    }

    protected override void OnPause()
    {
        MobileSyncHub.IsAppForeground = false;
        if (_listener is not null) _clipboard?.RemovePrimaryClipChangedListener(_listener);
        _listener = null;
        _clipboard = null;
        base.OnPause();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder);
    }

    private sealed class ClipboardListener : Java.Lang.Object, global::Android.Content.ClipboardManager.IOnPrimaryClipChangedListener
    {
        public void OnPrimaryClipChanged() => ClipboardChangeHub.NotifyChanged();
    }
}
