using MixLoom.Engine.AudioGraph;

namespace MixLoom.Engine.Processing;

/// <summary>
/// 主动延迟：0~1000ms 的环形缓冲，只延迟所在路径，用于手动对齐音视频。
/// 缓冲按需分配（0ms 时不占内存），音频线程不做任何分配。
/// </summary>
internal sealed class DelayProcessor : IAudioProcessor
{
    private const int MaxDelayFrames = AudioFormat.SampleRate;

    private float[]? _buffer;
    private int _capacityFrames;
    private int _writeFrame;

    private int _delayFrames;

    public string Kind => ProcessorCatalog.DelayKind;

    public void Configure(IReadOnlyDictionary<string, double> parameters)
    {
        var milliseconds = ProcessorCatalog.Read(parameters, "ms", 0d);
        var frames = (int)Math.Round(milliseconds * AudioFormat.SampleRate / 1000d);
        frames = Math.Clamp(frames, 0, MaxDelayFrames);

        if (frames > 0 && _buffer is null)
        {
            // 比最大延迟多留一帧，保证读写指针永不重合。
            _capacityFrames = MaxDelayFrames + 1;
            _buffer = new float[_capacityFrames * AudioFormat.Channels];
            _writeFrame = 0;
        }

        Volatile.Write(ref _delayFrames, frames);
    }

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0)
        {
            return;
        }

        var delay = Volatile.Read(ref _delayFrames);
        var buffer = Volatile.Read(ref _buffer);
        if (delay <= 0 || buffer is null)
        {
            return;
        }

        var capacity = _capacityFrames;
        var write = _writeFrame;
        for (var frame = 0; frame < frames; frame++)
        {
            var read = write - delay;
            if (read < 0)
            {
                read += capacity;
            }

            var source = frame * AudioFormat.Channels;
            var readIndex = read * AudioFormat.Channels;
            var writeIndex = write * AudioFormat.Channels;
            var left = buffer[readIndex];
            var right = buffer[readIndex + 1];
            buffer[writeIndex] = samples[source];
            buffer[writeIndex + 1] = samples[source + 1];
            samples[source] = left;
            samples[source + 1] = right;

            write++;
            if (write >= capacity)
            {
                write = 0;
            }
        }

        _writeFrame = write;
    }
}
