using MixLoom.Engine.Contracts;

namespace MixLoom.Engine.Graph;

/// <summary>
/// 条目活跃度：是否正在出声、最后一次出声时间、平均音量（协议 4.11）。
/// 只由命令线程按固定节拍喂入电平采样，内部不加锁；快照构建时同步读取。
/// </summary>
internal sealed class ActivityTracker
{
    /// <summary>约 -56 dB，低于它视为静音。</summary>
    private const float ActiveThreshold = 0.0015f;

    /// <summary>电平回落后仍算"正在用"的保持时间，避免音乐间隙、语音停顿让条目闪烁。</summary>
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(5);

    /// <summary>平均音量的统计窗口。</summary>
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>最近一次 <see cref="Update"/> 是否让某个条目的 active 状态发生了变化。</summary>
    public bool AnyActiveChanged { get; private set; }

    public static string InputKey(string inputId) => "in:" + inputId;

    public static string OutputKey(string outputId) => "out:" + outputId;

    public static string ConnectionKey(string inputId, string outputId) => "conn:" + inputId + "|" + outputId;

    /// <summary>吃掉一帧电平采样。返回是否有条目的 active 状态翻转。</summary>
    public void Update(MeterSample sample, DateTimeOffset now)
    {
        var changed = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in sample.Inputs)
        {
            var key = InputKey(item.Id);
            seen.Add(key);
            changed |= UpdateEntry(key, item.Level, now);
        }

        foreach (var item in sample.Outputs)
        {
            var key = OutputKey(item.Id);
            seen.Add(key);
            changed |= UpdateEntry(key, item.Level, now);
        }

        foreach (var item in sample.Connections)
        {
            var key = ConnectionKey(item.InputId, item.OutputId);
            seen.Add(key);
            changed |= UpdateEntry(key, item.Level, now);
        }

        // 条目被删除后同步清掉统计，避免长期运行后堆积无主键值。
        foreach (var key in _entries.Keys.Where(key => !seen.Contains(key)).ToArray())
        {
            _entries.Remove(key);
        }

        AnyActiveChanged = changed;
    }

    public Activity Get(string key)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            return Activity.None;
        }

        return new Activity(entry.Active, entry.LastActiveAt, Average(entry, DateTimeOffset.Now));
    }

    private bool UpdateEntry(string key, float level, DateTimeOffset now)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new Entry();
            _entries[key] = entry;
        }

        var wasActive = entry.Active;
        if (level >= ActiveThreshold)
        {
            entry.LastAboveAt = now;
            entry.LastActiveAt = now;
            entry.FirstActiveAt ??= now;
        }

        // 统计从首次发声开始算，避免还没出过声的静音期把平均音量拉低。
        if (entry.FirstActiveAt is not null)
        {
            entry.TotalSum += level;
            entry.TotalSamples++;
            entry.Window.Enqueue(now);
            entry.WindowLevels.Enqueue(level);
            while (entry.Window.Count > 0 && now - entry.Window.Peek() > Window)
            {
                entry.Window.Dequeue();
                entry.WindowLevels.Dequeue();
            }
        }

        entry.Active = entry.LastActiveAt is not null && now - entry.LastAboveAt <= Hold;
        return entry.Active != wasActive;
    }

    /// <summary>首次发声起 5 分钟内按全程平均，之后按最近 5 分钟滑动平均。</summary>
    private static float Average(Entry entry, DateTimeOffset now)
    {
        if (entry.FirstActiveAt is null || entry.TotalSamples == 0)
        {
            return 0f;
        }

        if (now - entry.FirstActiveAt.Value < Window)
        {
            return (float)(entry.TotalSum / entry.TotalSamples);
        }

        if (entry.WindowLevels.Count == 0)
        {
            return 0f;
        }

        var sum = 0d;
        foreach (var level in entry.WindowLevels)
        {
            sum += level;
        }

        return (float)(sum / entry.WindowLevels.Count);
    }

    private sealed class Entry
    {
        public DateTimeOffset? FirstActiveAt;
        public DateTimeOffset LastAboveAt = DateTimeOffset.MinValue;
        public DateTimeOffset? LastActiveAt;
        public bool Active;
        public double TotalSum;
        public long TotalSamples;
        public readonly Queue<DateTimeOffset> Window = new();
        public readonly Queue<float> WindowLevels = new();
    }
}

/// <summary>一个条目的活跃度投影，字段与协议 4.11 一致。</summary>
internal readonly record struct Activity(bool Active, DateTimeOffset? LastActiveAt, float AvgLevel)
{
    public static Activity None => new(false, null, 0f);
}
