namespace TransferAssistant;

public static class ClipboardChangeHub
{
    public static event Action? Changed;
    public static void NotifyChanged() => Changed?.Invoke();
}
