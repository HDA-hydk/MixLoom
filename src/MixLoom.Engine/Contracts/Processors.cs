namespace MixLoom.Engine.Contracts;

/// <summary>
/// 一个处理参数的元数据。界面据此自动生成控件，不得硬编码模块与参数名。
/// <para>
/// Choices 非空表示离散取值：值就是下标，界面用下拉选择，标签取对应文本（此时 Min/Max/Step 按 0..长度-1 给）。
/// </para>
/// </summary>
public sealed record ProcessorParameterDescriptor(
    string Name,
    string Label,
    string Unit,
    double Min,
    double Max,
    double Step,
    double Default,
    IReadOnlyList<string>? Choices = null);

/// <summary>
/// 一种处理模块的类型描述。参数顺序即界面控件顺序。
/// <para>
/// CountParam 用于「个数可调」的模块（例如 EQ 的段数）：参数名以数字结尾的项是带序号的一份，
/// 序号大于 CountParam 那个参数的值时不生效，界面也不必显示。
/// </para>
/// </summary>
public sealed record ProcessorDescriptor(
    string Kind,
    string Name,
    string Description,
    IReadOnlyList<ProcessorParameterDescriptor> Parameters,
    string? CountParam = null);

/// <summary>处理链上的一个模块实例。Params 已按描述补齐默认值并钳位。</summary>
public sealed record ProcessorSnapshot(
    string Id,
    string Kind,
    string Name,
    bool Enabled,
    IReadOnlyDictionary<string, double> Params);
