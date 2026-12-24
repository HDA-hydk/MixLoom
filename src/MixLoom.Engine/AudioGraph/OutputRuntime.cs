using System.Diagnostics;
using System.Runtime.InteropServices;
using MixLoom.Engine.AudioDevices;
using MixLoom.Engine.Config;
using MixLoom.Engine.Contracts;
using MixLoom.Engine.Diagnostics;
using MixLoom.Engine.Processing;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MixLoom.Engine.AudioGraph;

/// <summary>
/// 一个播放端点：把挂在自己身上的连接缓冲求和、应用列增益、钳位并适配设备格式，
/// 在 WASAPI 输出线程上运行。设备异常停止时按 0.5s/1s/2s 退避重试。
/// 是否独占该端点由 <see cref="Exclusive"/> 决定（来自该输出的 exclusive 配置项）：
/// 开启时先试独占（失败回退共享并记 warn），关闭时直接走共享。
/// </summary>
internal sealed class OutputRuntime : IDisposable
{
    private readonly string _deviceId;
    private readonly EngineLog _log;
    private readonly Action<Action> _post;
    private readonly GainStage _gain = new();
    private readonly ProcessorChain _processors = new();

    private float[] _mixBuffer = new float[AudioFormat.MixBufferFrames * AudioFormat.Channels];
    private float[] _tempBuffer = new float[AudioFormat.MixBufferFrames * AudioFormat.Channels];
    private ConnectionRuntime[] _connections = Array.Empty<ConnectionRuntime>();

    private MMDevice? _device;
    private WasapiOut? _output;
    private IWaveProvider? _adapted;

    private int _state = (int)OutputState.Stopped;
    private int _manualStop;
    private int _parked;
    private int _retryCount;
    private int _disposed;
    private int _bufferedMilliseconds;
    private long _retryNotBefore;
    private string? _error;

    public OutputRuntime(string outputId, string deviceId, EngineLog log, Action<Action> post)
    {
        OutputId = outputId;
        _deviceId = deviceId;
        _log = log;
        _post = post;
    }

    public string OutputId { get; }

    /// <summary>
    /// 该端点是否由引擎独占渲染。由 <see cref="AudioRuntime"/> 按输出配置的 exclusive 项赋值：
    /// true = 先独占，失败回退共享并记 warn；false = 直接走共享且不记 warn。
    /// 只在启动路径读取，改动需要重建运行时（由 AudioRuntime 负责）。
    /// </summary>
    public bool Exclusive { get; set; }

    public LevelMeter Meter { get; } = new();

    public OutputState State => (OutputState)Volatile.Read(ref _state);

    public string? Error => _error;

    public int BufferedMilliseconds => Volatile.Read(ref _bufferedMilliseconds);

    public long ClippedSamples => Interlocked.Read(ref _clippedSamples);

    private long _clippedSamples;

    public void SetConnections(ConnectionRuntime[] connections) =>
        Volatile.Write(ref _connections, connections);

    public void Configure(float gain, bool muted) => _gain.Target = muted ? 0f : Math.Clamp(gain, 0f, 4f);

    /// <summary>
    /// 没有任何连接：释放设备，别让一个没人用的端点常驻渲染静音（那也是 Windows 音频服务的一路流）。
    /// 有连接后由 Sync 解除并自动启动。
    /// </summary>
    public void SetParked(bool parked)
    {
        Volatile.Write(ref _parked, parked ? 1 : 0);
        if (parked)
        {
            Stop();
        }
    }

    /// <summary>输出处理链：连接求和之后、列增益之前生效。只在命令线程调用。</summary>
    public void ConfigureProcessors(IReadOnlyList<ProcessorConfig>? processors) => _processors.Configure(processors);

