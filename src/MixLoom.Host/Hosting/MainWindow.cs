using System.ComponentModel;
using System.Runtime.InteropServices;
using MixLoom.Engine;
using MixLoom.Engine.Contracts;
using MixLoom.Engine.Diagnostics;
using MixLoom.Host.Contracts;

namespace MixLoom.Host.Hosting;

/// <summary>
/// 主窗口：自建 HWND + 消息循环 + WebView2。关闭窗口只隐藏到托盘，
/// 音频与接管保持运行；真正退出走托盘菜单。
/// </summary>
internal sealed class MainWindow : IDisposable
{
    public const uint ShowMessage = NativeMethods.WmApp + 4;

    private const uint InitWebViewMessage = NativeMethods.WmApp + 2;
    private const string ClassName = "MixLoomMainWindow";
    private const int TrayShowCommand = 1;
    private const int TrayExitCommand = 2;
    private const int IdcArrow = 32512;
    private const int DefaultWidth = 1320;
    private const int DefaultHeight = 860;
    private const int MeterIntervalMilliseconds = 100;

    private readonly EngineLog _log;
    private readonly IAudioEngine _engine;
    private readonly MessageLoopSynchronizationContext _sync;

    // 委托必须由字段持有，否则 GC 回收后窗口过程变成野指针。
    private readonly NativeMethods.WndProcDelegate _windowProc;
    private readonly Action<string> _webMessageHandler;

    private IntPtr _window;
    private WebViewHost? _web;
    private HostMessages? _messages;
    private TrayIcon? _tray;
    private System.Threading.Timer? _meterTimer;
    private volatile bool _metersEnabled;
    private int _meterTick;
    private int _idleMeterTicks;
    private NativeMethods.Rect _normalRect;
    private bool _cleaned;
    private bool _disposed;

