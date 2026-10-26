using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TransferAssistant;

namespace TransferAssistant.Desktop;

internal static class ClipboardWatcher
{
    public static void Start()
    {
        if (OperatingSystem.IsWindows()) WindowsClipboardWatcher.Start();
        else if (OperatingSystem.IsLinux()) X11ClipboardWatcher.Start();
    }
}

internal static class WindowsClipboardWatcher
{
    private const uint ClipboardUpdate = 0x031D;
    private static WndProc? _callback;

    [SupportedOSPlatform("windows")]
    public static void Start()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "Clipboard notifications" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static void Run()
    {
        _callback = ProcessMessage;
        var windowClass = new WndClass { WndProc = Marshal.GetFunctionPointerForDelegate(_callback), ClassName = "TransferAssistantClipboard" };
        if (RegisterClass(ref windowClass) == 0) return;
        var window = CreateWindowEx(0, windowClass.ClassName, "", 0, 0, 0, 0, 0,
            new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero || !AddClipboardFormatListener(window)) return;
        try
        {
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        finally { RemoveClipboardFormatListener(window); DestroyWindow(window); }
    }

    private static IntPtr ProcessMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == ClipboardUpdate) ClipboardChangeHub.NotifyChanged();
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint Style;
        public IntPtr WndProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Hwnd;
        public uint Value;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WndClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
}

internal static class X11ClipboardWatcher
{
    public static void Start() => new Thread(Run) { IsBackground = true, Name = "X11 clipboard notifications" }.Start();

    private static void Run()
    {
        try
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return;
            try
            {
                if (!XFixesQueryExtension(display, out var eventBase, out _)) return;
                var window = XDefaultRootWindow(display);
                var clipboard = XInternAtom(display, "CLIPBOARD", false);
                XFixesSelectSelectionInput(display, window, clipboard, 1);
                XFlush(display);
                var eventData = Marshal.AllocHGlobal(192);
                try
                {
                    while (true)
                    {
                        XNextEvent(display, eventData);
                        if (Marshal.ReadInt32(eventData) == eventBase)
                            ClipboardChangeHub.NotifyChanged();
                    }
                }
                finally { Marshal.FreeHGlobal(eventData); }
            }
            finally { XCloseDisplay(display); }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")] private static extern IntPtr XInternAtom(IntPtr display, string atom, bool onlyIfExists);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(IntPtr display, IntPtr eventData);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr display);
    [DllImport("libXfixes.so.3")] private static extern bool XFixesQueryExtension(IntPtr display, out int eventBase, out int errorBase);
    [DllImport("libXfixes.so.3")] private static extern void XFixesSelectSelectionInput(IntPtr display, IntPtr window, IntPtr selection, long eventMask);
}
