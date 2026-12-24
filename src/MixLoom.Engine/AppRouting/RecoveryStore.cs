using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MixLoom.Engine.Diagnostics;

namespace MixLoom.Engine.AppRouting;

/// <summary>
/// 应用改道的恢复记录。写入必须先于改道动作：宿主崩溃后下次启动仍能还原原输出。
/// </summary>
internal sealed class TakeoverRecovery
{
    public string RouteId { get; set; } = string.Empty;

    public int RootProcessId { get; set; }

    public string? RootProcessPath { get; set; }

    public string RelayDeviceId { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public List<ProcessRouteRecovery> Processes { get; set; } = new();
}

internal sealed class ProcessRouteRecovery
{
    public int ProcessId { get; set; }

    public string? ProcessPath { get; set; }

    public List<EndpointOverride> OriginalOverrides { get; set; } = new();
}

internal sealed class EndpointOverride
{
    /// <summary>AudioRole 的整数值，避免序列化时依赖枚举名。</summary>
    public int Role { get; set; }

    public string? DeviceId { get; set; }
}

/// <summary>recovery.json 的读写。改动立即落盘，不留防抖窗口。</summary>
internal sealed class RecoveryStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _path;
    private readonly EngineLog _log;
    private readonly object _gate = new();
    private List<TakeoverRecovery> _records = new();

    public RecoveryStore(string path, EngineLog log)
    {
        _path = path;
        _log = log;
        Load();
    }

    public string FilePath => _path;

    public IReadOnlyList<TakeoverRecovery> Records
    {
        get { lock (_gate) { return _records.Select(Clone).ToList(); } }
    }

    public void Upsert(TakeoverRecovery record)
    {
        lock (_gate)
        {
            _records.RemoveAll(item => item.RouteId == record.RouteId);
            _records.Add(Clone(record));
            SaveLocked();
        }
    }

    public void Remove(string routeId)
    {
        lock (_gate)
        {
            if (_records.RemoveAll(item => item.RouteId == routeId) > 0)
            {
                SaveLocked();
            }
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            var json = File.ReadAllText(_path, Encoding.UTF8);
            var records = JsonSerializer.Deserialize<List<TakeoverRecovery>>(json, Options);
            if (records is not null)
            {
                _records = records;
                _log.Info("recovery", $"待恢复记录 {_records.Count} 条");
            }
        }
        catch (Exception ex)
        {
            _log.Error("recovery", "恢复记录读取失败", ex);
            _records = new List<TakeoverRecovery>();
        }
    }

    private void SaveLocked()
    {
        var temporary = _path + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(temporary, JsonSerializer.Serialize(_records, Options), new UTF8Encoding(false));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.Error("recovery", "恢复记录写入失败", ex);
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch
            {
                // 清理临时文件失败不影响主流程。
            }
        }
    }

    private static TakeoverRecovery Clone(TakeoverRecovery source) => new()
    {
        RouteId = source.RouteId,
        RootProcessId = source.RootProcessId,
        RootProcessPath = source.RootProcessPath,
        RelayDeviceId = source.RelayDeviceId,
        CreatedAt = source.CreatedAt,
        Processes = source.Processes.Select(process => new ProcessRouteRecovery
        {
            ProcessId = process.ProcessId,
            ProcessPath = process.ProcessPath,
            OriginalOverrides = process.OriginalOverrides
                .Select(item => new EndpointOverride { Role = item.Role, DeviceId = item.DeviceId })
                .ToList()
        }).ToList()
    };
}
