namespace MixLoom.Engine.Contracts;

/// <summary>音频端点方向。命名与 WASAPI 的 DataFlow 保持一致，避免界面层再做一次翻译。</summary>
public enum AudioFlow
{
    Render,
    Capture
}

/// <summary>
/// 一个音频端点。Id 取 MMDevice.ID（形如 {0.0.0.00000000}.{guid}），
/// 它是 Windows 用来区分同型号不同实例的唯一键，不能退化成设备名。
/// </summary>
public sealed record DeviceDescriptor(
    string Id,
    string Name,
    AudioFlow Flow,
    bool IsDefault);
