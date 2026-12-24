using MixLoom.Engine;
using MixLoom.Engine.Diagnostics;
using MixLoom.Host.Hosting;

namespace MixLoom.Host;

internal static class Program
{
    private const string SingleInstanceName = "MixLoom.Next.Host";
    private const uint MbIconError = 0x00000010;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            // WinExe 没有控制台，启动阶段崩溃必须留下证据。
            WriteStartupFailure(ex);
            NativeMethods.MessageBox(
                IntPtr.Zero,
                $"MixLoom 启动失败：{ex.Message}\n详情见 {Path.Combine(AppPaths.Root, "startup-error.log")}",
                "MixLoom",
                MbIconError);
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        // 必须在创建任何窗口前设置，否则 DPI 缩放会一启动就错。
        NativeMethods.SetProcessDpiAwarenessContext(new IntPtr(-4));
        AppPaths.EnsureDirectories();

        using var log = new EngineLog(AppPaths.LogFile("host"));
        log.Info("host", $"启动，参数 {string.Join(' ', args)}");

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            log.Error("host", "未处理异常", e.ExceptionObject as Exception);
            NativeMethods.MessageBox(
                IntPtr.Zero,
                $"发生未处理的错误，详情见日志：\n{AppPaths.LogFile("host")}",
                "MixLoom",
                MbIconError);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.Error("host", "未观察的任务异常", e.Exception);
            e.SetObserved();
        };

        var handleHolder = new WindowHandleHolder();
        using var singleInstance = SingleInstance.Acquire(SingleInstanceName, () =>
        {
            var handle = handleHolder.Handle;
            if (handle != IntPtr.Zero)
            {
                NativeMethods.PostMessage(handle, MainWindow.ShowMessage, IntPtr.Zero, IntPtr.Zero);
            }
        });

        if (singleInstance is null)
        {
            log.Info("host", "已有实例在运行，已转发唤醒请求");
            return 0;
        }

        var engine = new EngineHost(log, AppPaths.GraphConfigFile);
        var sync = new MessageLoopSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(sync);

        using (var window = new MainWindow(sync, log, engine))
        {
            handleHolder.Handle = window.Handle;
            window.Run();
        }

        engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        log.Info("host", "已退出");
        return 0;
    }

    private static void WriteStartupFailure(Exception exception)
    {
        try
        {
            AppPaths.EnsureDirectories();
            File.AppendAllText(
                Path.Combine(AppPaths.Root, "startup-error.log"),
                $"[{DateTimeOffset.Now:O}] {exception}{Environment.NewLine}");
        }
        catch
        {
            // 记录失败时不再抛，避免掩盖原始异常。
        }
    }

    private sealed class WindowHandleHolder
    {
        public IntPtr Handle;
    }
}
