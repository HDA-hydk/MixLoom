namespace MixLoom.Engine.Contracts;

public enum InputKind
{
    Microphone,
    AppTakeover,
    DeviceLoopback
}

public enum InputState
{
    Stopped,
    Running,
    Faulted
}

public enum OutputState
{
    Stopped,
    Running,
    Faulted,
    Retrying
}

public enum ConnectionState
{
    Idle,
    Active,
    Faulted
}

/// <summary>
/// 输入行快照。Gain 为线性增益（1 = 0dB），界面负责换算成 dB 显示。
/// Name 是来源的原始名称（设备名 / 进程名），Alias 是用户备注，二者分开保存：
/// 设备改名后原始名称会更新，备注不会被覆盖。
/// Active / LastActiveAt / AvgLevel 是排序指标，见协议 4.11。
/// </summary>
public sealed record InputSnapshot(
    string Id,
    InputKind Kind,
    string Name,
    string? Alias,
    string? Detail,
    string? DeviceId,
    string? ProcessPath,
    string? RelayDeviceId,
    bool KeepDefaultOutput,
    bool FollowDefaultOutput,
    float Gain,
    bool Muted,
    bool Disabled,
    bool Hidden,
    bool Online,
    InputState State,
    string? Error,
    float Level,
    long CapturedFrames,
    bool Active,
    DateTimeOffset? LastActiveAt,
    float AvgLevel,
    IReadOnlyList<ProcessorSnapshot> Processors);

public sealed record OutputSnapshot(
    string Id,
    string DeviceId,
    string Name,
    string? Alias,
    float Gain,
    bool Muted,
    bool Disabled,
    bool Hidden,
    bool Exclusive,
    bool Online,
    bool IsDefault,
    OutputState State,
    string? Error,
    float Level,
    int BufferedMilliseconds,
    long DroppedFrames,
    long UnderrunFrames,
    long ClippedSamples,
    bool Active,
    DateTimeOffset? LastActiveAt,
    float AvgLevel,
    IReadOnlyList<ProcessorSnapshot> Processors);

public sealed record ConnectionSnapshot(
    string InputId,
    string OutputId,
    float Gain,
    bool Muted,
    ConnectionState State,
    float Level,
    int BufferedMilliseconds,
    long DroppedFrames,
    long UnderrunFrames,
    int ProcessorCount,
    bool Active,
    DateTimeOffset? LastActiveAt,
    float AvgLevel,
    IReadOnlyList<ProcessorSnapshot> Processors);

/// <summary>
/// 引擎唯一真值的对外投影。不可变：命令线程构建新实例后原子替换引用，
/// 音频线程只读，界面只读不同版本，任何一端都不会看到半成品状态。
/// </summary>
public sealed record GraphSnapshot(
    long Version,
    IReadOnlyList<InputSnapshot> Inputs,
    IReadOnlyList<OutputSnapshot> Outputs,
    IReadOnlyList<ConnectionSnapshot> Connections)
{
    public static GraphSnapshot Empty { get; } = new(
        0,
        Array.Empty<InputSnapshot>(),
        Array.Empty<OutputSnapshot>(),
        Array.Empty<ConnectionSnapshot>());
}

public sealed record EngineEvent(string Type, string Level, string Message);

/// <summary>某个正在使用音频的应用会话。ProcessPath 是唯一标识，PID 每次启动都会变。</summary>
public sealed record AppSession(string ProcessPath, string Name, bool IsPlaying);

public sealed record EndpointPatch(
    string? Alias = null,
    float? Gain = null,
    bool? Muted = null,
    bool? Disabled = null,
    bool? Hidden = null,
    bool? KeepDefaultOutput = null,
    bool? FollowDefaultOutput = null,
    bool? Exclusive = null);
