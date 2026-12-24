using MixLoom.Engine.AppRouting;
using MixLoom.Engine.AudioDevices;
using MixLoom.Engine.Config;
using MixLoom.Engine.Contracts;
using MixLoom.Engine.Diagnostics;

namespace MixLoom.Engine.AudioGraph;

/// <summary>
/// 运行中的音频管网。所有增删与设备启停都发生在命令线程：
/// 配置变化后调用 <see cref="Sync"/> 做增量差异，已存在的设备不会被无谓重启，
/// 因此调音量、改别名这类操作不会中断声音。
/// </summary>
internal sealed class AudioRuntime : IDisposable
{
    private readonly EngineLog _log;
    private readonly TakeoverCoordinator _takeover;
    private readonly Action<Action> _post;
    private readonly Dictionary<string, InputRuntime> _inputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OutputRuntime> _outputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConnectionRuntime> _connections = new(StringComparer.Ordinal);
    private readonly Timer _watchdog;

    private MeterTargets _meterTargets = MeterTargets.Empty;
    private volatile bool _hasAppInputs;
    private GraphConfig? _syncConfig;
    private IReadOnlySet<string>? _suspendedInputs;
    private readonly Dictionary<string, int> _silentTicks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _pausedAppInputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _capturedFrames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _stallTicks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _stallRestartAt = new(StringComparer.Ordinal);
    private AppSession[]? _playingApps;
    private long _playingAppsAt;
    private Timer? _pauseProbe;
    private int _pauseProbeBusy;
    private long _runtimeLogAt = Environment.TickCount64;
    private int _disposed;

    /// <summary>连续静音几秒就暂停应用采集（看门狗 1 s 一拍）。</summary>
    private const int SilentTicksBeforePause = 5;

    /// <summary>应用采集连续多少拍（1 秒一拍）没数据就重启一次采集。</summary>
    private const int StallTicksBeforeRestart = 10;

    /// <summary>同一条输入两次「采集无数据重启」的最小间隔。</summary>
    private const int StallRestartCooldownMilliseconds = 20000;

    /// <summary>
    /// 静音期间检测「应用又开始放音」的节拍。实测每次查询在 Audiosrv 侧是实打实的开销：
    /// 10 次/秒时 Audiosrv 稳定高出十几个点，所以降到 2 次/秒（恢复延迟 ≤500 ms）。
    /// 想做到 0 轮询 + 毫秒级恢复，需要改用 IAudioSessionEvents 事件订阅。
    /// </summary>
    private const int PauseProbeMilliseconds = 500;

    public AudioRuntime(EngineLog log, RecoveryStore recovery, Action<Action> post)
    {
        _log = log;
        _post = post;
        _takeover = new TakeoverCoordinator(recovery, log);
        _watchdog = new Timer(_ => WatchdogTick(), null, 1000, 1000);
    }

    public TakeoverCoordinator Takeover => _takeover;

    /// <summary>
    /// 运行态发生结构性变化（应用退出后停止、应用重新打开后恢复接管）时在命令线程上回调，
    /// 由宿主发布新拓扑版本，让界面不用等下一次扫描。
    /// </summary>
    public Action? TopologyChanged { get; set; }

    public void RestorePendingTakeovers() => _takeover.RestorePending();

    /// <summary>按配置增量对齐运行态。suspendedInputs 里的输入保持停止（stopAll 之后不自动重新改道）。</summary>
    public void Sync(GraphConfig config, IReadOnlySet<string>? suspendedInputs)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // 记下当前配置与暂停集合：看门狗要在应用重新打开时按配置恢复接管，并跳过用户暂停过的条目。
        _syncConfig = config;
        _suspendedInputs = suspendedInputs;

