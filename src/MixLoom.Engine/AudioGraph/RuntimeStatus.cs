using MixLoom.Engine.Contracts;

namespace MixLoom.Engine.AudioGraph;

internal readonly record struct InputStatus(
    InputState State,
    string? Error,
    float Level,
    long CapturedFrames);

internal readonly record struct OutputStatus(
    OutputState State,
    string? Error,
    float Level,
    int BufferedMilliseconds,
    long DroppedFrames,
    long UnderrunFrames,
    long ClippedSamples);

internal readonly record struct ConnectionStatus(
    ConnectionState State,
    float Level,
    int BufferedMilliseconds,
    long DroppedFrames,
    long UnderrunFrames);
