namespace MixLoom.Engine.AudioGraph;

/// <summary>
/// 按块线性过渡的增益。目标值跨线程写入（界面改音量），当前值只在音频线程推进，
/// 避免音量突变产生 "咔" 声。
/// </summary>
internal sealed class GainStage
{
    private const float MaxGain = 4f;

    private int _targetBits = BitConverter.SingleToInt32Bits(1f);
    private float _current = 1f;

    public float Target
    {
        get => BitConverter.Int32BitsToSingle(Volatile.Read(ref _targetBits));
        set => Volatile.Write(ref _targetBits, BitConverter.SingleToInt32Bits(Math.Clamp(value, 0f, MaxGain)));
    }

    public void SnapToTarget() => _current = Target;

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0)
        {
            return;
        }

        var target = Target;
        if (_current == target && target == 1f)
        {
            return;
        }

        var step = (target - _current) / frames;
        var gain = _current;
        var index = 0;
        for (var frame = 0; frame < frames; frame++)
        {
            gain += step;
            samples[index++] *= gain;
            samples[index++] *= gain;
        }

        _current = target;
    }
}
