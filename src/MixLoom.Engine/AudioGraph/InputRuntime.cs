using MixLoom.Engine.AppRouting;
using MixLoom.Engine.AudioCapture;
using MixLoom.Engine.Config;
using MixLoom.Engine.Contracts;
using MixLoom.Engine.Diagnostics;
using MixLoom.Engine.Processing;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MixLoom.Engine.AudioGraph;

/// <summary>
/// 一个采集源：麦克风、扬声器监听或应用接管。负责归一为内部格式、行增益、
/// 电平统计，并把同一块数据复制给该输入的所有连接缓冲。
/// 启动/停止只在命令线程调用；回调线程只做转换与分发。
/// </summary>
internal sealed class InputRuntime : IDisposable
{
    private const int MaxPumpChunkFrames = 4800;

    private readonly string _deviceId;
    private readonly string? _processPath;
    private readonly string? _relayDeviceId;
    private readonly TakeoverCoordinator _takeover;
    private readonly EngineLog _log;
    private readonly GainStage _gain = new();
    private readonly ProcessorChain _processors = new();

    private ConnectionRuntime[] _targets = Array.Empty<ConnectionRuntime>();
    private WasapiCapture? _capture;
    private ProcessLoopbackCapture? _processCapture;
    private MMDevice? _device;
    private BufferedWaveProvider? _pumpBuffer;
    private ISampleProvider? _pumpPipeline;
    private Thread? _pumpThread;
    private CancellationTokenSource? _pumpCts;

    private float[] _convertBuffer = new float[AudioFormat.SampleRate * AudioFormat.Channels];
    private float[] _pumpSamples = new float[MaxPumpChunkFrames * AudioFormat.Channels];

    private int _running;
    private int _state = (int)InputState.Stopped;
    private int _disposed;
    private int _parked;
    private int _keepTakeover;
    private long _capturedFrames;
    private long _retryNotBefore;
    private volatile string? _error;

    public InputRuntime(InputConfig config, TakeoverCoordinator takeover, EngineLog log)
    {
        InputId = config.Id;
        Kind = config.Kind;
        Name = config.Name;
        _deviceId = config.DeviceId ?? string.Empty;
        _processPath = config.ProcessPath;
        // 「不阻止软件输出」时应用留在系统默认输出上，只做进程回环旁路采集，不再改道。
        _relayDeviceId = config.KeepDefaultOutput ? null : config.RelayDeviceId;
        _takeover = takeover;
        _log = log;
        _gain.Target = config.Muted ? 0f : config.Gain;
    }

    public string InputId { get; }

    public string Name { get; }

    public InputKind Kind { get; }

    public LevelMeter Meter { get; } = new();

    public InputState State => (InputState)Volatile.Read(ref _state);

    public string? Error => _error;

    public long CapturedFrames => Interlocked.Read(ref _capturedFrames);

    public bool IsRunning => Volatile.Read(ref _running) != 0;

    public string? RelayDeviceId => _relayDeviceId;

    /// <summary>应用接管用的进程完整路径（其他类型为空），按它判断这个应用是否在放音。</summary>
    public string? ProcessPath => _processPath;

    /// <summary>该输入采集的设备端点 id；应用接管没有设备端点。</summary>
    public string? SystemDeviceId => string.IsNullOrEmpty(_deviceId) ? null : _deviceId;

    /// <summary>
    /// 没有被任何连接使用就保持关闭——只对应用接管生效：设备类输入要一直出电平，
    /// 应用改道则不该在没人用的时候占着系统默认设备。
    /// </summary>
    public void SetParked(bool parked)
    {
        Volatile.Write(ref _parked, parked ? 1 : 0);
        if (parked)
        {
            Stop();
        }
    }

    /// <summary>
    /// 只停采集、保留应用改道：应用静音时不必占一路采集，但重开采集前声音也不能漏到别的设备。
    /// 只对应用接管有意义，其它输入按普通 Stop 处理。
    /// </summary>
    public void PauseCapture()
    {
        if (Kind != InputKind.AppTakeover)
        {
            return;
        }

        Interlocked.Exchange(ref _keepTakeover, 1);
        try
        {
            Stop();
        }
        finally
        {
            Interlocked.Exchange(ref _keepTakeover, 0);
        }
    }

    public void SetTargets(ConnectionRuntime[] targets) => Volatile.Write(ref _targets, targets);

    public void Configure(float gain, bool muted) => _gain.Target = muted ? 0f : Math.Clamp(gain, 0f, 4f);