    public MainWindow(MessageLoopSynchronizationContext sync, EngineLog log, IAudioEngine engine)
    {
        _sync = sync;
        _log = log;
        _engine = engine;
        _windowProc = WindowProc;

        var instance = NativeMethods.GetModuleHandle(null);
        var windowClass = new NativeMethods.WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WndClassEx>(),
            style = NativeMethods.CsHRedraw | NativeMethods.CsVRedraw,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_windowProc),
            hInstance = instance,
            hIcon = NativeMethods.AppIcon,
            hIconSm = NativeMethods.AppIconSmall,
            hCursor = NativeMethods.LoadCursor(IntPtr.Zero, new IntPtr(IdcArrow)),
            lpszClassName = ClassName
        };

        if (NativeMethods.RegisterClassEx(ref windowClass) == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "注册窗口类失败");
        }

        const int width = DefaultWidth;
        const int height = DefaultHeight;
        var x = Math.Max(0, (NativeMethods.GetSystemMetrics(NativeMethods.SmCxScreen) - width) / 2);
        var y = Math.Max(0, (NativeMethods.GetSystemMetrics(NativeMethods.SmCyScreen) - height) / 2);
        _normalRect = new NativeMethods.Rect { Left = x, Top = y, Right = x + width, Bottom = y + height };

        _window = NativeMethods.CreateWindowEx(
            0,
            ClassName,
            "MixLoom",
            NativeMethods.WsOverlappedWindow,
            x,
            y,
            width,
            height,
            IntPtr.Zero,
            IntPtr.Zero,
            instance,
            IntPtr.Zero);

        if (_window == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "创建窗口失败");
        }

        _sync.TargetWindow = _window;

        _web = new WebViewHost(_window, _log);
        _messages = new HostMessages(_engine, _log, _web);
        _messages.ThemeChanged = ApplyTheme;
        _webMessageHandler = _messages.HandleMessage;
        _web.MessageReceived += _webMessageHandler;
        _web.Ready += OnWebReady;
        _engine.Event += OnEngineEvent;
        _tray = new TrayIcon(_window, "MixLoom");

        _log.Info("host", "主窗口已创建");
    }

    public IntPtr Handle => _window;

    /// <summary>界面切换深浅色时，把系统标题栏一起换掉。</summary>
    private void ApplyTheme(bool dark)
    {
        if (_window != IntPtr.Zero)
        {
            NativeMethods.SetTitleBarDarkMode(_window, dark);
        }

        _web?.SetBackground(dark);
    }

    public void Run()
    {
        // 必须用 SW_SHOWNORMAL：SW_SHOW 会沿用启动方给的显示方式，
        // 从「最小化」方式启动时窗口会停在 -32000 坐标上，看起来像没窗口。
        NativeMethods.ShowWindow(_window, NativeMethods.SwShowNormal);
        NativeMethods.SetForegroundWindow(_window);
        NativeMethods.PostMessage(_window, InitWebViewMessage, IntPtr.Zero, IntPtr.Zero);

        while (NativeMethods.GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref message);
            NativeMethods.DispatchMessage(ref message);
        }
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeMethods.WmSize:
                RememberNormalRect();
                _web?.UpdateBounds();
                // 最小化时界面不可见，停掉电平推送，别让空载还按 16Hz 跑 JS。
                SetMetersRunning(wParam.ToInt64() != 1);
                return IntPtr.Zero;

            case NativeMethods.WmDpiChanged:
                _web?.UpdateBounds();
                return IntPtr.Zero;

            case InitWebViewMessage:
                _ = _web?.InitializeAsync();
                return IntPtr.Zero;

            case MessageLoopSynchronizationContext.DrainMessage:
                _sync.Drain();
                return IntPtr.Zero;

            case TrayIcon.CallbackMessage:
                HandleTrayEvent(lParam);
                return IntPtr.Zero;

            case ShowMessage:
                Reveal();
                return IntPtr.Zero;

            case NativeMethods.WmClose:
                HideToTray();
                return IntPtr.Zero;

            case NativeMethods.WmDestroy:
                Cleanup();
                NativeMethods.PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void OnWebReady()
    {
        _messages?.PushReady();
        _messages?.PushStatus("info", "界面已就绪");

        // 电平推送约 10Hz：与命令频率无关，拖动推子时不会额外加推。
        // 读取在后台线程完成，推送回到 UI 线程再碰 WebView2。
        _meterTimer ??= new System.Threading.Timer(_ => PumpMeters(), null, Timeout.Infinite, Timeout.Infinite);
        SetMetersRunning(true);
    }

    /// <summary>窗口不可见时彻底停表：空载在托盘里不该为没人看的东西每秒跑十几次 JS。</summary>
    private void SetMetersRunning(bool running)
    {
        _metersEnabled = running;
        _meterTimer?.Change(
            running ? MeterIntervalMilliseconds : Timeout.Infinite,
            running ? MeterIntervalMilliseconds : Timeout.Infinite);
    }

    private void PumpMeters()
    {
        if (!_metersEnabled)
        {
            return;
        }

        var messages = _messages;
        if (messages is null)
        {
            return;
        }

        MeterSample sample;
        try
        {
            sample = _engine.CaptureMeters();
        }
        catch
        {
            // 采集失败不应该把定时器打死，下一拍再试。
            return;
        }

        // 空载降频：电平全是 0 时 2 秒后降到约 4Hz，界面仍会刷新，但不再每拍跑 JS。
        var active = HasSignal(sample);
        if (active)
        {
            _idleMeterTicks = 0;
        }
        else
        {
            _idleMeterTicks++;
        }

        var pushMeters = active || _idleMeterTicks <= 8 || ++_meterTick % 4 == 0;
        if (pushMeters)
        {
            _sync.Post(state =>
            {
                if (_metersEnabled)
                {
                    messages.PushMeters((MeterSample)state!);
                }
            }, sample);
        }
    }

    /// <summary>电平表里有没有真的在动的东西；全为 0 就走空载降频。</summary>
    private static bool HasSignal(MeterSample sample)
    {
        const float threshold = 0.004f;
        foreach (var level in sample.Inputs)
        {
            if (level.Level > threshold)
            {
                return true;
            }
        }

        foreach (var level in sample.Outputs)
        {
            if (level.Level > threshold)
            {
                return true;
            }
        }

        foreach (var level in sample.Connections)
        {
            if (level.Level > threshold)
            {
                return true;
            }
        }

        return false;
    }

    private void OnEngineEvent(object? sender, EngineEvent engineEvent)    {
        // 引擎事件来自命令线程，必须回到 UI 线程再碰 WebView2。
        _sync.Post(_ =>
        {
            // 拓扑事件只用来刷新快照，debug 级别不再占用状态栏。
            if (!string.Equals(engineEvent.Level, "debug", StringComparison.Ordinal))
            {
                _messages?.PushStatus(engineEvent.Level, engineEvent.Message);
            }

            if (string.Equals(engineEvent.Type, "topology", StringComparison.Ordinal))
            {
                _messages?.PushTopology(_engine.Snapshot);
            }
        }, null);
    }

    private void HandleTrayEvent(IntPtr lParam)
    {
        var trayEvent = (uint)(lParam.ToInt64() & 0xFFFF);
        if (trayEvent == NativeMethods.WmLButtonDblClk)
        {
            Reveal();
        }
        else if (trayEvent == NativeMethods.WmRButtonUp)
        {
            ShowTrayMenu();
        }
    }

    private void ShowTrayMenu()
    {
        if (!NativeMethods.GetCursorPos(out var point))
        {
            return;
        }

        var menu = NativeMethods.CreatePopupMenu();
        NativeMethods.AppendMenu(menu, NativeMethods.MfString, new IntPtr(TrayShowCommand), "显示主窗口");
        NativeMethods.AppendMenu(menu, NativeMethods.MfSeparator, IntPtr.Zero, string.Empty);
        NativeMethods.AppendMenu(menu, NativeMethods.MfString, new IntPtr(TrayExitCommand), "退出");

        // 不先置前，点菜单外部不会自动收起。
        NativeMethods.SetForegroundWindow(_window);
        var command = NativeMethods.TrackPopupMenu(
            menu,
            NativeMethods.TpmReturnCmd | NativeMethods.TpmNonotify,
            point.X,
            point.Y,
            0,
            _window,
            IntPtr.Zero);
        NativeMethods.DestroyMenu(menu);

        if (command == TrayShowCommand)
        {
            Reveal();
        }
        else if (command == TrayExitCommand)
        {
            NativeMethods.DestroyWindow(_window);
        }
    }

    private void Reveal()
    {
        // 隐藏前如果是最小化状态，SW_SHOWNORMAL 会把窗口显示在 -32000 的最小化坐标上。
        if (NativeMethods.IsIconic(_window))
        {
            NativeMethods.ShowWindow(_window, NativeMethods.SwRestore);
        }
        else
        {
            NativeMethods.ShowWindow(_window, NativeMethods.SwShowNormal);
        }

        EnsureOnScreen();
        NativeMethods.SetForegroundWindow(_window);
        SetMetersRunning(true);
        _web?.Focus();
    }

    private void HideToTray()
    {
        // 先还原再隐藏，否则下次显示会停在最小化坐标上（任务栏预览只剩标题栏按钮条）。
        if (NativeMethods.IsIconic(_window))
        {
            NativeMethods.ShowWindow(_window, NativeMethods.SwRestore);
        }

        RememberNormalRect();
        NativeMethods.ShowWindow(_window, NativeMethods.SwHide);
        SetMetersRunning(false);
        _log.Info("host", "窗口已隐藏到托盘");
    }

    /// <summary>记住正常状态下的窗口矩形，供从托盘恢复时兜底使用。</summary>
    private void RememberNormalRect()
    {
        if (NativeMethods.IsIconic(_window))
        {
            return;
        }

        if (!NativeMethods.GetWindowRect(_window, out var rect))
        {
            return;
        }

        if (rect.Width < 320 || rect.Height < 240 || rect.Left <= -30000 || rect.Top <= -30000)
        {
            return;
        }

        _normalRect = rect;
    }

    /// <summary>窗口落在屏幕外或尺寸退化成最小化坐标时，拉回正常矩形。</summary>
    private void EnsureOnScreen()
    {
        if (!NativeMethods.GetWindowRect(_window, out var rect))
        {
            return;
        }

        var broken = rect.Width < 320 || rect.Height < 240
            || rect.Left <= -30000 || rect.Top <= -30000
            || rect.Right <= 0 || rect.Bottom <= 0;

        if (!broken)
        {
            return;
        }

        var target = _normalRect;
        if (target.Width < 320 || target.Height < 240 || target.Left <= -30000 || target.Top <= -30000)
        {
            var x = Math.Max(0, (NativeMethods.GetSystemMetrics(NativeMethods.SmCxScreen) - DefaultWidth) / 2);
            var y = Math.Max(0, (NativeMethods.GetSystemMetrics(NativeMethods.SmCyScreen) - DefaultHeight) / 2);
            target = new NativeMethods.Rect { Left = x, Top = y, Right = x + DefaultWidth, Bottom = y + DefaultHeight };
        }

        NativeMethods.SetWindowPos(
            _window,
            IntPtr.Zero,
            target.Left,
            target.Top,
            target.Width,
            target.Height,
            NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
    }

    private void Cleanup()
    {
        if (_cleaned)
        {
            return;
        }

        _cleaned = true;
        _metersEnabled = false;
        _meterTimer?.Dispose();
        _meterTimer = null;
        _engine.Event -= OnEngineEvent;
        if (_web is not null)
        {
            _web.MessageReceived -= _webMessageHandler;
            _web.Ready -= OnWebReady;
            _web.Dispose();
            _web = null;
        }

        _tray?.Dispose();
        _tray = null;
        _log.Info("host", "窗口已销毁");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Cleanup();
        if (_window != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_window);
            _window = IntPtr.Zero;
        }
    }
}
