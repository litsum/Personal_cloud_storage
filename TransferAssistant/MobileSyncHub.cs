namespace TransferAssistant;

public sealed record MobileSyncSession(string ServerUrl, string Key, string DeviceId, string? CertificateSha256, Guid? LatestClipboardId);

public static class MobileSyncHub
{
    public static bool IsAppForeground { get; set; }
    public static string? LastRemoteText { get; set; }
    public static Action<MobileSyncSession>? StartSession { get; set; }
    public static Action? StopSession { get; set; }
    public static event Action? RemoteChanged;
    public static event Action? Foregrounded;

    public static void NotifyRemoteChanged() => RemoteChanged?.Invoke();
    public static void NotifyForegrounded() => Foregrounded?.Invoke();
}
