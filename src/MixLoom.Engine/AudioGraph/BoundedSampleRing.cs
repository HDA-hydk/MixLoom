namespace MixLoom.Engine.AudioGraph;

/// <summary>
/// float32 / 2ch 交错的有限环形缓冲。单写者（输入线程）单读者（输出线程），
/// 用原子索引协调，不使用锁：锁会让输出线程被采集线程的调度拖住。
/// 写满时丢弃最旧帧，读空时补静音并计数——录音通路永远不阻塞。
/// </summary>
internal sealed class BoundedSampleRing
{
    private readonly float[] _buffer;
    private readonly int _capacityFrames;

    private long _writeIndex;
    private long _readIndex;
    private long _droppedFrames;
    private long _underrunFrames;

    public BoundedSampleRing(int capacityFrames)
    {
        if (capacityFrames <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacityFrames));
        }

        _capacityFrames = capacityFrames;
        _buffer = new float[capacityFrames * AudioFormat.Channels];
    }

    public int BufferedFrames
    {
        get
        {
            var count = Volatile.Read(ref _writeIndex) - Interlocked.Read(ref _readIndex);
            if (count <= 0)
            {
                return 0;
            }

            return (int)Math.Min(count, _capacityFrames);
        }
    }

    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    public long UnderrunFrames => Interlocked.Read(ref _underrunFrames);

    public void Write(ReadOnlySpan<float> samples)
    {
        var frames = samples.Length / AudioFormat.Channels;
        if (frames <= 0)
        {
            return;
        }

        var sourceFrame = 0;
        if (frames > _capacityFrames)
        {
            // 单次写入比整个缓冲还大，只能保留最后一段。
            sourceFrame = frames - _capacityFrames;
            Interlocked.Add(ref _droppedFrames, sourceFrame);
            frames = _capacityFrames;
        }

        var write = Volatile.Read(ref _writeIndex);
        var used = write - Interlocked.Read(ref _readIndex);
        if (used < 0)
        {
            used = 0;
        }

        var free = _capacityFrames - (int)Math.Min(used, _capacityFrames);
        if (frames > free)
        {
            var drop = frames - free;
            Interlocked.Add(ref _readIndex, drop);
            Interlocked.Add(ref _droppedFrames, drop);
        }

        var writeFrame = (int)(write % _capacityFrames);
        var first = Math.Min(frames, _capacityFrames - writeFrame);
        samples.Slice(sourceFrame * AudioFormat.Channels, first * AudioFormat.Channels)
            .CopyTo(_buffer.AsSpan(writeFrame * AudioFormat.Channels, first * AudioFormat.Channels));

        var remaining = frames - first;
        if (remaining > 0)
        {
            samples.Slice((sourceFrame + first) * AudioFormat.Channels, remaining * AudioFormat.Channels)
                .CopyTo(_buffer.AsSpan(0, remaining * AudioFormat.Channels));
        }

        Volatile.Write(ref _writeIndex, write + frames);
    }

    /// <summary>读取指定帧数，不足部分补零。返回实际取到的帧数。</summary>
    public int Read(Span<float> destination, int frames)
    {
        if (frames <= 0)
        {
            return 0;
        }

        var samples = frames * AudioFormat.Channels;
        if (destination.Length < samples)
        {
            throw new ArgumentException("目标缓冲区太小。", nameof(destination));
        }

        var write = Volatile.Read(ref _writeIndex);
        var read = Interlocked.Read(ref _readIndex);
        var available = write - read;
        var take = available <= 0 ? 0 : (int)Math.Min(frames, available);

        var readFrame = (int)(read % _capacityFrames);
        var first = Math.Min(take, _capacityFrames - readFrame);
        if (first > 0)
        {
            _buffer.AsSpan(readFrame * AudioFormat.Channels, first * AudioFormat.Channels)
                .CopyTo(destination);
        }

        var remaining = take - first;
        if (remaining > 0)
        {
            _buffer.AsSpan(0, remaining * AudioFormat.Channels)
                .CopyTo(destination.Slice(first * AudioFormat.Channels));
        }

        if (take < frames)
        {
            destination.Slice(take * AudioFormat.Channels, (frames - take) * AudioFormat.Channels).Clear();
            Interlocked.Add(ref _underrunFrames, frames - take);
        }

        // 写者可能刚刚因为溢出推进过读索引，所以这里用 Add 而不是 Exchange。
        Interlocked.Add(ref _readIndex, take);
        return take;
    }

    public void Clear()
    {
        Interlocked.Exchange(ref _readIndex, Volatile.Read(ref _writeIndex));
    }

    /// <summary>丢掉最旧的若干帧（水位远高于目标时一次性跳回来），计入丢帧统计。</summary>
    public void Skip(int frames)
    {
        var take = Math.Min(frames, BufferedFrames);
        if (take <= 0)
        {
            return;
        }

        Interlocked.Add(ref _readIndex, take);
        Interlocked.Add(ref _droppedFrames, take);
    }
}
