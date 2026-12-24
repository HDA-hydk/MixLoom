using MixLoom.Engine.Config;

namespace MixLoom.Engine.Processing;

/// <summary>
/// 一条固定位置上的有序处理链。命令线程重建数组并整体发布，
/// 音频线程只读数组逐个调用；实例按「Id + Kind」复用，参数变化不会清空音频状态。
/// </summary>
internal sealed class ProcessorChain
{
    private static readonly IAudioProcessor[] Empty = Array.Empty<IAudioProcessor>();

    private readonly Dictionary<string, IAudioProcessor> _instances = new(StringComparer.Ordinal);

    private IAudioProcessor[] _chain = Empty;

    /// <summary>把运行态对齐到配置。只在命令线程调用。</summary>
    public void Configure(IReadOnlyList<ProcessorConfig>? config)
    {
        if (config is null || config.Count == 0)
        {
            _instances.Clear();
            if (Volatile.Read(ref _chain).Length != 0)
            {
                Volatile.Write(ref _chain, Empty);
            }

            return;
        }

        var next = new Dictionary<string, IAudioProcessor>(config.Count, StringComparer.Ordinal);
        var chain = new IAudioProcessor[config.Count];
        var count = 0;
        for (var i = 0; i < config.Count; i++)
        {
            var item = config[i];
            if (!item.Enabled)
            {
                continue;
            }

            var key = item.Id + "|" + item.Kind;
            if (!next.TryGetValue(key, out var processor))
            {
                if (!_instances.TryGetValue(key, out processor))
                {
                    processor = ProcessorCatalog.Create(item.Kind);
                    if (processor is null)
                    {
                        continue;
                    }
                }

                next[key] = processor;
            }

            processor.Configure(item.Params);
            chain[count++] = processor;
        }

        _instances.Clear();
        foreach (var pair in next)
        {
            _instances[pair.Key] = pair.Value;
        }

        if (count != chain.Length)
        {
            Array.Resize(ref chain, count);
        }

        if (Same(_chain, chain))
        {
            return;
        }

        Volatile.Write(ref _chain, chain);
    }

    public void Process(Span<float> samples, int frames)
    {
        var chain = Volatile.Read(ref _chain);
        for (var i = 0; i < chain.Length; i++)
        {
            chain[i].Process(samples, frames);
        }
    }

    private static bool Same(IAudioProcessor[] left, IAudioProcessor[] right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (!ReferenceEquals(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }
}
