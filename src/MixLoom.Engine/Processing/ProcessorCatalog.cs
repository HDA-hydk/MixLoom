using MixLoom.Engine.Contracts;

namespace MixLoom.Engine.Processing;

/// <summary>
/// 内置处理模块目录。界面不得硬编码模块列表：类型、参数名与取值范围一律从这里取。
/// 以后接混响、环绕等插件时，只需在这里登记新的 Kind 并实现 <see cref="IAudioProcessor"/>。
/// </summary>
internal static class ProcessorCatalog
{
    public const string EqKind = "eq";
    public const string BalanceKind = "balance";
    public const string LoudnessKind = "loudness";
    public const string DelayKind = "delay";
    public const string PassThroughKind = "passthrough";

    /// <summary>EQ 最多支持的段数。</summary>
    public const int EqMaxBands = 12;

    /// <summary>EQ 的默认段数（与旧的三段 EQ 对齐，升级后听感不变）。</summary>
    public const int EqDefaultBands = 3;

    /// <summary>EQ 的段数参数名：描述里用它声明「带序号的参数只生效到第几段」。</summary>
    public const string EqCountParameter = "bands";

    /// <summary>EQ 的频段布局参数名：0 = 按段数对数等分，1 = 标准倍频程中心频率。</summary>
    public const string EqLayoutParameter = "layout";

    private static readonly ProcessorParameterDescriptor[] EqParameters = BuildEqParameters();

    private static ProcessorParameterDescriptor[] BuildEqParameters()
    {
        var parameters = new List<ProcessorParameterDescriptor>(EqMaxBands + 2)
        {
            new(
                EqLayoutParameter,
                "频段方式",
                "",
                0,
                1,
                1,
                0,
                new[] { "对数等分", "倍频程" }),
            new(EqCountParameter, "段数", "段", 1, EqMaxBands, 1, EqDefaultBands)
        };

        // 段数可调，但参数表按上限一次性展开；超出当前段数的项不生效、界面也不显示。
        for (var band = 1; band <= EqMaxBands; band++)
        {
            parameters.Add(new("band" + band, "第 " + band + " 段", "dB", -12, 12, 0.5, 0));
        }

        return parameters.ToArray();
    }

    private static readonly ProcessorParameterDescriptor[] BalanceParameters =
    {
        new("left", "左声道", "dB", -12, 12, 0.5, 0),
        new("right", "右声道", "dB", -12, 12, 0.5, 0)
    };

    private static readonly ProcessorParameterDescriptor[] LoudnessParameters =
    {
        new("target", "目标电平", "0..1", 0.05, 1, 0.01, 0.6),
        new("maxBoost", "最大提升", "dB", 0, 24, 1, 12),
        new("speed", "调整速度", "", 0.5, 8, 0.5, 2.5)
    };

    private static readonly ProcessorParameterDescriptor[] DelayParameters =
    {
        new("ms", "延迟", "ms", 0, 1000, 1, 0)
    };

    private static readonly ProcessorDescriptor[] All =
    {
        new(
            EqKind,
            "均衡器",
            "频段方式可选：对数等分（60Hz~16kHz 按段数等分）或倍频程（31.5Hz~16kHz 标准中心频率）；段数 1~12，每段 ±12dB",
            EqParameters,
            EqCountParameter),
        new(
            BalanceKind,
            "左右声道平衡",
            "左右声道各自 ±12dB，用于平衡或单侧衰减",
            BalanceParameters),
        new(
            LoudnessKind,
            "自动响度",
            "把响度平滑拉到目标电平：忽大忽小时直接压，静音时不抬底噪",
            LoudnessParameters),
        new(
            DelayKind,
            "主动延迟",
            "0~1000ms 延迟，只影响所在路径，用于对齐音视频",
            DelayParameters),
        new(
            PassThroughKind,
            "直通",
            "不改变信号，调试与占位用",
            Array.Empty<ProcessorParameterDescriptor>())
    };

    public static IReadOnlyList<ProcessorDescriptor> Descriptors => All;

    public static ProcessorDescriptor? Describe(string kind)
    {
        foreach (var descriptor in All)
        {
            if (string.Equals(descriptor.Kind, kind, StringComparison.OrdinalIgnoreCase))
            {
                return descriptor;
            }
        }

        return null;
    }

    /// <summary>展示名；未知类型退回 Kind 本身，避免快照里出现空名字。</summary>
    public static string Name(string kind) => Describe(kind)?.Name ?? kind;

    /// <summary>按类型创建模块实例；未知类型返回 null。</summary>
    public static IAudioProcessor? Create(string kind) => kind.ToLowerInvariant() switch
    {
        EqKind => new EqualizerProcessor(),
        BalanceKind => new BalanceProcessor(),
        LoudnessKind => new AutoLoudnessProcessor(),
        DelayKind => new DelayProcessor(),
        PassThroughKind => new PassThroughProcessor(),
        _ => null
    };

    /// <summary>
    /// 把外部参数补齐默认值并钳位到描述范围。未知类型返回 null，由调用方报中文错误。
    /// </summary>
    public static Dictionary<string, double>? Normalize(string kind, IReadOnlyDictionary<string, double>? values)
    {
        var descriptor = Describe(kind);
        if (descriptor is null)
        {
            return null;
        }

        var result = new Dictionary<string, double>(descriptor.Parameters.Count, StringComparer.Ordinal);
        foreach (var parameter in descriptor.Parameters)
        {
            var value = parameter.Default;
            if (values is not null && values.TryGetValue(parameter.Name, out var requested) && IsUsable(requested))
            {
                value = Math.Clamp(requested, parameter.Min, parameter.Max);
            }

            result[parameter.Name] = value;
        }

        return result;
    }

    /// <summary>读取一个已经归一化的参数，缺失或非法时退回默认值。</summary>
    public static double Read(IReadOnlyDictionary<string, double> parameters, string name, double fallback) =>
        parameters.TryGetValue(name, out var value) && IsUsable(value) ? value : fallback;

    private static bool IsUsable(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}
