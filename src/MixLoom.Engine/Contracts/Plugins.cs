namespace MixLoom.Engine.Contracts;

/// <summary>插件类别：处理插件插入音频链，设备插件接管某类设备的发现与控制。</summary>
public enum PluginKind
{
    Processing,
    Device
}

public enum PluginStatus
{
    Disabled,
    Active,
    Degraded,
    Error
}

/// <summary>
/// 插件对外描述。Status 由插件自己维护（例如控制口打不开就是 Degraded），
/// 是否启用由插件注册表按配置覆盖，两者都不影响 L1 音频路径。
/// </summary>
public sealed record PluginDescriptor(
    string Id,
    PluginKind Kind,
    string Name,
    string Version,
    bool Enabled,
    PluginStatus Status,
    string? Error);
