namespace MixLoom.Engine.AudioGraph;

/// <summary>
/// 管网内部统一格式：float32 / 48000Hz / 2 声道交错。
/// 只在输入端归一与输出端适配两处做转换，引擎内部不再出现第二种格式。
/// </summary>
internal static class AudioFormat
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int BytesPerSample = sizeof(float);
    public const int BytesPerFrame = BytesPerSample * Channels;

    public const int ConnectionBufferMilliseconds = 250;
    public const int ConnectionBufferFrames = SampleRate * ConnectionBufferMilliseconds / 1000;

    /// <summary>新连接预填静音，吸收采集侧抖动，避免输出一上来就欠载。</summary>
    public const int PrefillFrames = SampleRate * 40 / 1000;

    /// <summary>
    /// 共享模式下 WASAPI 每次回调要走的缓冲长度。WasapiOut 每个事件按整块取数，
    /// 这块越大，环形缓冲的水位抖动和端到端延迟越大；40 ms 足够稳，也明显更跟手。
    /// </summary>
    public const int OutputLatencyMilliseconds = 40;

    /// <summary>输出线程预分配的混音上限（1 秒）。正常设备块远小于它，稳定期不会分配。</summary>
    public const int MixBufferFrames = SampleRate;

    public static int FramesToMilliseconds(int frames) => frames * 1000 / SampleRate;
}
