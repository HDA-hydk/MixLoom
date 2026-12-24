using MixLoom.Engine.Contracts;

namespace MixLoom.Engine.Plugins;

/// <summary>
/// 音频处理插件扩展点。本轮只定义契约、没有内置实现：处理链目前是
/// 「采集 → 各级增益/静音 → 混音 → 输出」，插件将来在连接级插入。
/// 实现必须无锁、无分配、不抛异常，因为它会被音频线程直接调用。
/// </summary>
public interface IAudioProcessingPlugin
{
    PluginDescriptor Descriptor { get; }

    /// <summary>原地处理交错立体声 float32 帧；采样格式固定 48kHz / 立体声。</summary>
    void Process(Span<float> interleaved, int frameCount);
}