        // 没有被任何连接使用的输入不采集：一路设备采集在 Windows 音频服务里通常要占几个点。
        // 输出同理：配置里 19 路输出常常只有两三路真正接了连接，其余空转的 WASAPI 渲染流
        // 是闲置时本进程最大的 CPU 项（实测 18 路常开时空转就占 ~17% 单核）。
        var connectedInputs = new HashSet<string>(StringComparer.Ordinal);
        var connectedOutputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var connection in config.Connections)
        {
            connectedInputs.Add(connection.InputId);
            connectedOutputs.Add(connection.OutputId);
        }

        var connectionsChanged = SyncOutputs(config, connectedOutputs);
        connectionsChanged |= SyncInputs(config, suspendedInputs, connectedInputs);
        connectionsChanged |= SyncConnections(config);
        if (connectionsChanged)
        {
            AttachConnections();
        }

        RebuildMeters(config);
    }

    /// <summary>
    /// 只更新电平目标，不走全量 Sync。
    /// 拖音量时每条命令都会调用，全量 Sync 会遍历所有输入输出（几十个），代价太高。
    /// </summary>
    public void ConfigureInputLevel(string inputId, float gain, bool muted)
    {
        if (_inputs.TryGetValue(inputId, out var runtime))
        {
            runtime.Configure(gain, muted);
        }
    }

    public void ConfigureOutputLevel(string outputId, float gain, bool muted)
    {
        if (_outputs.TryGetValue(outputId, out var runtime))
        {
            runtime.Configure(gain, muted);
        }
    }

    public void ConfigureConnectionLevel(string inputId, string outputId, float gain, bool muted)
    {
        if (_connections.TryGetValue(Key(inputId, outputId), out var runtime))
        {
            runtime.Configure(gain, muted);
        }
    }

    /// <summary>停止全部应用接管并恢复原输出；采集与输出设备本身保留。</summary>
    public void StopAppTakeovers()
    {
        foreach (var input in _inputs.Values)
        {
            if (input.Kind == InputKind.AppTakeover)
            {
                input.Stop();
            }
        }
    }

    public InputStatus InputStatus(string inputId) =>
        _inputs.TryGetValue(inputId, out var runtime)
            ? new InputStatus(runtime.State, runtime.Error, runtime.Meter.DisplayLevel, runtime.CapturedFrames)
            : new InputStatus(InputState.Stopped, null, 0f, 0);

    public OutputStatus OutputStatus(string outputId)
    {
        if (!_outputs.TryGetValue(outputId, out var runtime))
        {
            return new OutputStatus(OutputState.Stopped, null, 0f, 0, 0, 0, 0);
        }

        long dropped = 0;
        long underrun = 0;
        foreach (var connection in _connections.Values)
        {
            if (connection.OutputId == outputId)
            {
                dropped += connection.Ring.DroppedFrames;
                underrun += connection.Ring.UnderrunFrames;
            }
        }

        return new OutputStatus(
            runtime.State,
            runtime.Error,
            runtime.Meter.DisplayLevel,
            runtime.BufferedMilliseconds,
            dropped,
            underrun,
            runtime.ClippedSamples);
    }

    public ConnectionStatus ConnectionStatus(string inputId, string outputId)
    {
        if (!_connections.TryGetValue(Key(inputId, outputId), out var connection))
        {
            return new ConnectionStatus(ConnectionState.Idle, 0f, 0, 0, 0);
        }

        _inputs.TryGetValue(inputId, out var input);
        _outputs.TryGetValue(outputId, out var output);
        if (input is null || output is null)
        {
            return new ConnectionStatus(ConnectionState.Idle, 0f, 0, 0, 0);
        }

        var state = input.State switch
        {
            InputState.Faulted => ConnectionState.Faulted,
            _ => output.State switch
            {
                OutputState.Faulted or OutputState.Retrying => ConnectionState.Faulted,
                OutputState.Running when input.State == InputState.Running => ConnectionState.Active,
                _ => ConnectionState.Idle
            }
        };

        return new ConnectionStatus(
            state,
            connection.Meter.DisplayLevel,
            connection.BufferedMilliseconds,
            connection.Ring.DroppedFrames,
            connection.Ring.UnderrunFrames);
    }

    public MeterSample CaptureMeters(long version)
    {
        var targets = Volatile.Read(ref _meterTargets);

        var inputs = new MeterLevel[targets.Inputs.Length];
        for (var i = 0; i < targets.Inputs.Length; i++)
        {
            inputs[i] = new MeterLevel(targets.Inputs[i].Id, targets.Inputs[i].Meter?.DisplayLevel ?? 0f);
        }

        var outputs = new MeterLevel[targets.Outputs.Length];
        for (var i = 0; i < targets.Outputs.Length; i++)
        {
            outputs[i] = new MeterLevel(targets.Outputs[i].Id, targets.Outputs[i].Meter?.DisplayLevel ?? 0f);
        }

        var connections = new ConnectionMeterLevel[targets.Connections.Length];
        for (var i = 0; i < targets.Connections.Length; i++)
        {
            var item = targets.Connections[i];
            connections[i] = new ConnectionMeterLevel(item.InputId, item.OutputId, item.Meter.DisplayLevel);
        }

        return new MeterSample(version, DateTimeOffset.Now, inputs, outputs, connections);
    }

    private bool SyncOutputs(GraphConfig config, HashSet<string> connectedOutputs)
    {
        var changed = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var output in config.Outputs)
        {
            seen.Add(output.Id);
            if (_outputs.TryGetValue(output.Id, out var stale) && stale.Exclusive != output.Exclusive)
            {
                // 独占开关改变的是端点的打开方式，旧运行时是拿着旧参数起的，必须重建。
                stale.Dispose();
                _outputs.Remove(output.Id);
                changed = true;
                _log.Info("audio", $"输出「{output.Name}」独占渲染设置已变化，重建运行时");
            }

            if (!_outputs.TryGetValue(output.Id, out var runtime))
            {
                runtime = new OutputRuntime(output.Id, output.DeviceId, _log, _post);
                _outputs[output.Id] = runtime;
                changed = true;
                _log.Info("audio", $"新增输出运行时：{output.Name}");
            }

            runtime.Exclusive = output.Exclusive;
            runtime.Configure(output.Gain, output.Muted);
            runtime.ConfigureProcessors(output.Processors);

            if (output.Disabled || !connectedOutputs.Contains(output.Id))
            {
                // 停掉并置 parked：连接回来时下一次 Sync 会解 park 再 EnsureStarted。
                runtime.SetParked(true);
            }
            else
            {
                runtime.SetParked(false);
                runtime.EnsureStarted();
            }
        }

        foreach (var id in _outputs.Keys.Where(key => !seen.Contains(key)).ToArray())
        {
            _outputs[id].Dispose();
            _outputs.Remove(id);
            changed = true;
        }

        return changed;
    }

    private bool SyncInputs(GraphConfig config, IReadOnlySet<string>? suspendedInputs, IReadOnlySet<string> connectedInputs)
    {
        var changed = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hasApp = false;
        foreach (var input in config.Inputs)
        {
            seen.Add(input.Id);
            hasApp |= input.Kind == InputKind.AppTakeover;
            if (_inputs.TryGetValue(input.Id, out var stale) && NeedsRebuild(stale, input))
            {
                // 采集端点或改道方式变了：旧运行时是拿着旧参数起的，必须重建，
                // 应用接管顺手恢复原输出，随后新实例按新参数重新接管。
                stale.Dispose();
                _inputs.Remove(input.Id);
                changed = true;
                _log.Info("audio", $"输入「{input.Name}」采集目标已变化，重建运行时");
            }

            if (!_inputs.TryGetValue(input.Id, out var runtime))
            {
                runtime = new InputRuntime(input, _takeover, _log);
                _inputs[input.Id] = runtime;
                changed = true;
                _log.Info("audio", $"新增输入运行时：{input.Name}");
            }

            runtime.Configure(input.Gain, input.Muted);
            runtime.ConfigureProcessors(input.Processors);
            var suspended = suspendedInputs is not null && suspendedInputs.Contains(input.Id);
            // 设备类输入（麦克风、扬声器监听）始终采集：电平要能反映设备本身有没有在工作，
            // 不能等到接上连接才出现。应用接管仍然只在真正接输出时才跑，否则会一直占着系统改道。
            var parked = input.Kind == InputKind.AppTakeover && !connectedInputs.Contains(input.Id);
            if (input.Disabled || suspended || parked)
            {
                runtime.SetParked(parked);
                runtime.Stop();
            }
            else
            {
                runtime.SetParked(false);
                runtime.EnsureStarted();
            }
        }

        foreach (var id in _inputs.Keys.Where(key => !seen.Contains(key)).ToArray())
        {
            _inputs[id].Dispose();
            _inputs.Remove(id);
            changed = true;
        }

        _hasAppInputs = hasApp;
        return changed;
    }

    private bool SyncConnections(GraphConfig config)
    {
        var changed = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var connection in config.Connections)
        {
            if (!_inputs.ContainsKey(connection.InputId) || !_outputs.ContainsKey(connection.OutputId))
            {
                // 两端必须都存在；配置层已做归一，这里只防御手动改文件后的悬空引用。
                continue;
            }

            var key = Key(connection.InputId, connection.OutputId);
            seen.Add(key);
            if (!_connections.TryGetValue(key, out var runtime))
            {
                runtime = new ConnectionRuntime(connection.InputId, connection.OutputId);
                _connections[key] = runtime;
                changed = true;
            }

            runtime.Configure(connection.Gain, connection.Muted);
            runtime.ConfigureProcessors(connection.Processors);
        }

        foreach (var key in _connections.Keys.Where(key => !seen.Contains(key)).ToArray())
        {
            _connections.Remove(key);
            changed = true;
        }

        return changed;
    }

    private void AttachConnections()
    {
        var all = _connections.Values.ToArray();
        foreach (var pair in _inputs)
        {
            var targets = all.Where(item => item.InputId == pair.Key).ToArray();
            pair.Value.SetTargets(targets);
        }

        foreach (var pair in _outputs)
        {
            var targets = all.Where(item => item.OutputId == pair.Key).ToArray();
            pair.Value.SetConnections(targets);
        }
    }

    private void RebuildMeters(GraphConfig config)
    {
        var inputs = new MeterEntry[config.Inputs.Count];
        for (var i = 0; i < config.Inputs.Count; i++)
        {
            var id = config.Inputs[i].Id;
            _inputs.TryGetValue(id, out var runtime);
            inputs[i] = new MeterEntry(id, runtime?.Meter);
        }

        var outputs = new MeterEntry[config.Outputs.Count];
        for (var i = 0; i < config.Outputs.Count; i++)
        {
            var id = config.Outputs[i].Id;
            _outputs.TryGetValue(id, out var runtime);
            outputs[i] = new MeterEntry(id, runtime?.Meter);
        }

        var connections = new ConnectionMeterEntry[_connections.Count];
        var index = 0;
        foreach (var connection in _connections.Values)
        {
            connections[index++] = new ConnectionMeterEntry(connection.InputId, connection.OutputId, connection.Meter);
        }

        Volatile.Write(ref _meterTargets, new MeterTargets(inputs, outputs, connections));
    }

    private void WatchdogTick()
    {
        if (Volatile.Read(ref _disposed) != 0 || !_hasAppInputs)
        {
            return;
        }

        _post(WatchdogOnCommandThread);
    }

    private void WatchdogOnCommandThread()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Environment.TickCount64 - _runtimeLogAt >= 30000)
        {
            // 排障用：静音时还剩哪些流在跑，看这一行就知道谁在占 Windows 音频服务。
            _runtimeLogAt = Environment.TickCount64;
            var runningInputs = 0;
            foreach (var item in _inputs.Values)
            {
                if (item.IsRunning)
                {
                    runningInputs++;
                }
            }

            var runningOutputs = 0;
            var levels = new List<string>();
            foreach (var item in _outputs.Values)
            {
                if (item.State == OutputState.Running)
                {
                    runningOutputs++;
                    levels.Add(item.BufferedMilliseconds + "ms");
                }
            }

            // 缓冲水位是两端时钟差的直接证据：随时间单调爬升或见底就说明输出侧跟不上/供不上。
            var line = $"运行时：采集 {runningInputs}/{_inputs.Count} 路（静音暂停 {_pausedAppInputs.Count}），输出 {runningOutputs}/{_outputs.Count} 路";
            if (levels.Count > 0)
            {
                line += $"，缓冲 {string.Join("/", levels)}";
            }

            long resyncs = 0;
            long gaps = 0;
            var drift = 0;
            foreach (var item in _connections.Values)
            {
                resyncs += item.Resyncs;
                gaps += item.Gaps;
                if (Math.Abs(item.DriftPpm) > Math.Abs(drift))
                {
                    drift = item.DriftPpm;
                }
            }

            if (Math.Abs(drift) >= 30)
            {
                line += $"，最大时钟差 {drift:+0;-0}ppm";
            }

            if (gaps > 0)
            {
                line += $"，缺数 {gaps} 次";
            }

            if (resyncs > 0)
            {
                line += $"，水位硬拉回 {resyncs} 次";
            }

            _log.Info("audio", line);
        }

        var changed = false;
        var config = _syncConfig;

        foreach (var input in _inputs.Values)
        {
            if (input.Kind != InputKind.AppTakeover)
            {
                continue;
            }

            var entry = config?.Inputs.FirstOrDefault(item => item.Id == input.InputId);
            var suspended = entry is not null &&
                            (entry.Disabled || (_suspendedInputs?.Contains(entry.Id) ?? false));
            if (suspended)
            {
                continue;
            }

            if (input.IsRunning && !_takeover.IsRootAlive(input.InputId))
            {
                input.StopForAppExit("应用已退出，已恢复原输出");
                _log.Info("takeover", $"「{input.Name}」已退出，采集停止并恢复原输出");
                changed = true;
            }
            else if (input.State == InputState.Faulted && !input.IsRunning)
            {
                // 采集线程报故障时不能在音频线程恢复路由，交给命令线程收尾。
                input.StopForAppExit(input.Error ?? "采集失败，已恢复原输出");
            }
            else if (input.IsRunning)
            {
                // 静音自动暂停已停用：在部分设备布局（应用渲染到中转设备以外）下，
                // 会话探测判不出恢复，会把正在放音的应用一直停在暂停态（表现为没声音）。
                // 现在只保留「没有连接就 park」这一条省资源的规则。
                _silentTicks.Remove(input.InputId);
                RecoverStalledCapture(input);
            }
            else if (!input.IsRunning &&
                     _takeover.RootProcessId(input.InputId) is null &&
                     entry?.ProcessPath is { } path &&
                     _takeover.IsApplicationRunning(path))
            {
                // 应用被重启过（原来的根进程没了，改道关系已回收）：直接重新接管，
                // 采集拿不到数据时会由上面的静音规则再暂停，不需要额外的会话查询。
                input.EnsureStarted();
                if (input.IsRunning)
                {
                    _log.Info("takeover", $"「{input.Name}」重新运行，已恢复采集");
                    changed = true;
                }
            }
        }

        if (changed)
        {
            TopologyChanged?.Invoke();
        }
    }

    /// <summary>
    /// 进程回环偶尔会「采集起来了但一直没有数据」（应用在采集激活之后才建流，或流被重建）。
    /// 应用确实在放音、却连续十几秒一帧都没拿到时重启一次采集，否则这条输入会一直静音，
    /// 表现就是「打开应用没声音、采集不到」。
    /// </summary>
    private void RecoverStalledCapture(InputRuntime input)
    {
        var frames = input.CapturedFrames;
        var advanced = !_capturedFrames.TryGetValue(input.InputId, out var previous) || frames > previous;
        _capturedFrames[input.InputId] = frames;
        if (advanced)
        {
            _stallTicks.Remove(input.InputId);
            return;
        }

        var ticks = _stallTicks.TryGetValue(input.InputId, out var count) ? count + 1 : 1;
        _stallTicks[input.InputId] = ticks;
        if (ticks < StallTicksBeforeRestart)
        {
            return;
        }

        if (_stallRestartAt.TryGetValue(input.InputId, out var restartedAt) &&
            restartedAt != 0 &&
            Environment.TickCount64 - restartedAt < StallRestartCooldownMilliseconds)
        {
            return;
        }

        // 应用本来就没在放音（暂停、待机）时不要动它，免得和应用自己的节奏打架。
        // 注意这里看的是「这个应用有没有进程在出声」而不是当初选的根进程：
        // 浏览器、短视频的主进程和真正出声的子进程不是同一个，按根进程判断会一直判成没在放音。
        if (string.IsNullOrWhiteSpace(input.ProcessPath) || !IsApplicationPlaying(input.ProcessPath))
        {
            return;
        }

        _stallTicks.Remove(input.InputId);
        _stallRestartAt[input.InputId] = Environment.TickCount64;
        _log.Info("input", $"「{input.Name}」连续 {ticks} 秒没有采到数据，重启采集");
        input.Stop();
        input.EnsureStarted();
    }

    /// <summary>
    /// 这个应用（按进程路径）当前是否有进程在放音。会话枚举一次管所有输入、1 秒内复用，
    /// 别每条输入各扫一遍——全端点扫会话是 Audiosrv 侧实打实的开销。
    /// </summary>
    private bool IsApplicationPlaying(string processPath)
    {
        if (_playingApps is null || Environment.TickCount64 - _playingAppsAt > 1000)
        {
            _playingApps = AppSessionCatalog.List();
            _playingAppsAt = Environment.TickCount64;
        }

        foreach (var session in _playingApps)
        {
            if (session.IsPlaying && string.Equals(session.ProcessPath, processPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Key(string inputId, string outputId) => inputId + "|" + outputId;
    /// <summary>
    /// 运行时的采集目标是否已与配置不一致：回环输入跟随的系统默认设备换了，
    /// 或应用接管的改道方式（中转设备 / 不阻止软件输出）改了。都只能靠重建运行时生效。
    /// </summary>
    private static bool NeedsRebuild(InputRuntime runtime, InputConfig input)
    {
        if (input.Kind == InputKind.AppTakeover)
        {
            var relay = input.KeepDefaultOutput ? null : input.RelayDeviceId;
            return !string.Equals(runtime.RelayDeviceId, relay, StringComparison.OrdinalIgnoreCase);
        }

        return !string.Equals(runtime.SystemDeviceId, input.DeviceId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 暂停的应用采集要尽快恢复：缓存设备后单次探测约 0.1 ms，100 ms 一拍即可
    /// （每次探测都会让 Audiosrv 枚举一次会话，不能再密）。
    /// </summary>
    private void EnsurePauseProbe()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _pauseProbe ??= new Timer(_ => PauseProbeTick(), null, Timeout.Infinite, Timeout.Infinite);
        _pauseProbe.Change(PauseProbeMilliseconds, PauseProbeMilliseconds);
    }

    private void PauseProbeTick()
    {
        if (_pausedAppInputs.Count == 0)
        {
            // 没有暂停中的条目就把表停掉，别为空气每 100 ms 醒一次。
            _pauseProbe?.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _pauseProbeBusy, 1) != 0)
        {
            return;
        }

        _post(PauseProbeOnCommandThread);
    }

    private void PauseProbeOnCommandThread()
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _pausedAppInputs.Count == 0)
            {
                return;
            }

            var config = _syncConfig;
            var resumed = new List<string>();
            foreach (var item in _pausedAppInputs.ToArray())
            {
                if (!_inputs.TryGetValue(item.Key, out var runtime))
                {
                    _pausedAppInputs.Remove(item.Key);
                    continue;
                }

                if (runtime.IsRunning)
                {
                    _pausedAppInputs.Remove(item.Key);
                    continue;
                }

                var entry = config?.Inputs.FirstOrDefault(input => input.Id == item.Key);
                var relay = entry is null || entry.KeepDefaultOutput ? null : entry.RelayDeviceId;
                if (!AppSessionCatalog.IsProcessPlaying(item.Value, relay))
                {
                    continue;
                }

                runtime.EnsureStarted();
                if (runtime.IsRunning)
                {
                    _pausedAppInputs.Remove(item.Key);
                    _silentTicks[item.Key] = 0;
                    resumed.Add(runtime.Name);
                }
            }

            if (resumed.Count > 0)
            {
                _log.Info("takeover", $"「{string.Join("」「", resumed)}」重新发声，已恢复采集");
                TopologyChanged?.Invoke();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _pauseProbeBusy, 0);
        }
    }

    /// <summary>按进程路径判断该应用当前是否在出声（会话状态为 Active）。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _watchdog.Dispose();
        var pauseProbe = _pauseProbe;
        _pauseProbe = null;
        pauseProbe?.Dispose();
        foreach (var input in _inputs.Values)
        {
            input.Dispose();
        }

        foreach (var output in _outputs.Values)
        {
            output.Dispose();
        }

        _inputs.Clear();
        _outputs.Clear();
        _connections.Clear();
        _takeover.Dispose();
        Volatile.Write(ref _meterTargets, MeterTargets.Empty);
    }

    private sealed record MeterEntry(string Id, LevelMeter? Meter);

    private sealed record ConnectionMeterEntry(string InputId, string OutputId, LevelMeter Meter);

    private sealed record MeterTargets(
        MeterEntry[] Inputs,
        MeterEntry[] Outputs,
        ConnectionMeterEntry[] Connections)
    {
        public static MeterTargets Empty { get; } = new(
            Array.Empty<MeterEntry>(),
            Array.Empty<MeterEntry>(),
            Array.Empty<ConnectionMeterEntry>());
    }
}