    /// <summary>确保设备处于播放状态。失败只记录故障，不影响其他设备与命令线程。</summary>
    public void EnsureStarted()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _parked) != 0)
        {
            return;
        }

        var state = State;
        if (state is OutputState.Running or OutputState.Retrying)
        {
            return;
        }

        // 失败后冷却 2 秒，避免每个命令（例如拖音量）都去重试一台坏设备。
        if (Stopwatch.GetTimestamp() < Interlocked.Read(ref _retryNotBefore))
        {
            return;
        }

        TryStart();
    }

    public void Stop()
    {
        Interlocked.Exchange(ref _manualStop, 1);
        TearDown();
        SetState(OutputState.Stopped, null);
        Volatile.Write(ref _bufferedMilliseconds, 0);
        Meter.Reset();
    }

    private void TryStart()
    {
        Interlocked.Exchange(ref _manualStop, 0);
        try
        {
            StartOrThrow();
            Volatile.Write(ref _retryCount, 0);
            Interlocked.Exchange(ref _retryNotBefore, 0);
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            _log.Error("output", $"输出「{_deviceId}」启动失败", ex);
            SetState(OutputState.Faulted, ex.Message);
            Interlocked.Exchange(ref _retryNotBefore, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2);
            ScheduleRetry();
        }
    }

    private void StartOrThrow()
    {
        TearDown();

        var enumerator = new MMDeviceEnumerator();
        MMDevice? device = null;
        WasapiOut? output = null;
        IWaveProvider? adapted = null;
        try
        {
            device = enumerator.GetDevice(_deviceId);

            // 仅当该输出勾了独占时才先试独占渲染；独占不可用（被别的软件占用、驱动不支持这个格式）时
            // 回退到共享路径。没勾独占是用户主动选择共享，直接跳过独占、不打印回退 warn。
            if (Exclusive)
            {
                try
                {
                    output = StartExclusive(device, out adapted);
                }
                catch (Exception ex)
                {
                    _log.Warn("output", $"「{DeviceCatalog.FriendlyName(device)}」独占渲染失败，回退共享：{ex.Message}");
                    adapted = null;
                }
            }

            if (output is null)
            {
                adapted = OutputFormatAdapter.Adapt(new MixProvider(this), device.AudioClient.MixFormat);
                output = new WasapiOut(device, AudioClientShareMode.Shared, false, AudioFormat.OutputLatencyMilliseconds);
                output.Init(adapted);
            }

            output.PlaybackStopped += OnPlaybackStopped;

            ClippedReset();
            Meter.Reset();
            SetState(OutputState.Running, null);
            output.Play();

            // Play 成功之后才把所有权交给实例字段，失败时由 catch 全权清理。
            _device = device;
            _output = output;
            _adapted = adapted;
            device = null;
            output = null;
            _log.Info("output", $"输出已启动：{DeviceCatalog.FriendlyName(_device)}");
        }
        catch
        {
            if (output is not null)
            {
                output.PlaybackStopped -= OnPlaybackStopped;
                try
                {
                    output.Stop();
                }
                catch
                {
                    // 启动阶段的设备可能还没进入可停止状态。
                }

                output.Dispose();
            }

            device?.Dispose();
            throw;
        }
        finally
        {
            enumerator.Dispose();
        }
    }

    /// <summary>独占渲染的缓冲时长（毫秒）。</summary>
    private const int ExclusiveBufferMilliseconds = 10;

    /// <summary>
    /// 独占渲染：目标格式固定 48k / 16bit / 立体声，混音（48k / float32 / 立体声）
    /// 用 SampleToWaveProvider16 转成 16 位 PCM。这里只负责创建与 Init，
    /// Play 与状态切换仍由 StartOrThrow 统一处理；失败时释放已创建的实例再把异常抛出去回退共享。
    /// </summary>
    private WasapiOut StartExclusive(MMDevice device, out IWaveProvider provider)
    {
        var format = new WaveFormat(AudioFormat.SampleRate, 16, AudioFormat.Channels);
        var samples = new MixProvider(this).ToSampleProvider();
        if (samples.WaveFormat.SampleRate != format.SampleRate || samples.WaveFormat.Channels != format.Channels)
        {
            // 混音格式不再满足独占目标格式，交给共享路径做格式适配更稳妥。
            throw new NotSupportedException($"混音格式 {samples.WaveFormat} 与独占目标格式 {format} 不一致。");
        }

        provider = new SampleToWaveProvider16(samples);
        var output = new WasapiOut(device, AudioClientShareMode.Exclusive, false, ExclusiveBufferMilliseconds);
        try
        {
            output.Init(provider);
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private void TearDown()
    {
        var output = _output;
        var device = _device;
        _output = null;
        _device = null;
        _adapted = null;

        if (output is not null)
        {
            output.PlaybackStopped -= OnPlaybackStopped;
            try
            {
                output.Stop();
            }
            catch
            {
                // 设备已经消失时 Stop 会抛，忽略即可。
            }

            output.Dispose();
        }

        device?.Dispose();
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (Volatile.Read(ref _manualStop) != 0 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var message = e.Exception?.Message ?? "播放设备已停止";
        _error = message;
        _log.Warn("output", $"输出异常停止：{message}");
        SetState(OutputState.Faulted, message);
        ScheduleRetry();
    }

    /// <summary>退避重试在命令线程执行；这里只负责等时间后把动作排回去。</summary>
    private void ScheduleRetry()
    {
        var attempt = Interlocked.Increment(ref _retryCount);
        if (attempt > 3 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var delay = attempt switch
        {
            1 => 500,
            2 => 1000,
            _ => 2000
        };

        SetState(OutputState.Retrying, _error);
        _ = RetryAsync(delay);
    }

    private async Task RetryAsync(int delayMilliseconds)
    {
        await Task.Delay(delayMilliseconds).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _manualStop) != 0)
        {
            return;
        }

        _post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _manualStop) != 0)
            {
                return;
            }

            TryStart();
        });
    }

    private void SetState(OutputState state, string? error)
    {
        _error = error;
        Volatile.Write(ref _state, (int)state);
    }

    private void ClippedReset() => Interlocked.Exchange(ref _clippedSamples, 0);

    private int Read(byte[] buffer, int offset, int count)
    {
        var frames = count / AudioFormat.BytesPerFrame;
        if (frames <= 0)
        {
            buffer.AsSpan(offset, count).Clear();
            return count;
        }

        var mix = Render(frames);
        var bytes = frames * AudioFormat.BytesPerFrame;
        MemoryMarshal.AsBytes(mix).CopyTo(buffer.AsSpan(offset, bytes));
        if (bytes < count)
        {
            buffer.AsSpan(offset + bytes, count - bytes).Clear();
        }

        return count;
    }

    /// <summary>把混音结果求和、列增益、钳位并统计电平；WASAPI 回调唯一的取数入口。</summary>
    private Span<float> Render(int frames)
    {
        EnsureBuffers(frames);
        var samples = frames * AudioFormat.Channels;
        var mix = _mixBuffer.AsSpan(0, samples);
        mix.Clear();

        var connections = _connections;
        var temp = _tempBuffer.AsSpan(0, samples);
        var buffered = 0;
        for (var i = 0; i < connections.Length; i++)
        {
            var connection = connections[i];
            connection.ReadProcessed(temp, frames);
            for (var sample = 0; sample < samples; sample++)
            {
                mix[sample] += temp[sample];
            }

            var connectionBuffered = connection.Ring.BufferedFrames;
            if (connectionBuffered > buffered)
            {
                buffered = connectionBuffered;
            }
        }

        _processors.Process(mix, frames);
        _gain.Process(mix, frames);

        var clipped = 0;
        for (var sample = 0; sample < samples; sample++)
        {
            var value = mix[sample];
            if (value > 1f)
            {
                mix[sample] = 1f;
                clipped++;
            }
            else if (value < -1f)
            {
                mix[sample] = -1f;
                clipped++;
            }
        }

        if (clipped > 0)
        {
            Interlocked.Add(ref _clippedSamples, clipped);
        }

        Meter.Update(mix, frames);
        Volatile.Write(ref _bufferedMilliseconds, AudioFormat.FramesToMilliseconds(buffered));
        return mix;
    }

    private void EnsureBuffers(int frames)
    {
        var samples = frames * AudioFormat.Channels;
        if (_mixBuffer.Length >= samples)
        {
            return;
        }

        // 只在设备给出超过预分配上限的块时发生，不属于稳定期路径。
        _mixBuffer = new float[samples];
        _tempBuffer = new float[samples];
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _manualStop, 1);
        TearDown();
    }

    private sealed class MixProvider : IWaveProvider
    {
        private readonly OutputRuntime _output;

        public MixProvider(OutputRuntime output) => _output = output;

        public WaveFormat WaveFormat { get; } =
            WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, AudioFormat.Channels);

        public int Read(byte[] buffer, int offset, int count) => _output.Read(buffer, offset, count);
    }
}

