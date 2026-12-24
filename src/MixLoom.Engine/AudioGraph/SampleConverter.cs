using NAudio.Wave;

namespace MixLoom.Engine.AudioGraph;

/// <summary>
/// 把采集到的原始字节归一为 float32 / 2ch 交错。不做采样率转换：
/// 48k 输入直接进管网，非 48k 输入走重采样泵。
/// </summary>
internal static class SampleConverter
{
    private static readonly Guid FloatSubFormat = new("00000003-0000-0010-8000-00AA00389B71");

    public static bool IsFloat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            return true;
        }

        return format is WaveFormatExtensible extensible && extensible.SubFormat == FloatSubFormat;
    }

    public static void Validate(WaveFormat format)
    {
        if (format.Channels is < 1 or > 2)
        {
            throw new NotSupportedException($"输入格式为 {format.Channels} 声道，当前管网只支持单声道或双声道。");
        }

        var bits = format.BitsPerSample;
        if (IsFloat(format))
        {
            if (bits != 32)
            {
                throw new NotSupportedException($"不支持 {bits} 位浮点输入。");
            }

            return;
        }

        if (bits is not (8 or 16 or 24 or 32))
        {
            throw new NotSupportedException($"不支持 {bits} 位 PCM 输入。");
        }
    }

    public static void Convert(ReadOnlySpan<byte> source, WaveFormat format, Span<float> destination)
    {
        Validate(format);
        var frames = source.Length / format.BlockAlign;
        var samples = frames * format.Channels;
        if (destination.Length < frames * AudioFormat.Channels)
        {
            throw new ArgumentException("目标缓冲区太小。", nameof(destination));
        }

        var isFloat = IsFloat(format);
        var bits = format.BitsPerSample;
        if (format.Channels == 1)
        {
            for (var frame = 0; frame < frames; frame++)
            {
                var value = ReadSample(source, frame, bits, isFloat);
                destination[frame * 2] = value;
                destination[frame * 2 + 1] = value;
            }

            return;
        }

        for (var i = 0; i < samples; i++)
        {
            destination[i] = ReadSample(source, i, bits, isFloat);
        }
    }

    private static float ReadSample(ReadOnlySpan<byte> source, int sampleIndex, int bits, bool isFloat)
    {
        switch (bits)
        {
            case 8 when !isFloat:
                return (source[sampleIndex] - 128) / 128f;

            case 16:
                return BitConverter.ToInt16(source.Slice(sampleIndex * 2, 2)) / 32768f;

            case 24:
                var offset24 = sampleIndex * 3;
                var value24 = source[offset24] | (source[offset24 + 1] << 8) | (source[offset24 + 2] << 16);
                if ((value24 & 0x800000) != 0)
                {
                    value24 |= unchecked((int)0xFF000000);
                }

                return value24 / 8388608f;

            case 32 when isFloat:
                return BitConverter.ToSingle(source.Slice(sampleIndex * 4, 4));

            case 32:
                return BitConverter.ToInt32(source.Slice(sampleIndex * 4, 4)) / 2147483648f;

            default:
                throw new NotSupportedException($"不支持 {bits} 位输入。");
        }
    }
}
