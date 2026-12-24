using MixLoom.Engine.Contracts;

namespace MixLoom.Engine.Plugins;

/// <summary>
/// 音频设备插件扩展点：接管某一类设备的发现、状态与专有控制。
/// 实现必须在自己的后台线程完成设备 IO，命令线程只读已发布的快照。
/// </summary>
public interface IDevicePlugin : IDisposable
{
    PluginDescriptor Descriptor { get; }

    void Start();

    void Stop();
}
