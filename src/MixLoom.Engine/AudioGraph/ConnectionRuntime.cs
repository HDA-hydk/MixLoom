using MixLoom.Engine.Config;
using MixLoom.Engine.Processing;

namespace MixLoom.Engine.AudioGraph;

/// <summary>
/// 一条输入→输出连接：独立环形缓冲、连接级增益与电平。
/// 写发生在输入采集线程，读发生在对应输出线程，两个方向只共享这一个环形缓冲。
///
/// 采集端与输出端是两个独立时钟域（不同的声卡晶体、虚拟设备甚至同一个设备的不同流），
/// 采样率名义相同、实际有 ppm 级差异。没有校正时这个差异会一直累积：缓冲被慢慢填满后
/// 每块都丢最旧帧，或慢慢读空后不断补静音，表现为「播十几分钟后开始一直卡音」。
/// 所以读取按水位做微调（分数读指针 + 4 点插值），把缓冲稳定在目标水位附近。
/// </summary>
internal sealed class ConnectionRuntime
{
    /// <summary>水位偏离目标时用多大的比率去追：0.3%（约 5 音分）听不出音高变化，但足够追上虚拟声卡这种时基偏差大的端点。</summary>
    private const double TrimRatio = 0.003;

    /// <summary>
    /// 水位被一次性冲很高（应用刚打开、采集端一次吐出积压）时用的快速校正幅度 2%（约 34 音分）。
    /// 短暂的一点点变调，比整块丢掉几十毫秒（听感上是明显的「卡」）要好得多。
    /// </summary>
    private const double FastTrimRatio = 0.02;

    /// <summary>水位死区（毫秒）：这点误差不值得校正，避免和采集抖动互相追。</summary>
    private const int ToleranceMilliseconds = 10;

    /// <summary>水位偏差超过 2 倍死区就切到快速校正。</summary>
    private static readonly int FastTrimFrames = AudioFormat.SampleRate * ToleranceMilliseconds * 2 / 1000;

    /// <summary>水位超出目标这么多就直接跳回目标（毫秒）：只有校正来不及的突发才会走到这里。</summary>
    private const int ResyncMilliseconds = 80;

    /// <summary>插值需要的前后余量帧数（当前样本前 1 帧、后 2 帧）。</summary>
    private const int TapFrames = 2;

    private static readonly int ToleranceFrames = AudioFormat.SampleRate * ToleranceMilliseconds / 1000;
    private static readonly int ResyncFrames = AudioFormat.SampleRate * ResyncMilliseconds / 1000;

    private readonly GainStage _gain = new();
    private readonly ProcessorChain _processors = new();

    /// <summary>本块的读入区：前 2 帧是上一块留下的插值历史，然后是本次从环形缓冲取的数据。</summary>
    private float[] _scratch = new float[(AudioFormat.SampleRate / 50 + 8) * AudioFormat.Channels];

    private double _phase;
    private long _resyncs;
    private long _gaps;
    private float _correction;
    private bool _primed;

    public ConnectionRuntime(string inputId, string outputId)
    {
        InputId = inputId;
        OutputId = outputId;
        Ring = new BoundedSampleRing(AudioFormat.ConnectionBufferFrames);
    }

    public string InputId { get; }

    public string OutputId { get; }

    public BoundedSampleRing Ring { get; }

    public LevelMeter Meter { get; } = new();

    public float Gain { get; private set; } = 1f;

    public bool Muted { get; private set; }

    /// <summary>水位超出校正能力、被一次性跳回目标的次数（诊断用）。</summary>
    public long Resyncs => Interlocked.Read(ref _resyncs);

    /// <summary>数据没跟上、声音断开的次数（诊断用）：这就是听感上的「卡」。</summary>
    public long Gaps => Interlocked.Read(ref _gaps);

    /// <summary>
    /// 平滑后的时钟差（ppm，正数表示采集端比输出端快）。这就是两端采样率的实际差异，
    /// 排障时看它就知道某条连接是不是在不断累积音视频时长。
    /// </summary>
    public int DriftPpm => (int)(_correction * 1e6f);

    public void Configure(float gain, bool muted)
    {
        Gain = Math.Clamp(gain, 0f, 4f);
        Muted = muted;
        _gain.Target = muted ? 0f : Gain;
    }

    public void Write(ReadOnlySpan<float> samples, int frames) =>
        Ring.Write(samples.Slice(0, frames * AudioFormat.Channels));

    /// <summary>连接处理链：读出之后、连接增益之前生效。只在命令线程调用。</summary>
    public void ConfigureProcessors(IReadOnlyList<ProcessorConfig>? processors) => _processors.Configure(processors);

