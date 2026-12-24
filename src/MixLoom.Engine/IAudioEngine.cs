using MixLoom.Engine.Contracts;

namespace MixLoom.Engine;

/// <summary>
/// 引擎对外唯一入口。所有方法都在内部串行命令线程上执行，返回的 Task 完成即代表拓扑已生效。
/// 界面层不得绕过这里直接碰设备。
/// </summary>
public interface IAudioEngine : IAsyncDisposable
{
    /// <summary>当前一致状态快照。读取无锁，可随时取。</summary>
    GraphSnapshot Snapshot { get; }

    /// <summary>实时电平采样，供宿主按约 8Hz 推送；读取不阻塞音频线程。</summary>
    MeterSample CaptureMeters();

    event EventHandler<EngineEvent>? Event;

    Task PingAsync();

    Task<DeviceDescriptor[]> ListDevicesAsync(AudioFlow flow);

    Task<AppSession[]> ListAppSessionsAsync();

    Task<GraphSnapshot> RefreshSnapshotAsync();

    /// <summary>重新枚举端点，刷新在线状态并产出版本号递增的快照。</summary>
    Task<GraphSnapshot> ScanAsync();

    Task<GraphSnapshot> AddInputAsync(InputKind kind, string? deviceId, string? processPath, string? relayDeviceId = null);

    /// <summary>
    /// 批量补齐输入；kind 为 null 表示麦克风与应用接管两类。
    /// 扬声器监听只能由用户手动添加，批量命令永不创建 deviceLoopback 条目。
    /// </summary>
    Task<GraphSnapshot> AddAllInputsAsync(InputKind? kind);

    Task<GraphSnapshot> RemoveInputAsync(string inputId);

    Task<GraphSnapshot> UpdateInputAsync(string inputId, EndpointPatch patch);

    Task<GraphSnapshot> AddOutputAsync(string deviceId);

    /// <summary>把所有尚未添加的播放端点补成输出。</summary>
    Task<GraphSnapshot> AddAllOutputsAsync();

    Task<GraphSnapshot> RemoveOutputAsync(string outputId);

    Task<GraphSnapshot> UpdateOutputAsync(string outputId, EndpointPatch patch);

    Task<GraphSnapshot> ConnectAsync(string inputId, string outputId);

    Task<GraphSnapshot> DisconnectAsync(string inputId, string outputId);

    Task<GraphSnapshot> UpdateConnectionAsync(string inputId, string outputId, EndpointPatch patch);

    /// <summary>内置处理模块目录（类型与参数元数据），界面据此生成处理链编辑器。</summary>
    Task<ProcessorDescriptor[]> ListProcessorsAsync();

    /// <summary>
    /// 往处理链加一个模块。scope 取 input / output / connection，缺省按传入的 id 推断；
    /// index 缺省表示追加到末尾。params 按模块描述补齐默认值并钳位。
    /// </summary>
    Task<GraphSnapshot> AddProcessorAsync(
        string? scope,
        string? inputId,
        string? outputId,
        string kind,
        IReadOnlyDictionary<string, double>? parameters,
        int? index = null);

    /// <summary>只改传入的字段：enabled 与 params（params 为增量合并）。</summary>
    Task<GraphSnapshot> UpdateProcessorAsync(
        string? scope,
        string? inputId,
        string? outputId,
        string processorId,
        bool? enabled,
        IReadOnlyDictionary<string, double>? parameters);

    Task<GraphSnapshot> RemoveProcessorAsync(
        string? scope,
        string? inputId,
        string? outputId,
        string processorId);

    Task<GraphSnapshot> MoveProcessorAsync(
        string? scope,
        string? inputId,
        string? outputId,
        string processorId,
        int index);

    /// <summary>断开全部连接，并恢复被接管应用的原输出。</summary>
    Task<GraphSnapshot> StopAllAsync();

    /// <summary>
    /// 一条原子命令重置全部配置：断开全部连接、删除全部输入与输出（含处理链）、设置恢复默认值。
    /// 不改变插件启用状态；失败整体回滚，不留下半完成状态。
    /// </summary>
    Task<GraphSnapshot> ResetConfigAsync();

    Task<EngineSettings> GetSettingsAsync();

    /// <summary>局部更新：null 表示该项不改；relayDeviceId 传空字符串表示清除全局中转设备。</summary>
    Task<EngineSettings> UpdateSettingsAsync(SettingsPatch patch);

    /// <summary>插件清单与运行状态。停用的插件也返回。</summary>
    Task<PluginDescriptor[]> ListPluginsAsync();

    Task<PluginDescriptor[]> SetPluginEnabledAsync(string id, bool enabled);
}