    /// <summary>输入处理链：在行增益之前、扇出之前生效。只在命令线程调用。</summary>
    public void ConfigureProcessors(IReadOnlyList<ProcessorConfig>? processors) => _processors.Configure(processors);

    /// <summary>确保采集在运行。失败只记录故障状态，并冷却 2 秒避免每个命令都重试。</summary>
    public void EnsureStarted()
    {
        if (Volatile.Read(ref _disposed) != 0 || IsRunning || Volatile.Read(ref _parked) != 0)
        {
            return;
        }

        if (System.Diagnostics.Stopwatch.GetTimestamp() < Interlocked.Read(ref _retryNotBefore))
        {
            return;
        }

        try
        {
            Start();
            Interlocked.Exchange(ref _retryNotBefore, 0);
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            Volatile.Write(ref _state, (int)InputState.Faulted);
            Interlocked.Exchange(
                ref _retryNotBefore,
                System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency * 2);
            _log.Error("input", $"输入「{Name}」启动失败", ex);
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (IsRunning)
        {
            return;
        }

        // 上次故障可能留下未释放的采集对象，先按停止路径清干净再重来。
        Cleanup();
        _error = null;
        Interlocked.Exchange(ref _running, 1);
        try
        {
            switch (Kind)
            {
                case InputKind.Microphone:
                    StartWasapi(loopback: false);
                    break;
                case InputKind.DeviceLoopback:
                    StartWasapi(loopback: true);
                    break;
                case InputKind.AppTakeover:
                    StartProcessLoopback();
                    break;
                default:
                    throw new NotSupportedException($"不支持的输入类型：{Kind}");
            }

            _gain.SnapToTarget();
            Meter.Reset();
            Volatile.Write(ref _state, (int)InputState.Running);
        }
        catch
        {
            Interlocked.Exchange(ref _running, 0);
            Cleanup();
            Volatile.Write(ref _state, (int)InputState.Faulted);
            throw;
        }
    }

    public void Stop()
    {
        Interlocked.Exchange(ref _running, 0);
        Cleanup();
        Volatile.Write(ref _state, (int)InputState.Stopped);
        _error = null;
    }

    /// <summary>应用退出时调用：停止采集并恢复原输出，同时保留原因给界面。</summary>
    public void StopForAppExit(string message)
    {
        Stop();
        _error = message;
    }

    private void StartWasapi(bool loopback)
    {
        var enumerator = new MMDeviceEnumerator();
        try
        {
            _device = enumerator.GetDevice(_deviceId);
        }
        finally
        {
            enumerator.Dispose();
        }

        WasapiCapture capture = loopback
            ? new WasapiLoopbackCapture(_device)
            : new WasapiCapture(_device);
        var format = capture.WaveFormat;
        SampleConverter.Validate(format);

        if (format.SampleRate == AudioFormat.SampleRate)
        {
            capture.DataAvailable += OnDirectDataAvailable;
        }
        else
        {
            _pumpBuffer = new BufferedWaveProvider(format)
            {
                BufferDuration = TimeSpan.FromMilliseconds(500),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };

            ISampleProvider pipeline = _pumpBuffer.ToSampleProvider();
            if (format.Channels == 1)
            {
                pipeline = new MonoToStereoSampleProvider(pipeline);
            }

            _pumpPipeline = new WdlResamplingSampleProvider(pipeline, AudioFormat.SampleRate);
            capture.DataAvailable += OnPumpDataAvailable;
        }

        capture.RecordingStopped += OnRecordingStopped;
        _capture = capture;
        capture.StartRecording();
        if (_pumpPipeline is not null)
        {
            StartPump();
        }
    }

    private void StartProcessLoopback()
    {
        if (string.IsNullOrWhiteSpace(_processPath))
        {
            throw new InvalidOperationException("应用输入缺少进程路径");
        }

        int processId;
        try
        {
            processId = _takeover.Start(InputId, _processPath, _relayDeviceId);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }

        try
        {
            var capture = new ProcessLoopbackCapture(processId);
            SampleConverter.Validate(capture.WaveFormat);
            capture.DataAvailable += OnDirectDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;
            _processCapture = capture;
            capture.Start();
        }
        catch
        {
            // 采集起不来就不要让应用继续停在中转设备上。
            _takeover.Stop(InputId);
            throw;
        }
    }

    private void StartPump()
    {
        var pipeline = _pumpPipeline ?? throw new InvalidOperationException("重采样管线没有建立");
        _pumpCts = new CancellationTokenSource();
        var token = _pumpCts.Token;
        _pumpThread = new Thread(() => PumpLoop(pipeline, token))
        {
            IsBackground = true,
            Name = "MixLoom Input Resampler"
        };
        _pumpThread.Start();
    }

    /// <summary>非 48k 输入按实时节奏拉取并重采样，避免采集回调里的采样率进入管网。</summary>
    private void PumpLoop(ISampleProvider pipeline, CancellationToken token)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        long producedFrames = 0;
        while (!token.IsCancellationRequested)
        {
            var elapsedFrames = (long)(stopwatch.Elapsed.TotalSeconds * AudioFormat.SampleRate);
            if (elapsedFrames - producedFrames > MaxPumpChunkFrames)
            {
                producedFrames = elapsedFrames - MaxPumpChunkFrames;
            }

            var wantFrames = (int)(elapsedFrames - producedFrames);
            if (wantFrames <= 0)
            {
                token.WaitHandle.WaitOne(2);
                continue;
            }

            wantFrames = Math.Min(wantFrames, MaxPumpChunkFrames);
            var required = wantFrames * AudioFormat.Channels;
            if (_pumpSamples.Length < required)
            {
                _pumpSamples = new float[required];
            }

            int read;
            try
            {
                read = pipeline.Read(_pumpSamples, 0, required);
            }
            catch (Exception ex)
            {
                ReportFault(ex);
                return;
            }

            if (read > 0)
            {
                producedFrames += read / AudioFormat.Channels;
                DispatchSamples(_pumpSamples, read);
            }

            token.WaitHandle.WaitOne(2);
        }
    }

