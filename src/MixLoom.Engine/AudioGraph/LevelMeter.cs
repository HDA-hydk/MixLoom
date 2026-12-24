using System.Diagnostics;

namespace MixLoom.Engine.AudioGraph;

/// <summary>
/// 峰值电平表：音频线程写入，读取端只取 volatile 值。
/// <see cref="CurrentLevel"/> 是带 350ms 释放的平滑值，用于统计；
/// <see cref="DisplayLevel"/> 是给界面用的最近 100ms 峰值，采样稳定不闪烁。
/// </summary>
internal sealed class LevelMeter
{
    private const double SmoothReleaseSeconds = 0.35;
    private const double WindowSeconds = 0.1;
    private const double StaleMilliseconds = 160;

    private volatile float _level;
    private volatile float _windowPeak;
    private long _windowStart;
    private long _lastUpdate;

    public float CurrentLevel => _level;

    /// <summary>
    /// 界面电平：取最近 100ms 内的峰值，避免推送正好采到波谷导致闪烁；
    /// 音频停止 160ms 后立即归零，所以看起来是实时落下的。
    /// </summary>
    public float DisplayLevel
    {
        get
        {
            var last = Volatile.Read(ref _lastUpdate);
            if (last == 0)
            {
                return 0f;
            }

            return Stopwatch.GetElapsedTime(last).TotalMilliseconds > StaleMilliseconds ? 0f : _windowPeak;
        }
    }

    public void Update(ReadOnlySpan<float> samples, int frames)
    {
        if (frames <= 0)
        {
            return;
        }

        var count = frames * AudioFormat.Channels;
        var peak = 0f;
        for (var i = 0; i < count; i++)
        {
            var value = Math.Abs(samples[i]);
            if (value > peak)
            {
                peak = value;
            }
        }

        var release = (float)Math.Exp(-frames / (AudioFormat.SampleRate * SmoothReleaseSeconds));
        var decayed = _level * release;
        _level = peak > decayed ? peak : decayed;

        var now = Stopwatch.GetTimestamp();
        var start = Volatile.Read(ref _windowStart);
        if (start == 0 || Stopwatch.GetElapsedTime(start, now).TotalMilliseconds >= WindowSeconds * 1000)
        {
            Volatile.Write(ref _windowStart, now);
            _windowPeak = peak;
        }
        else if (peak > _windowPeak)
        {
            _windowPeak = peak;
        }

        Volatile.Write(ref _lastUpdate, now);
    }

    public void Reset()
    {
        _level = 0f;
        _windowPeak = 0f;
        Volatile.Write(ref _windowStart, 0);
        Volatile.Write(ref _lastUpdate, 0);
    }
}
