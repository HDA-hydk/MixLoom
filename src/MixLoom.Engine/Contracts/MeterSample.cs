namespace MixLoom.Engine.Contracts;

/// <summary>
/// 一次电平采样。音频线程只写各自的电平表，这里读取时做一次无锁快照，
/// 界面按 8Hz 消费，缺失条目视为 0。
/// </summary>
public sealed record MeterSample(
    long Version,
    DateTimeOffset At,
    IReadOnlyList<MeterLevel> Inputs,
    IReadOnlyList<MeterLevel> Outputs,
    IReadOnlyList<ConnectionMeterLevel> Connections);

public sealed record MeterLevel(string Id, float Level);

public sealed record ConnectionMeterLevel(string InputId, string OutputId, float Level);

/// <summary>全局设置，字段与协议文档 4.8 节一一对应。</summary>
public sealed record EngineSettings(
    string? RelayDeviceId,
    bool LockDefaultOutput,
    bool LockDefaultInput,
    bool AutoAttachApps,
    bool AutoAddEndpoints,
    string[] DefaultOutputIds);

/// <summary>
/// 设置的局部更新。除 <see cref="RelayDeviceId"/> 外，null 一律表示"这一项不改"；
/// <see cref="RelayDeviceId"/> 传空字符串表示清除全局中转设备。
/// </summary>
public sealed record SettingsPatch(
    string? RelayDeviceId = null,
    bool? LockDefaultOutput = null,
    bool? LockDefaultInput = null,
    bool? AutoAttachApps = null,
    bool? AutoAddEndpoints = null,
    string[]? DefaultOutputIds = null);
