using System.Text.Json.Serialization;
using MixLoom.Engine.Contracts;

namespace MixLoom.Engine.Config;

/// <summary>
/// 落盘的用户配置。只存"用户意图"（选了哪些源、怎么连、音量多少、界面开关），
/// 不存运行状态（电平、丢帧、在线与否），这些每次启动重新探测。
/// </summary>
public sealed class GraphConfig
{
    public int SchemaVersion { get; set; } = 1;

    public SettingsConfig Settings { get; set; } = new();

    /// <summary>插件开关。为 null 表示老配置（首次运行），按内置默认启用集处理。</summary>
    public PluginsConfig? Plugins { get; set; }

    public List<InputConfig> Inputs { get; set; } = new();

    public List<OutputConfig> Outputs { get; set; } = new();

    public List<ConnectionConfig> Connections { get; set; } = new();
}

public sealed class PluginsConfig
{
    /// <summary>启用的插件 ID。空列表表示全部停用（此时唯一的损失是 L2 增强）。</summary>
    public List<string> Enabled { get; set; } = new();
}

public sealed class SettingsConfig
{
    /// <summary>全局中转设备端点 ID。为空表示应用接管只采集不改道。</summary>
    public string? RelayDeviceId { get; set; }

    /// <summary>锁定系统默认播放设备：插拔耳机等变化时把默认设备改回锁定目标。</summary>
    public bool LockDefaultOutput { get; set; }

    /// <summary>锁定系统默认录音设备。</summary>
    public bool LockDefaultInput { get; set; }

    /// <summary>新应用开始发声时自动加成输入并接到默认输出集合（只对应用生效）。</summary>
    public bool AutoAttachApps { get; set; }

    /// <summary>新应用、新插入的麦克风/扬声器自动加进列表，但不自动连线。</summary>
    public bool AutoAddEndpoints { get; set; }

    /// <summary>默认输出设备集合。空表示回落到系统默认播放设备。</summary>
    public List<string> DefaultOutputIds { get; set; } = new();

    /// <summary>锁定时的目标端点。仅内部使用，不对外暴露；解锁时清空。</summary>
    public string? LockedDefaultOutputId { get; set; }

    public string? LockedDefaultInputId { get; set; }
}

public sealed class InputConfig
{
    public string Id { get; set; } = string.Empty;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public InputKind Kind { get; set; } = InputKind.Microphone;

    /// <summary>设备名或进程名，添加时记录；设备重新出现时用最新友好名覆盖。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>麦克风与设备回环用端点 ID。</summary>
    public string? DeviceId { get; set; }

    /// <summary>应用接管用进程完整路径，这是唯一标识（不用 PID）。</summary>
    public string? ProcessPath { get; set; }

    /// <summary>应用接管的中转设备；为空表示只采集不改道。</summary>
    public string? RelayDeviceId { get; set; }

    /// <summary>
    /// 「不阻止软件输出」：应用继续走系统默认输出，MixLoom 只做进程回环旁路采集，
    /// 不再改道到中转设备。为 true 时忽略 <see cref="RelayDeviceId"/>。
    /// </summary>
    public bool KeepDefaultOutput { get; set; }

    /// <summary>
    /// 设备回环输入是否跟随系统默认播放设备：为 true 时 DeviceId 始终指向当前默认端点，
    /// 默认设备一变就自动改指过去（<see cref="Kind"/> 为 DeviceLoopback 时才有意义）。
    /// </summary>
    public bool FollowDefaultOutput { get; set; }

    /// <summary>输入处理链：采集归一之后、行增益之前，顺序即处理顺序。</summary>
    public List<ProcessorConfig> Processors { get; set; } = new();

    /// <summary>用户备注。为空表示不覆盖原始名称。</summary>
    public string? Alias { get; set; }

    /// <summary>自动挂接已经执行过一次：之后即使应用再次发声也不再自动连线（手动断开后重连属于用户意图）。</summary>
    public bool AutoAttached { get; set; }

    public float Gain { get; set; } = 1f;

    public bool Muted { get; set; }

    public bool Disabled { get; set; }

    public bool Hidden { get; set; }
}

public sealed class OutputConfig
{
    public string Id { get; set; } = string.Empty;

    public string DeviceId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Alias { get; set; }

    /// <summary>输出处理链：连接求和之后、列增益之前。</summary>
    public List<ProcessorConfig> Processors { get; set; } = new();

    public float Gain { get; set; } = 1f;

    public bool Muted { get; set; }

    public bool Disabled { get; set; }

    public bool Hidden { get; set; }

    /// <summary>
    /// 该输出是否由引擎独占（WASAPI 独占渲染，10 ms 缓冲，低延迟）。默认关闭走共享；
    /// 开启后其它软件无法同时向该端点出声，独占不可用（被占用/驱动不支持）时自动回退共享。
    /// </summary>
    public bool Exclusive { get; set; }
}

public sealed class ConnectionConfig
{
    public string InputId { get; set; } = string.Empty;

    public string OutputId { get; set; } = string.Empty;

    /// <summary>连接处理链：读出连接缓冲之后、连接增益之前。</summary>
    public List<ProcessorConfig> Processors { get; set; } = new();

    public float Gain { get; set; } = 1f;

    public bool Muted { get; set; }
}

/// <summary>
/// 处理链上的一个模块实例。Params 只按需存参数值，缺失的按模块描述补默认值。
/// Id 用于命令定位与运行态实例复用，Kind 决定用哪个模块。
/// </summary>
public sealed class ProcessorConfig
{
    public string Id { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public Dictionary<string, double> Params { get; set; } = new();
}
