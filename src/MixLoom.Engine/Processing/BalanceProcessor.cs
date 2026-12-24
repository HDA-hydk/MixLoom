using MixLoom.Engine.AudioGraph;

namespace MixLoom.Engine.Processing;

/// <summary>
/// 左右声道平衡：左右各自独立 ±12dB，块内线性过渡避免拖滑块时出现台阶。
/// </summary>
internal sealed class BalanceProcessor : IAudioProcessor
{
    private volatile float _leftTarget = 1f;
    private volatile float _rightTarget = 1f;

    private float _left = 1f;
    private float _right = 1f;

    public string Kind => ProcessorCatalog.BalanceKind;

    public void Configure(IReadOnlyDictionary<string, double> parameters)
    {
        var left = ProcessorCatalog.Read(parameters, "left", 0d);
        var right = ProcessorCatalog.Read(parameters, "right", 0d);
        _leftTarget = DecibelsToGain((float)left);
        _rightTarget = DecibelsToGain((float)right);
    }

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0)
        {
            return;
        }

        var leftTarget = _leftTarget;
        var rightTarget = _rightTarget;
        if (leftTarget == 1f && rightTarget == 1f && _left == 1f && _right == 1f)
        {
            return;
        }

        var left = _left;
        var right = _right;
        var leftStep = (leftTarget - left) / frames;
        var rightStep = (rightTarget - right) / frames;
        for (var frame = 0; frame < frames; frame++)
        {
            var index = frame * AudioFormat.Channels;
            left += leftStep;
            right += rightStep;
            samples[index] *= left;
            samples[index + 1] *= right;
        }

        _left = leftTarget;
        _right = rightTarget;
    }

    private static float DecibelsToGain(float decibels) =>
        decibels == 0f ? 1f : MathF.Pow(10f, decibels / 20f);
}