/// <summary>把 48k/2ch 浮点混音适配到设备混音格式。转换只在这里发生。</summary>
internal static class OutputFormatAdapter
{
    public static IWaveProvider Adapt(IWaveProvider source, WaveFormat deviceFormat)
    {
        ISampleProvider samples = source.ToSampleProvider();
        if (samples.WaveFormat.SampleRate != deviceFormat.SampleRate)
        {
            samples = new WdlResamplingSampleProvider(samples, deviceFormat.SampleRate);
        }

        if (deviceFormat.Channels == 1)
        {
            samples = new StereoToMonoSampleProvider(samples);
        }
        else if (deviceFormat.Channels > 2)
        {
            var multiplex = new MultiplexingSampleProvider(new[] { samples }, deviceFormat.Channels);
            multiplex.ConnectInputToOutput(0, 0);
            multiplex.ConnectInputToOutput(1, 1);
            samples = multiplex;
        }

        if (SampleConverter.IsFloat(deviceFormat))
        {
            return samples.ToWaveProvider();
        }

        return deviceFormat.BitsPerSample switch
        {
            16 => new SampleToWaveProvider16(samples),
            24 => new SampleToWaveProvider24(samples),
            _ => throw new NotSupportedException(
                $"输出设备混音格式为 {deviceFormat.BitsPerSample} 位整数，暂不支持。")
        };
    }
}
