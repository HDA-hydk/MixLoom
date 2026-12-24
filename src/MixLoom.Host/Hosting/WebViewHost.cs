using System.Drawing;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using MixLoom.Engine.Diagnostics;
using MixLoom.Host.Contracts;

namespace MixLoom.Host.Hosting;

/// <summary>
/// WebView2 宿主：把页面挂在自建 HWND 上，通过虚拟域名 app.local 加载本地资源，
/// 避免 file:// 的跨域与 localStorage 限制。
/// </summary>
internal sealed class WebViewHost : IDisposable
{
    private const string VirtualHost = "app.local";
    private const uint MbIconError = 0x00000010;

    private readonly IntPtr _window;
    private readonly EngineLog _log;
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _core;
    private bool _disposed;

    public WebViewHost(IntPtr window, EngineLog log)
    {
        _window = window;
        _log = log;
    }

    public event Action<string>? MessageReceived;

    public event Action? Ready;

    public bool IsReady => _core is not null;

    /// <summary>页面尚未绘制时露出的底色，跟随界面主题，避免浅色模式下闪一下深色。</summary>
    public void SetBackground(bool dark)
    {
        var controller = _controller;
        if (controller is null)
        {
            return;
        }

        controller.DefaultBackgroundColor = dark
            ? Color.FromArgb(0xFF, 0x0F, 0x12, 0x16)
            : Color.FromArgb(0xFF, 0xF4, 0xF6, 0xF9);
    }

    public async Task InitializeAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewData);
            var controller = await environment.CreateCoreWebView2ControllerAsync(_window);
            if (_disposed)
            {
                controller.Close();
                return;
            }

            controller.DefaultBackgroundColor = Color.FromArgb(0xFF, 0x0F, 0x12, 0x16);
            _controller = controller;
            UpdateBounds();

            var core = controller.CoreWebView2;
            _core = core;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = IsDebugBuild();
            core.Settings.IsWebMessageEnabled = true;

            core.SetVirtualHostNameToFolderMapping(
                VirtualHost,
                AppPaths.WebRoot,
                CoreWebView2HostResourceAccessKind.DenyCors);

            // 虚拟主机映射的资源会被 WebView2 缓存：更新程序后页面还是旧的 JS/CSS。
            // 本地资源没有缓存收益，每次启动清掉磁盘缓存，保证加载到的就是随程序发布的文件。
            await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
            _log.Info("webview", "页面缓存已清理");
            if (_disposed)
            {
                return;
            }

            core.WebMessageReceived += OnWebMessage;
            core.NavigationCompleted += OnNavigationCompleted;
            core.Navigate($"https://{VirtualHost}/index.html");
            _log.Info("webview", $"已挂载 {VirtualHost}，资源目录 {AppPaths.WebRoot}");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            _log.Error("webview", "本机没有 WebView2 运行时");
            NativeMethods.MessageBox(
                _window,
                "本机缺少 WebView2 运行时，界面无法启动。\n请安装 Microsoft Edge WebView2 Runtime 后重试。",
                "MixLoom",
                MbIconError);
        }
        catch (Exception ex)
        {
            _log.Error("webview", "WebView2 初始化失败", ex);
        }
    }

    public void UpdateBounds()
    {
        var controller = _controller;
        if (controller is null || _disposed)
        {
            return;
        }

        if (!NativeMethods.GetClientRect(_window, out var rect))
        {
            return;
        }

        controller.Bounds = new Rectangle(0, 0, Math.Max(rect.Width, 0), Math.Max(rect.Height, 0));
    }

    public void Focus() => _controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);

    public void PostJson(object payload)
    {
        var core = _core;
        if (core is null || _disposed)
        {
            return;
        }

        try
        {
            core.PostWebMessageAsJson(JsonSerializer.Serialize(payload, HostJson.Options));
        }
        catch (Exception ex)
        {
            _log.Error("webview", "推送消息失败", ex);
        }
    }

    public void OpenDevTools() => _core?.OpenDevToolsWindow();

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
        {
            _log.Error("webview", $"页面加载失败：{e.WebErrorStatus}");
            return;
        }

        _log.Info("webview", "页面已加载");
        Ready?.Invoke();
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            MessageReceived?.Invoke(e.WebMessageAsJson);
        }
        catch (Exception ex)
        {
            _log.Error("webview", "处理页面消息失败", ex);
        }
    }

    private static bool IsDebugBuild()
    {
#if DEBUG
        return true;
#else
        return false;
#endif
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_core is not null)
        {
            _core.WebMessageReceived -= OnWebMessage;
            _core.NavigationCompleted -= OnNavigationCompleted;
            _core = null;
        }

        _controller?.Close();
        _controller = null;
    }
}