    /// <summary>
    /// 读出目标水位：一个输出块 + 抖动余量。只比一个块多一点的话，采集侧稍有抖动
    /// 就会在取数时凑不满一整块（听感上就是「卡」），所以余量按块大小放宽到 20~60 ms。
    /// </summary>
    private static int TargetFrames(int frames)
    {
        var margin = Math.Clamp(frames * 3, AudioFormat.SampleRate / 50, AudioFormat.SampleRate * 60 / 1000);
        return Math.Max(AudioFormat.PrefillFrames, frames) + margin;
    }

    /// <summary>读出一块并应用连接增益，结果留在 destination 里供输出端求和。</summary>
    public void ReadProcessed(Span<float> destination, int frames)
    {
        var samples = frames * AudioFormat.Channels;
        var target = TargetFrames(frames);

        // 攒够一个输出块加 40ms 才开闸：静音期间缓冲会被读空，等声音回来先重新建立抖动余量。
        // 这样启动与静音恢复时输出的是静音，不会把欠载算成故障，也不会一直贴着零缓冲跑。
        if (!_primed)
        {
            if (Ring.BufferedFrames < target)
            {
                destination.Slice(0, samples).Clear();
                Meter.Update(destination, frames);
                return;
            }

            _primed = true;
            _phase = 0;
            Array.Clear(_scratch, 0, TapFrames * AudioFormat.Channels);
        }

        var buffered = Ring.BufferedFrames;
        if (buffered - target > ResyncFrames)
        {
            // 累积误差已经超过校正能力（设备切换、虚拟设备时基异常）：一次性跳回目标。
            // 宁可听见一次小跳，也不要之后每块都丢帧地持续卡音。
            Ring.Skip(buffered - target);
            Interlocked.Increment(ref _resyncs);
            buffered = Ring.BufferedFrames;
        }

        // 水位高就快一点读、低就慢一点读，把两端时钟差摊到每个块里；
        // 偏差大说明是突发（应用刚打开、采集端一次吐出积压），用更大的比率尽快吃掉，
        // 别攒到几十毫秒再整块丢掉——那一下就是听感上的「卡」。
        var error = buffered - target;
        var ratio = 1d;
        if (error > ToleranceFrames)
        {
            ratio = 1d + (error > FastTrimFrames ? FastTrimRatio : TrimRatio);
        }
        else if (error < -ToleranceFrames)
        {
            ratio = 1d - (error < -FastTrimFrames ? FastTrimRatio : TrimRatio);
        }

        var span = _phase + frames * ratio;
        var consume = (int)Math.Ceiling(span);
        if (consume < 1)
        {
            consume = 1;
        }

        var offset = TapFrames * AudioFormat.Channels;
        EnsureScratch(consume + TapFrames * 2);
        var read = Ring.Read(_scratch.AsSpan(offset), consume);
        if (read < consume)
        {
            // 一个输出块都凑不齐，交给下一块重新预填，别把欠载算成正常数据。
            // 这里开始就是听感上的断点，记一次便于事后定位是谁没跟上。
            _primed = false;
            Interlocked.Increment(ref _gaps);
        }

        var input = _scratch;
        var channels = AudioFormat.Channels;
        for (var frame = 0; frame < frames; frame++)
        {
            var position = _phase + frame * ratio;
            var index = (int)Math.Floor(position);
            var fraction = (float)(position - index);
            var center = (index + TapFrames) * channels;
            var output = frame * channels;
            for (var channel = 0; channel < channels; channel++)
            {
                // 读数比率不是整数，直接抽取会有明显失真，用 Catmull-Rom 插值补回。
                var previous = input[center - channels + channel];
                var current = input[center + channel];
                var next = input[center + channels + channel];
                var after = input[center + 2 * channels + channel];
                var a = -0.5f * previous + 1.5f * current - 1.5f * next + 0.5f * after;
                var b = previous - 2.5f * current + 2f * next - 0.5f * after;
                var c = -0.5f * previous + 0.5f * next;
                destination[output + channel] = ((a * fraction + b) * fraction + c) * fraction + current;
            }
        }

        // 小数部分留给下一块，整帧部分已经消费掉了。
        _phase = span - consume;

        // 校正量的滑动平均就是两端的实际时钟差，用来统计与排障。
        _correction += ((float)(ratio - 1d) - _correction) * 0.05f;

        // 保留最后两帧作为下一块的插值前置样本。
        Array.Copy(input, consume * channels, input, 0, TapFrames * channels);

        _processors.Process(destination.Slice(0, samples), frames);
        _gain.Process(destination, frames);
        Meter.Update(destination, frames);
    }

    public int BufferedMilliseconds =>
        AudioFormat.FramesToMilliseconds(Ring.BufferedFrames);

    private void EnsureScratch(int frames)
    {
        var samples = frames * AudioFormat.Channels;
        if (_scratch.Length >= samples)
        {
            return;
        }

        // 只在输出一次要超过 20 ms 的块时增长，稳定期不会走到这里。
        _scratch = new float[samples];
    }
}
