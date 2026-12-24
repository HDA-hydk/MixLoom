namespace MixLoom.Host.Hosting;

internal static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MixLoom.Next");

    /// <summary>前端静态资源目录（随生成输出一起复制）。</summary>
    public static string WebRoot { get; } = Path.Combine(AppContext.BaseDirectory, "web");

    public static string WebViewData { get; } = Path.Combine(Root, "webview");

    /// <summary>路由图配置（输入 / 输出 / 连接）。</summary>
    public static string GraphConfigFile { get; } = Path.Combine(Root, "graph.json");

    /// <summary>应用改道的恢复记录，必须先于改道写入。</summary>
    public static string RecoveryFile { get; } = Path.Combine(Root, "recovery.json");

    public static string LogFile(string prefix) =>
        Path.Combine(Root, "logs", $"{prefix}-{DateTime.Now:yyyyMMdd}.jsonl");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Path.Combine(Root, "logs"));
    }
}