    private void OnDirectDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (Volatile.Read(ref _running) == 0 || e.BytesRecorded <= 0)
        {
            return;
        }

        var capture = _capture;
        var format = capture?.WaveFormat ?? _processCapture?.WaveFormat;
        if (format is null)
        {
            return;
        }

        var frames = e.BytesRecorded / format.BlockAlign;
        var samples = frames * AudioFormat.Channels;
        if (samples <= 0 || samples > _convertBuffer.Length)
        {
            return;
        }

        try
        {
            SampleConverter.Convert(e.Buffer.AsSpan(0, e.BytesRecorded), format, _convertBuffer);
        }
        catch (Exception ex)
        {
            ReportFault(ex);
            return;
        }

        DispatchSamples(_convertBuffer, samples);
    }

    private void OnPumpDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (Volatile.Read(ref _running) == 0 || e.BytesRecorded <= 0 || _pumpBuffer is null)
        {
            return;
        }

        _pumpBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
    }

    private void DispatchSamples(float[] buffer, int samples)
    {
        var frames = samples / AudioFormat.Channels;
        if (frames <= 0)
        {
            return;
        }

        Interlocked.Add(ref _capturedFrames, frames);
        var span = buffer.AsSpan(0, samples);
        _processors.Process(span, frames);
        _gain.Process(span, frames);
        Meter.Update(span, frames);

        var targets = _targets;
        for (var i = 0; i < targets.Length; i++)
        {
            targets[i].Write(span, frames);
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            ReportFault(e.Exception);
        }
    }

    private void ReportFault(Exception exception)
    {
        if (Interlocked.Exchange(ref _running, 0) == 0)
        {
            return;
        }

        _error = exception.Message;
        Volatile.Write(ref _state, (int)InputState.Faulted);
        _log.Error("input", $"输入「{Name}」异常停止", exception);
    }

    private void Cleanup()
    {
        var cts = _pumpCts;
        _pumpCts = null;
        cts?.Cancel();

        if (_capture is not null)
        {
            try
            {
                _capture.StopRecording();
            }
            catch
            {
                // 设备已经消失时停止会抛，忽略。
            }

            _capture.Dispose();
            _capture = null;
        }

        if (_processCapture is not null)
        {
            try
            {
                _processCapture.Stop();
            }
            catch
            {
                // 同上。
            }

            _processCapture.Dispose();
            _processCapture = null;
        }

        _pumpBuffer?.ClearBuffer();
        _pumpBuffer = null;
        _pumpPipeline = null;
        cts?.Dispose();
        _device?.Dispose();
        _device = null;

        var pumpThread = _pumpThread;
        _pumpThread = null;
        if (pumpThread is not null && pumpThread.ManagedThreadId != Environment.CurrentManagedThreadId)
        {
            pumpThread.Join(1000);
        }

        if (Kind == InputKind.AppTakeover && Volatile.Read(ref _keepTakeover) == 0)
        {
            _takeover.Stop(InputId);
        }

        Meter.Reset();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
    }
}
