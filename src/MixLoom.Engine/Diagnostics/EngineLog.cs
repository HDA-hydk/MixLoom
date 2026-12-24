using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MixLoom.Engine.Diagnostics;

public sealed record LogEntry(DateTimeOffset Time, string Level, string Area, string Message);

/// <summary>
/// JSONL 日志 + 内存环形缓存。旧版最大的问题是出故障后没有任何可复盘的证据，
/// 这里写盘与内存保底必须同时存在：盘上用来跨进程复盘，内存用来给诊断页立即展示。
/// </summary>
public sealed class EngineLog : IDisposable
{
    private const int MaxRecentEntries = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _gate = new();
    private readonly Queue<LogEntry> _recent = new(MaxRecentEntries);
    private StreamWriter? _writer;
    private int _writeFailures;

    public EngineLog(string? filePath = null)
    {
        FilePath = filePath;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // FileShare.ReadWrite：允许多个进程（Host / Cli）同时写同一天的日志文件。
            var stream = new FileStream(
                filePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite);
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex)
        {
            _writer = null;
            _writeFailures = 1;
            Info("log", $"日志文件不可写，仅保留内存日志：{ex.Message}");
        }
    }

    public string? FilePath { get; }

    public void Info(string area, string message) => Write("info", area, message);

    public void Warn(string area, string message) => Write("warn", area, message);

    public void Error(string area, string message, Exception? exception = null) =>
        Write("error", area, exception is null ? message : $"{message}：{exception.GetType().Name}: {exception.Message}");

    public IReadOnlyList<LogEntry> Recent(int take = 200)
    {
        lock (_gate)
        {
            if (take >= _recent.Count)
            {
                return _recent.ToArray();
            }

            return _recent.Skip(_recent.Count - take).ToArray();
        }
    }

    private void Write(string level, string area, string message)
    {
        var entry = new LogEntry(DateTimeOffset.Now, level, area, message);
        lock (_gate)
        {
            _recent.Enqueue(entry);
            while (_recent.Count > MaxRecentEntries)
            {
                _recent.Dequeue();
            }

            if (_writer is null || _writeFailures > 5)
            {
                return;
            }

            try
            {
                _writer.WriteLine(JsonSerializer.Serialize(new
                {
                    ts = entry.Time.ToString("O"),
                    level,
                    area,
                    message
                }, JsonOptions));
            }
            catch
            {
                // 磁盘故障不应该让整条命令链变成异常。
                _writeFailures++;
                if (_writeFailures > 5)
                {
                    _writer.Dispose();
                    _writer = null;
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
