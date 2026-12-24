namespace MixLoom.Host.Hosting;

/// <summary>托盘图标：关闭窗口后音频继续运行，从托盘恢复。</summary>
internal sealed class TrayIcon : IDisposable
{
    public const uint CallbackMessage = NativeMethods.WmApp + 1;

    private readonly IntPtr _window;
    private NativeMethods.NotifyIconData _data;
    private bool _added;

    public TrayIcon(IntPtr window, string tooltip)
    {
        _window = window;
        _data = new NativeMethods.NotifyIconData
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.NotifyIconData>(),
            hWnd = window,
            uID = 1,
            uFlags = NativeMethods.NifMessage | NativeMethods.NifIcon | NativeMethods.NifTip,
            uCallbackMessage = CallbackMessage,
            hIcon = NativeMethods.AppIconSmall,
            szTip = tooltip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };

        _added = NativeMethods.Shell_NotifyIcon(NativeMethods.NimAdd, ref _data);
    }

    public bool IsVisible => _added;

    public void Dispose()
    {
        if (!_added)
        {
            return;
        }

        NativeMethods.Shell_NotifyIcon(NativeMethods.NimDelete, ref _data);
        _added = false;
    }
}
