using System.Runtime.InteropServices;

namespace WireNordAutomation.Native;

internal sealed class NativeTrayIcon : NativeWindow, IDisposable
{
    private const int WmApp = 0x8000;
    private const int TrayCallbackMessage = WmApp + 1;
    private const int WmContextMenu = 0x007B;
    private const int WmNull = 0x0000;
    private const int WmDestroy = 0x0002;
    private const int NifMessage = 0x00000001;
    private const int NifIcon = 0x00000002;
    private const int NifTip = 0x00000004;
    private const int NifGuid = 0x00000020;
    private const int NifShowTip = 0x00000080;
    private const int NimAdd = 0x00000000;
    private const int NimModify = 0x00000001;
    private const int NimDelete = 0x00000002;
    private const int NimSetVersion = 0x00000004;
    private const int NotifyIconVersion4 = 4;
    private const int NifInfo = 0x00000010;
    private const int NinSelect = 0x0400;
    private const int NinKeySelect = 0x0401;
    private readonly int _taskbarCreatedMessage;
    private readonly Guid _guid;
    private readonly Icon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly Action _showMainWindow;
    private readonly Action<string>? _log;
    private string _toolTip;

    public NativeTrayIcon(Guid guid, Icon icon, string toolTip, ContextMenuStrip menu, Action showMainWindow, Action<string>? log = null)
    {
        _guid = guid;
        _icon = icon;
        _toolTip = NormalizeToolTip(toolTip);
        _menu = menu;
        _showMainWindow = showMainWindow;
        _log = log;
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

        CreateHandle(new CreateParams());
        AddIcon();
    }

    public void UpdateToolTip(string toolTip)
    {
        _toolTip = NormalizeToolTip(toolTip);
        var data = CreateData(NifTip | NifGuid | NifShowTip);
        var updated = Shell_NotifyIcon(NimModify, ref data);
        _log?.Invoke($"Tray tooltip update. Success={updated}, Text={_toolTip}");
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == _taskbarCreatedMessage)
        {
            AddIcon();
            return;
        }

        if (m.Msg == TrayCallbackMessage)
        {
            var message = unchecked((int)m.LParam.ToInt64() & 0xFFFF);
            if (message == WmContextMenu)
            {
                ShowMenu();
                return;
            }

            if (message == NinSelect || message == NinKeySelect || message == 0x0203)
            {
                _showMainWindow();
                return;
            }
        }

        if (m.Msg == WmDestroy)
        {
            RemoveIcon();
        }

        base.WndProc(ref m);
    }

    public void Dispose()
    {
        RemoveIcon();
        DestroyHandle();
        GC.SuppressFinalize(this);
    }

    private void AddIcon()
    {
        var data = CreateData(NifMessage | NifIcon | NifTip | NifGuid | NifShowTip);
        var added = Shell_NotifyIcon(NimAdd, ref data);
        data.VersionOrTimeout = NotifyIconVersion4;
        var versionSet = Shell_NotifyIcon(NimSetVersion, ref data);
        _log?.Invoke($"Tray icon add. Added={added}, VersionSet={versionSet}, Tooltip={_toolTip}");
    }

    private void RemoveIcon()
    {
        if (Handle == IntPtr.Zero)
        {
            return;
        }

        var data = CreateData(NifGuid);
        Shell_NotifyIcon(NimDelete, ref data);
    }

    private void ShowMenu()
    {
        SetForegroundWindow(Handle);
        _menu.Show(Control.MousePosition);
        PostMessage(Handle, WmNull, IntPtr.Zero, IntPtr.Zero);
    }

    private NotifyIconData CreateData(int flags)
    {
        return new NotifyIconData
        {
            Size = Marshal.SizeOf<NotifyIconData>(),
            WindowHandle = Handle,
            Flags = flags,
            CallbackMessage = TrayCallbackMessage,
            IconHandle = _icon.Handle,
            GuidItem = _guid,
            Tip = _toolTip
        };
    }

    private static string NormalizeToolTip(string toolTip)
    {
        if (string.IsNullOrWhiteSpace(toolTip))
        {
            return "WireNordAutomation";
        }

        var normalized = toolTip.Replace(Environment.NewLine, " ", StringComparison.Ordinal).Trim();
        return normalized.Length <= 127 ? normalized : normalized[..127];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public IntPtr WindowHandle;
        public uint Id;
        public int Flags;
        public int CallbackMessage;
        public IntPtr IconHandle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
        public int State;
        public int StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Info;
        public uint VersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string InfoTitle;
        public int InfoFlags;
        public Guid GuidItem;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
}
