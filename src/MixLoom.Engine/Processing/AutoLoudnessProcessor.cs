using MixLoom.Engine.AudioGraph;

namespace MixLoom.Engine.Processing;

/// <summary>
/// 自动响度：把响度缓慢拉到目标电平。
///
/// 语义（与设计文档一致）：
/// - 大了压下去、小了抬起来，但最多提升 maxBoost dB，最多衰减到 -26dB；
/// - 电平变化平缓时按 speed 决定的时间常数平滑跟随，听不到明显的抽吸；
/// - 电平突变（瞬时峰值超过日常值的 150%，或直接冲到 0.9 以上）时立刻压下去，不做过渡；
/// - 静音（峰值低于 0.002）时冻结包络并把增益慢慢放回 1，绝不把底噪抬起来。
///
/// 只在音频线程推进状态，命令线程只写参数。
/// </summary>
internal sealed class AutoLoudnessProcessor : IAudioProcessor
{
    private const float SilencePeak = 0.002f;
    private const float MinGain = 0.05f;
    private const float FastReleaseSeconds = 0.25f;
    private const float BaselineSeconds = 8f;
    private const float SuddenRatio = 1.5f;
    private const float SuddenPeak = 0.9f;
    private const float SilenceReleaseSeconds = 0.5f;

    private volatile float _target = 0.6f;
    private volatile float _maxBoostDecibels = 12f;
    private volatile float _speed = 2.5f;

    private float _fast;
    private float _baseline;
    private float _gain = 1f;

    public string Kind => ProcessorCatalog.LoudnessKind;

    public void Configure(IReadOnlyDictionary<string, double> parameters)
    {
        _target = (float)ProcessorCatalog.Read(parameters, "target", 0.6d);
        _maxBoostDecibels = (float)ProcessorCatalog.Read(parameters, "maxBoost", 12d);
        _speed = (float)ProcessorCatalog.Read(parameters, "speed", 2.5d);
    }

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0)
        {
            return;
        }

        var peak = 0f;
        var length = frames * AudioFormat.Channels;
        for (var sample = 0; sample < length; sample++)
        {
            var value = MathF.Abs(samples[sample]);
            if (value > peak)
            {
                peak = value;
            }
        }

        if (peak < SilencePeak)
        {
            // 静音：冻结包络，增益缓慢回到 1，避免声音回来时先被过度放大。
            var release = 1f - MathF.Exp(-frames / (AudioFormat.SampleRate * SilenceReleaseSeconds));
            _gain += (1f - _gain) * release;
            ApplyConstant(samples, length, _gain);
            return;
        }

        var fastRelease = MathF.Exp(-frames / (AudioFormat.SampleRate * FastReleaseSeconds));
        _fast = MathF.Max(peak, _fast * fastRelease);
        if (_baseline <= 0f)
        {
            _baseline = _fast;
        }
        else
        {
            var baselineStep = 1f - MathF.Exp(-frames / (AudioFormat.SampleRate * BaselineSeconds));
            _baseline += (_fast - _baseline) * baselineStep;
        }

        var maxGain = MathF.Pow(10f, _maxBoostDecibels / 20f);
        var desired = Math.Clamp(_target / MathF.Max(_fast, 1e-4f), MinGain, maxGain);

        if (peak > _baseline * SuddenRatio || peak >= SuddenPeak)
        {
            // 突变：直接压，没有任何过渡过程。
            _gain = desired;
            ApplyConstant(samples, length, _gain);
            return;
        }

        var timeConstantSamples = AudioFormat.SampleRate * 0.5f / MathF.Max(_speed, 0.1f);
        var coefficient = 1f - MathF.Exp(-1f / timeConstantSamples);
        var gain = _gain;
        for (var frame = 0; frame < frames; frame++)
        {
            gain += (desired - gain) * coefficient;
            var index = frame * AudioFormat.Channels;
            samples[index] *= gain;
            samples[index + 1] *= gain;
        }

        _gain = gain;
    }

    private static void ApplyConstant(Span<float> samples, int length, float gain)
    {
        if (gain == 1f)
        {
            return;
        }

        for (var sample = 0; sample < length; sample++)
        {
            samples[sample] *= gain;
        }
    }
}
