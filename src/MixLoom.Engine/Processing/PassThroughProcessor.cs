namespace MixLoom.Engine.Processing;

/// <summary>直通：不改变信号，调试与占位用。</summary>
internal sealed class PassThroughProcessor : IAudioProcessor
{
    public string Kind => ProcessorCatalog.PassThroughKind;

    public void Configure(IReadOnlyDictionary<string, double> parameters)
    {
    }

    public void Process(Span<float> samples, int frames)
    {
    }
}
