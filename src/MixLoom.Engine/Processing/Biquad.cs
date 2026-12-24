namespace MixLoom.Engine.Processing;

/// <summary>
/// RBJ 双二阶（biquad）滤波系数。已按 a0 归一化。
/// </summary>
internal readonly struct BiquadCoefficients
{
    public static readonly BiquadCoefficients Identity = new(1f, 0f, 0f, 0f, 0f);

    public BiquadCoefficients(float b0, float b1, float b2, float a1, float a2)
    {
        B0 = b0;
        B1 = b1;
        B2 = b2;
        A1 = a1;
        A2 = a2;
    }

    public float B0 { get; }

    public float B1 { get; }

    public float B2 { get; }

    public float A1 { get; }

    public float A2 { get; }
}

/// <summary>单声道滤波状态（直接I型）。只在音频线程读写。</summary>
internal struct BiquadState
{
    private float _x1;
    private float _x2;
    private float _y1;
    private float _y2;

    public float Process(float input, in BiquadCoefficients coefficients)
    {
        var output = coefficients.B0 * input
                     + coefficients.B1 * _x1
                     + coefficients.B2 * _x2
                     - coefficients.A1 * _y1
                     - coefficients.A2 * _y2;

        _x2 = _x1;
        _x1 = input;
        _y2 = _y1;
        _y1 = output;
        return output;
    }
}

/// <summary>
/// 均衡器用到的三种滤波器设计：低架、高架、峰值（RBJ 公式）。
/// 增益为 0dB 时系数退化为直通，因此不加 EQ 时信号完全透明。
/// </summary>
internal static class BiquadDesign
{
    /// <summary>峰值段的 Q。频段按对数等分，Q=1 时相邻段重叠自然、不出现大起伏。</summary>
    public const float BandQ = 1f;

    public static BiquadCoefficients LowShelf(float frequency, float gainDecibels, int sampleRate)
    {
        var a = MathF.Pow(10f, gainDecibels / 40f);
        var omega = 2f * MathF.PI * frequency / sampleRate;
        var cosine = MathF.Cos(omega);
        var sine = MathF.Sin(omega);
        var alpha = sine / 2f * MathF.Sqrt(2f);
        var beta = 2f * MathF.Sqrt(a) * alpha;

        var b0 = a * ((a + 1f) - (a - 1f) * cosine + beta);
        var b1 = 2f * a * ((a - 1f) - (a + 1f) * cosine);
        var b2 = a * ((a + 1f) - (a - 1f) * cosine - beta);
        var a0 = (a + 1f) + (a - 1f) * cosine + beta;
        var a1 = -2f * ((a - 1f) + (a + 1f) * cosine);
        var a2 = (a + 1f) + (a - 1f) * cosine - beta;
        return Normalize(b0, b1, b2, a0, a1, a2);
    }

    public static BiquadCoefficients HighShelf(float frequency, float gainDecibels, int sampleRate)
    {
        var a = MathF.Pow(10f, gainDecibels / 40f);
        var omega = 2f * MathF.PI * frequency / sampleRate;
        var cosine = MathF.Cos(omega);
        var sine = MathF.Sin(omega);
        var alpha = sine / 2f * MathF.Sqrt(2f);
        var beta = 2f * MathF.Sqrt(a) * alpha;

        var b0 = a * ((a + 1f) + (a - 1f) * cosine + beta);
        var b1 = -2f * a * ((a - 1f) + (a + 1f) * cosine);
        var b2 = a * ((a + 1f) + (a - 1f) * cosine - beta);
        var a0 = (a + 1f) - (a - 1f) * cosine + beta;
        var a1 = 2f * ((a - 1f) - (a + 1f) * cosine);
        var a2 = (a + 1f) - (a - 1f) * cosine - beta;
        return Normalize(b0, b1, b2, a0, a1, a2);
    }

    public static BiquadCoefficients Peaking(float frequency, float gainDecibels, float q, int sampleRate)
    {
        var a = MathF.Pow(10f, gainDecibels / 40f);
        var omega = 2f * MathF.PI * frequency / sampleRate;
        var cosine = MathF.Cos(omega);
        var alpha = MathF.Sin(omega) / (2f * q);

        var b0 = 1f + alpha * a;
        var b1 = -2f * cosine;
        var b2 = 1f - alpha * a;
        var a0 = 1f + alpha / a;
        var a1 = -2f * cosine;
        var a2 = 1f - alpha / a;
        return Normalize(b0, b1, b2, a0, a1, a2);
    }

    private static BiquadCoefficients Normalize(float b0, float b1, float b2, float a0, float a1, float a2)
    {
        if (!(a0 > 0f) || float.IsNaN(a0) || float.IsInfinity(a0))
        {
            return BiquadCoefficients.Identity;
        }

        var inverse = 1f / a0;
        return new BiquadCoefficients(b0 * inverse, b1 * inverse, b2 * inverse, a1 * inverse, a2 * inverse);
    }
}
