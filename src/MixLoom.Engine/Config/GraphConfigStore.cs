using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MixLoom.Engine.Diagnostics;

namespace MixLoom.Engine.Config;

/// <summary>
/// 配置读写。写入一律防抖（300ms）+ 临时文件原子替换，
/// 序列化在命令线程完成，落盘在定时器线程完成，避免命令线程等磁盘。
/// </summary>
public sealed class GraphConfigStore : IDisposable
{
    private const int DebounceMilliseconds = 300;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _path;
    private readonly EngineLog _log;
    private readonly object _gate = new();
    private readonly Timer _timer;

    private string? _pendingJson;
    private int _disposed;

    public GraphConfigStore(string path, EngineLog log)
    {
        _path = path;
        _log = log;
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public string FilePath => _path;

    public GraphConfig Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new GraphConfig();
            }

            var json = File.ReadAllText(_path, Encoding.UTF8);
            // 反序列化按属性名匹配，未映射的成员（例如已移除的 bridges 段）默认跳过；
            // 保存时是整份重写，因此旧字段下次落盘就被丢弃。
            var config = JsonSerializer.Deserialize<GraphConfig>(json, Options);
            if (config is null)
            {
                return new GraphConfig();
            }

            Normalize(config);
            _log.Info("config", $"已载入配置：输入 {config.Inputs.Count}，输出 {config.Outputs.Count}，连接 {config.Connections.Count}");
            return config;
        }
        catch (Exception ex)
        {
            _log.Error("config", "配置读取失败，按空配置启动", ex);
            TryBackupBroken();
            return new GraphConfig();
        }
    }

    /// <summary>请求保存。命令线程调用，序列化在这里同步完成，保证快照一致。</summary>
    public void Save(GraphConfig config)
    {
        string json;
        try
        {
            json = JsonSerializer.Serialize(config, Options);
        }
        catch (Exception ex)
        {
            _log.Error("config", "配置序列化失败", ex);
            return;
        }

        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _pendingJson = json;
            _timer.Change(DebounceMilliseconds, Timeout.Infinite);
        }
    }

    /// <summary>立即写入待保存内容。退出前调用，防抖窗口内的改动不会丢。</summary>
    public void Flush()
    {
        string? json;
        lock (_gate)
        {
            json = _pendingJson;
            _pendingJson = null;
        }

        if (json is null)
        {
            return;
        }

        var temporary = _path + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(temporary, json, new UTF8Encoding(false));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.Error("config", "配置写入失败", ex);
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch
            {
                // 清理失败不影响主流程。
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _timer.Dispose();
        Flush();
    }

    private static void Normalize(GraphConfig config)
    {
        config.Settings ??= new SettingsConfig();
        config.Settings.DefaultOutputIds ??= new List<string>();
        config.Settings.DefaultOutputIds.RemoveAll(string.IsNullOrWhiteSpace);
        config.Inputs ??= new List<InputConfig>();
        config.Outputs ??= new List<OutputConfig>();
        config.Connections ??= new List<ConnectionConfig>();

        config.Inputs.RemoveAll(item => string.IsNullOrWhiteSpace(item.Id));
        config.Outputs.RemoveAll(item => string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.DeviceId));
        foreach (var input in config.Inputs)
        {
            input.Processors = NormalizeProcessors(input.Processors);
        }

        foreach (var output in config.Outputs)
        {
            output.Processors = NormalizeProcessors(output.Processors);
        }

        foreach (var connection in config.Connections)
        {
            connection.Processors = NormalizeProcessors(connection.Processors);
        }

        // 只保留两端都存在的连接，避免配置文件被手改后留下悬空引用。
        var inputs = config.Inputs.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var outputs = config.Outputs.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        config.Connections.RemoveAll(item =>
            !inputs.Contains(item.InputId) || !outputs.Contains(item.OutputId));
    }

    /// <summary>补齐处理链：丢弃没有类型的条目，补上 Id 与参数容器，避免手改配置留下半成品。</summary>
    private static List<ProcessorConfig> NormalizeProcessors(List<ProcessorConfig>? processors)
    {
        if (processors is null)
        {
            return new List<ProcessorConfig>();
        }

        processors.RemoveAll(item => item is null || string.IsNullOrWhiteSpace(item.Kind));
        foreach (var processor in processors)
        {
            if (string.IsNullOrWhiteSpace(processor.Id))
            {
                processor.Id = "pr-" + Guid.NewGuid().ToString("N")[..8];
            }

            processor.Params ??= new Dictionary<string, double>();
        }

        return processors;
    }

    private void TryBackupBroken()
    {
        try
        {
            var backup = _path + ".bad";
            File.Move(_path, backup, overwrite: true);
            _log.Warn("config", $"损坏的配置已备份到 {backup}");
        }
        catch
        {
            // 备份失败时保留原文件，下次启动再报错即可。
        }
    }
}
