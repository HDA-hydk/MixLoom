using MixLoom.Engine.AudioGraph;

namespace MixLoom.Engine.Processing;

/// <summary>
/// 段数可调的均衡器：段数取 bands 参数（1~最大段数），每段增益 ±12dB。
/// 频段有两种布局（layout 参数）：
/// 对数等分——在 60Hz~16kHz 之间按段数等分，段数变了频段跟着重排；
/// 倍频程——固定用 31.5Hz~16kHz 的标准中心频率，段数决定用其中前几段（最多 10 段）。
/// 两种布局都是首段低架、末段高架、中间峰值，只开一段时按峰值处理。
/// 系数在命令线程算好整体发布（含段数），音频线程只做乘加，状态跨参数变更保留。
/// </summary>
internal sealed class EqualizerProcessor : IAudioProcessor
{
    private const float LowestFrequency = 60f;

    private const float HighestFrequency = 16000f;

    /// <summary>倍频程布局的标准中心频率（1/1 倍频程）。</summary>
    private static readonly float[] OctaveCenters = { 31.5f, 63f, 125f, 250f, 500f, 1000f, 2000f, 4000f, 8000f, 16000f };

    /// <summary>一次发布出去的整组系数；段数和系数必须同时生效，否则音频线程会读到错配的组合。</summary>
    private sealed class Bands
    {
        public static readonly Bands Flat = new(Array.Empty<BiquadCoefficients>());

        public Bands(BiquadCoefficients[] coefficients) => Coefficients = coefficients;

        public BiquadCoefficients[] Coefficients { get; }
    }

    private readonly BiquadState[] _left = new BiquadState[ProcessorCatalog.EqMaxBands];
    private readonly BiquadState[] _right = new BiquadState[ProcessorCatalog.EqMaxBands];

    private Bands _bands = Bands.Flat;

    public string Kind => ProcessorCatalog.EqKind;

    public void Configure(IReadOnlyDictionary<string, double> parameters)
    {
        var count = (int)ProcessorCatalog.Read(parameters, ProcessorCatalog.EqCountParameter, ProcessorCatalog.EqDefaultBands);
        count = Math.Clamp(count, 1, ProcessorCatalog.EqMaxBands);

        var octave = (int)ProcessorCatalog.Read(parameters, ProcessorCatalog.EqLayoutParameter, 0) == 1;
        var centers = octave
            ? OctaveCenters.AsSpan(0, Math.Min(count, OctaveCenters.Length)).ToArray()
            : DividedCenters(count);

        var coefficients = new BiquadCoefficients[centers.Length];
        for (var band = 0; band < centers.Length; band++)
        {
            var gain = (float)ProcessorCatalog.Read(parameters, "band" + (band + 1), 0d);
            coefficients[band] = DesignBand(centers, band, gain);
        }

        Volatile.Write(ref _bands, new Bands(coefficients));
    }

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0)
        {
            return;
        }

        var bands = Volatile.Read(ref _bands);
        for (var band = 0; band < bands.Coefficients.Length; band++)
        {
            Run(samples, frames, bands.Coefficients[band], ref _left[band], ref _right[band]);
        }
    }

    /// <summary>一段的信号造型：单段按峰值，首段低架、末段高架、中间峰值。</summary>
    private static BiquadCoefficients DesignBand(float[] centers, int index, float gainDecibels)
    {
        var frequency = centers[index];
        if (centers.Length == 1)
        {
            return BiquadDesign.Peaking(frequency, gainDecibels, BiquadDesign.BandQ, AudioFormat.SampleRate);
        }

        if (index == 0)
        {
            return BiquadDesign.LowShelf(frequency, gainDecibels, AudioFormat.SampleRate);
        }

        if (index == centers.Length - 1)
        {
            return BiquadDesign.HighShelf(frequency, gainDecibels, AudioFormat.SampleRate);
        }

        return BiquadDesign.Peaking(frequency, gainDecibels, BiquadDesign.BandQ, AudioFormat.SampleRate);
    }

    /// <summary>对数等分布局的中心频率：在 60Hz~16kHz 之间等分，取每段中心。</summary>
    private static float[] DividedCenters(int count)
    {
        var centers = new float[count];
        for (var band = 0; band < count; band++)
        {
            centers[band] = LowestFrequency * MathF.Pow(HighestFrequency / LowestFrequency, (band + 0.5f) / count);
        }

        return centers;
    }

    private static void Run(
        Span<float> samples,
        int frames,
        in BiquadCoefficients coefficients,
        ref BiquadState left,
        ref BiquadState right)
    {
        for (var frame = 0; frame < frames; frame++)
        {
            var index = frame * AudioFormat.Channels;
            samples[index] = left.Process(samples[index], coefficients);
            samples[index + 1] = right.Process(samples[index + 1], coefficients);
        }
    }
}
