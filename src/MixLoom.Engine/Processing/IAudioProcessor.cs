namespace MixLoom.Engine.Processing;

/// <summary>
/// 处理链上的一个模块。约定：<see cref="Configure"/> 只在命令线程调用，
/// <see cref="Process"/> 只在某个音频线程调用，两者之间只通过 Volatile 字段交换参数；
/// Process 不得加锁、不得分配、不得抛异常。
/// </summary>
internal interface IAudioProcessor
{
    string Kind { get; }

    /// <summary>应用参数。命令线程调用，内部只写 Volatile 字段，不清空音频状态。</summary>
    void Configure(IReadOnlyDictionary<string, double> parameters);

    /// <summary>就地处理一块交错立体声样本。</summary>
    void Process(Span<float> samples, int frames);
}
