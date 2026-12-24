using System.Threading.Channels;
using MixLoom.Engine.AppRouting;
using MixLoom.Engine.AudioDevices;
using MixLoom.Engine.AudioGraph;
using MixLoom.Engine.Config;
using MixLoom.Engine.Contracts;
using MixLoom.Engine.Diagnostics;
using MixLoom.Engine.Graph;
using MixLoom.Engine.Plugins;

namespace MixLoom.Engine;

/// <summary>
/// 单串行命令线程。所有会碰设备、改拓扑、做接管、写配置的操作都排进同一个队列，
/// 这样既没有"持锁做设备枚举"，也不存在两个操作同时改拓扑。
/// </summary>
public sealed class EngineHost : IAudioEngine
{
    private readonly EngineLog _log;
    private readonly GraphConfigStore _configStore;
    private readonly AudioRuntime _runtime;
    private readonly ActivityTracker _activity;
    private readonly GraphService _graph;
    private readonly PluginRegistry _plugins;
    private readonly DefaultDeviceLock _deviceLock;
    private readonly Channel<Action> _queue = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly Thread _commandThread;
    private readonly System.Threading.Timer _tick;
    private GraphSnapshot _snapshot = GraphSnapshot.Empty;
    private int _tickCount;
    private int _automationBusy;
    private int _deviceRefreshBusy;
    private long _deviceRefreshAt;
    private int _disposed;

    public EngineHost(EngineLog log, string configPath)
    {
        _log = log;
        _configStore = new GraphConfigStore(configPath, log);

        var directory = Path.GetDirectoryName(configPath);
        var recovery = new RecoveryStore(
            Path.Combine(string.IsNullOrEmpty(directory) ? "." : directory, "recovery.json"),
            log);
        _runtime = new AudioRuntime(log, recovery, Post);
        _activity = new ActivityTracker();
        _graph = new GraphService(log, _configStore, _runtime, _activity);
        _snapshot = _graph.Current;
        // 应用退出/重新打开由看门狗发现，这里负责把状态变化推给界面。
        _runtime.TopologyChanged = () => Publish(_graph.Rebuild());
        _deviceLock = new DefaultDeviceLock(log, Post);
        _deviceLock.DefaultChanged = DeviceDefaultChanged;

        // 插件是可选增强：配置开关在 graph.json 里，停用或降级都不影响音频图。
        _plugins = new PluginRegistry(log, _graph.PluginEnabledIds, _graph.SetPluginEnabled);

        _commandThread = new Thread(CommandLoop)
        {
            IsBackground = true,
            Name = "MixLoom Engine Commands"
        };

        // MMDeviceEnumerator 与进程回环激活都要求 MTA。
        _commandThread.SetApartmentState(ApartmentState.MTA);
        _commandThread.Start();

        // 先恢复上次遗留的改道记录，再按配置把音频拉起来。
        _queue.Writer.TryWrite(Startup);

        // 500 ms 节拍：活跃度统计、默认设备锁定、自动化；全部在命令线程上跑。
        _tick = new System.Threading.Timer(_ => Post(TickOnCommandThread), null, 500, 500);
    }

    public GraphSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public MeterSample CaptureMeters() => _runtime.CaptureMeters(Volatile.Read(ref _snapshot).Version);

    public event EventHandler<EngineEvent>? Event;

    private void Post(Action action) => _queue.Writer.TryWrite(action);

    private void Startup()
    {
        // 插件先起来（只拉起自己的后台线程），失败不影响后面的音频恢复。
        _plugins.StartEnabled();

        try
        {
            _deviceLock.Initialize();
        }
        catch (Exception ex)
        {
            _log.Warn("devices", $"默认设备锁定初始化失败：{ex.Message}");
        }

        try
        {
            _runtime.RestorePendingTakeovers();
        }
        catch (Exception ex)
        {
            _log.Error("engine", "启动时恢复应用路由失败", ex);
        }

        try
        {
            Publish(_graph.Refresh());
        }
        catch (Exception ex)
        {
            // 启动阶段任何一个设备或应用异常都不能让命令线程退出。
            _log.Error("engine", "启动时拉起音频失败", ex);
            Publish(_graph.Current);
        }

        SyncDeviceLocks();
    }

    /// <summary>命令队列的 500 ms 节拍：活跃度、默认设备锁定、自动化都在命令线程上跑。</summary>
    private void TickOnCommandThread()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var tick = ++_tickCount;
        var now = DateTimeOffset.Now;
        _activity.Update(_runtime.CaptureMeters(Volatile.Read(ref _snapshot).Version), now);
        if (_activity.AnyActiveChanged)
        {
            // 活跃度变化只影响排序字段，低频推一次；持续出声不会反复重建界面。
            Publish(_graph.Rebuild());
        }

        // 事件通知负责及时纠偏；这里是兜底节奏，6 秒一次就够。
        // 每次 Apply 都要读默认端点（Audiosrv 查询），更密没有收益。
        if (_deviceLock.HasTargets && tick % 12 == 0)
        {
            _deviceLock.Apply();
        }

        if (tick % 10 == 0 && _graph.AutomationEnabled && Interlocked.CompareExchange(ref _automationBusy, 1, 0) == 0)
        {
            // 端点枚举与应用会话枚举要几百毫秒到几秒，必须在命令线程之外做，
            // 否则拖音量这类实时命令会排队等它跑完（表现为忽快忽慢）。
            Task.Run(() =>
            {
                DeviceDescriptor[] render;
                DeviceDescriptor[] capture;
                AppSession[] sessions;
                try
                {
                    render = DeviceCatalog.List(AudioFlow.Render);
                    capture = DeviceCatalog.List(AudioFlow.Capture);
                    sessions = AppSessionCatalog.List();
                }
                catch (Exception ex)
                {
                    Interlocked.Exchange(ref _automationBusy, 0);
                    _log.Warn("settings", $"自动化枚举失败：{ex.Message}");
                    return;
                }

                Post(() => ApplyAutomation(render, capture, sessions));
            });
        }
    }

    /// <summary>命令线程上只做内存比对与配置变更，枚举结果已在后台取好。</summary>
    private void ApplyAutomation(DeviceDescriptor[] render, DeviceDescriptor[] capture, AppSession[] sessions)
    {
        try
        {
            var snapshot = _graph.AutomationTick(render, capture, sessions);
            if (snapshot is not null)
            {
                Publish(snapshot);
            }
        }
        catch (Exception ex)
        {
            _log.Warn("settings", $"自动化检查失败：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _automationBusy, 0);
        }
    }

    private void SyncDeviceLocks()
    {
        var targets = _graph.DeviceLockTargets;
        _deviceLock.SetTargets(targets.OutputDeviceId, targets.InputDeviceId);
    }

    /// <summary>
    /// 用户在 Windows 或别的软件里切换了系统默认设备：重新枚举端点并发布快照，
    /// 让界面上的「系统默认」标记、跟随默认的回环输入立刻跟上，不用手动重新扫描。
    /// 枚举要一两秒，放后台做；1 秒内多次变化只刷一次。
    /// </summary>
    private void DeviceDefaultChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Environment.TickCount64 - Interlocked.Read(ref _deviceRefreshAt) < 1000)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _deviceRefreshBusy, 1, 0) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _deviceRefreshAt, Environment.TickCount64);
        Task.Run(() =>
        {
            DeviceDescriptor[] render;
            DeviceDescriptor[] capture;
            try
            {
                render = DeviceCatalog.List(AudioFlow.Render);
                capture = DeviceCatalog.List(AudioFlow.Capture);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _deviceRefreshBusy, 0);
                _log.Warn("devices", $"默认设备变化后重新枚举失败：{ex.Message}");
                return;
            }

            Post(() => ApplyDefaultDeviceRefresh(render, capture));
        });
    }

    private void ApplyDefaultDeviceRefresh(DeviceDescriptor[] render, DeviceDescriptor[] capture)
    {
        try
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                Publish(_graph.Refresh(render, capture));
            }
        }
        catch (Exception ex)
        {
            _log.Warn("devices", $"默认设备变化后刷新音频图失败：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _deviceRefreshBusy, 0);
        }
    }

    public Task PingAsync() => InvokeAsync("ping", () =>
    {
        _log.Info("engine", "ping");
        return true;
    });

    public Task<DeviceDescriptor[]> ListDevicesAsync(AudioFlow flow) =>
        // 端点枚举要一两秒，不能占命令线程，否则拖音量会被它堵住。
        Task.Run<DeviceDescriptor[]>(() =>
        {
            var devices = DeviceCatalog.List(flow);
            _log.Info("devices", $"{flow} 端点 {devices.Length} 个");
            return devices;
        });

    public Task<AppSession[]> ListAppSessionsAsync() =>
        InvokeAsync("listApps", () =>
        {
            var sessions = AppSessionCatalog.List();
            _log.Info("apps", $"正在使用音频的应用 {sessions.Length} 个");
            return sessions;
        });

    public Task<GraphSnapshot> RefreshSnapshotAsync() => InvokeAsync("snapshot", () => _graph.Current);

    public async Task<GraphSnapshot> ScanAsync()
    {
        // 枚举放后台，命令线程只做内存应用与链路对齐。
        var (render, capture) = await Task.Run(() => (
            DeviceCatalog.List(AudioFlow.Render),
            DeviceCatalog.List(AudioFlow.Capture))).ConfigureAwait(false);

        return await InvokeAsync("scan", () => _graph.Refresh(render, capture)).ConfigureAwait(false);
    }

    public Task<GraphSnapshot> AddInputAsync(
        InputKind kind,
        string? deviceId,
        string? processPath,
        string? relayDeviceId = null) =>
        MutateAsync("addInput", () => _graph.AddInput(kind, deviceId, processPath, relayDeviceId));

    public Task<GraphSnapshot> AddAllInputsAsync(InputKind? kind) =>
        MutateAsync("addAllInputs", () => _graph.AddAllInputs(kind));

    public Task<GraphSnapshot> RemoveInputAsync(string inputId) =>
        MutateAsync("removeInput", () => _graph.RemoveInput(inputId));

    public Task<GraphSnapshot> UpdateInputAsync(string inputId, EndpointPatch patch) =>
        MutateQuietAsync("updateInput", () => _graph.UpdateInput(inputId, patch));

    public Task<GraphSnapshot> AddOutputAsync(string deviceId) =>
        MutateAsync("addOutput", () => _graph.AddOutput(deviceId));

    public Task<GraphSnapshot> AddAllOutputsAsync() =>
        MutateAsync("addAllOutputs", _graph.AddAllOutputs);

    public Task<GraphSnapshot> RemoveOutputAsync(string outputId) =>
        MutateAsync("removeOutput", () => _graph.RemoveOutput(outputId));

    public Task<GraphSnapshot> UpdateOutputAsync(string outputId, EndpointPatch patch) =>
        MutateQuietAsync("updateOutput", () => _graph.UpdateOutput(outputId, patch));

    public Task<GraphSnapshot> ConnectAsync(string inputId, string outputId) =>
        MutateAsync("connect", () => _graph.Connect(inputId, outputId));

    public Task<GraphSnapshot> DisconnectAsync(string inputId, string outputId) =>
        MutateAsync("disconnect", () => _graph.Disconnect(inputId, outputId));

    public Task<GraphSnapshot> UpdateConnectionAsync(string inputId, string outputId, EndpointPatch patch) =>
        MutateQuietAsync("updateConnection", () => _graph.UpdateConnection(inputId, outputId, patch));

    public Task<ProcessorDescriptor[]> ListProcessorsAsync() =>
        InvokeAsync("processors", _graph.ListProcessors);

    public Task<GraphSnapshot> AddProcessorAsync(
        string? scope,
        string? inputId,
        string? outputId,
        string kind,
        IReadOnlyDictionary<string, double>? parameters,
        int? index = null) =>
        MutateAsync("addProcessor", () => _graph.AddProcessor(scope, inputId, outputId, kind, parameters, index));

    public Task<GraphSnapshot> UpdateProcessorAsync(
        string? scope,
        string? inputId,
        string? outputId,
        string processorId,
        bool? enabled,
        IReadOnlyDictionary<string, double>? parameters) =>
        MutateAsync(
            "updateProcessor",
            () => _graph.UpdateProcessor(scope, inputId, outputId, processorId, enabled, parameters));

    public Task<GraphSnapshot> RemoveProcessorAsync(
        string? scope,
        string? inputId,
        string? outputId,
        string processorId) =>
        MutateAsync("removeProcessor", () => _graph.RemoveProcessor(scope, inputId, outputId, processorId));

    public Task<GraphSnapshot> MoveProcessorAsync(
        string? scope,
        string? inputId,
        string? outputId,
        string processorId,
        int index) =>
        MutateAsync("moveProcessor", () => _graph.MoveProcessor(scope, inputId, outputId, processorId, index));

    public Task<GraphSnapshot> StopAllAsync() => MutateAsync("stopAll", _graph.StopAll);

    public Task<GraphSnapshot> ResetConfigAsync() => MutateAsync("resetConfig", ResetConfigOnCommandThread);

    /// <summary>
    /// 重置前先解除默认设备锁定，避免清空设置的过程中锁定逻辑反复把系统默认端点改回去；
    /// 重置失败时把锁定目标放回原位。
    /// </summary>
    private GraphSnapshot ResetConfigOnCommandThread()
    {
        var previous = _graph.DeviceLockTargets;
        _deviceLock.SetTargets(null, null);
        try
        {
            var snapshot = _graph.ResetConfig();
            SyncDeviceLocks();
            return snapshot;
        }
        catch
        {
            _deviceLock.SetTargets(previous.OutputDeviceId, previous.InputDeviceId);
            throw;
        }
    }

    public Task<EngineSettings> GetSettingsAsync() => InvokeAsync("settings", _graph.GetSettings);

    public Task<EngineSettings> UpdateSettingsAsync(SettingsPatch patch) =>
        InvokeAsync("updateSettings", () =>
        {
            var settings = _graph.UpdateSettings(patch);
            SyncDeviceLocks();
            _deviceLock.Apply();
            return settings;
        });

    public Task<PluginDescriptor[]> ListPluginsAsync() =>
        InvokeAsync("plugins", () => _plugins.Descriptors.ToArray());

    public Task<PluginDescriptor[]> SetPluginEnabledAsync(string id, bool enabled) =>
        InvokeAsync("setPlugin", () => _plugins.SetEnabled(id, enabled).ToArray());

    /// <summary>发布新快照并通知订阅者。只能由命令线程调用。</summary>
    public void Publish(GraphSnapshot snapshot)
    {
        Volatile.Write(ref _snapshot, snapshot);
        Event?.Invoke(this, new EngineEvent("topology", "debug", $"拓扑版本 {snapshot.Version}"));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _log.Info("engine", "正在关闭命令线程");
        _tick.Dispose();
        // 退出前必须在命令线程上停设备并恢复应用原输出，否则应用会一直停在中转设备上。
        _queue.Writer.TryWrite(() =>
        {
            try
            {
                _deviceLock.Dispose();
                _graph.Shutdown();
            }
            catch (Exception ex)
            {
                _log.Error("engine", "关闭音频失败", ex);
            }
        });
        _queue.Writer.TryComplete();

        if (!_commandThread.Join(TimeSpan.FromSeconds(5)))
        {
            _log.Warn("engine", "命令线程未在 5 秒内退出");
        }

        // 兜底：命令线程若已异常退出，排队的关闭动作不会执行；关闭路径是幂等的。
        try
        {
            _deviceLock.Dispose();
            _graph.Shutdown();
        }
        catch (Exception ex)
        {
            _log.Error("engine", "兜底关闭音频失败", ex);
        }

        _plugins.Dispose();
        _configStore.Dispose();
        await Task.CompletedTask;
    }

    private Task<GraphSnapshot> MutateAsync(string name, Func<GraphSnapshot> work) =>
        InvokeAsync(name, () =>
        {
            var snapshot = work();
            Publish(snapshot);
            return snapshot;
        });

    /// <summary>
    /// 只推进内部快照、不推 topology：音量类连续命令的新状态由 commandResult 带回，
    /// 再推一次会和拖动手势叠成几十条重绘。结构变化仍走 <see cref="MutateAsync"/>。
    /// </summary>
    private Task<GraphSnapshot> MutateQuietAsync(string name, Func<GraphSnapshot> work) =>
        InvokeAsync(name, () =>
        {
            var snapshot = work();
            Volatile.Write(ref _snapshot, snapshot);
            return snapshot;
        });

    private Task<T> InvokeAsync<T>(string name, Func<T> work)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromException<T>(new ObjectDisposedException(nameof(EngineHost)));
        }

        var queuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(() =>
            {
                var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    var result = work();
                    tcs.TrySetResult(result);

                    // 慢命令留证据：超过 100 ms 说明队列被慢活占住或命令本身太重。
                    var total = ElapsedMs(queuedAt);
                    if (total >= 100)
                    {
                        _log.Warn(
                            "engine",
                            $"命令 {name} 耗时 {total}ms（排队 {ElapsedMs(queuedAt, startedAt)}ms，执行 {ElapsedMs(startedAt)}ms）");
                    }
                }
                catch (Exception ex)
                {
                    _log.Error("engine", $"命令 {name} 失败", ex);
                    tcs.TrySetException(ex);
                }
            }))
        {
            tcs.TrySetException(new ObjectDisposedException(nameof(EngineHost)));
        }

        return tcs.Task;
    }

    private static long ElapsedMs(long since) =>
        (long)System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalMilliseconds;

    private static long ElapsedMs(long since, long until) =>
        (long)System.Diagnostics.Stopwatch.GetElapsedTime(since, until).TotalMilliseconds;

    private void CommandLoop()
    {
        _log.Info("engine", "命令线程已启动");
        try
        {
            while (_queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (_queue.Reader.TryRead(out var action))
                {
                    action();
                }
            }
        }
        catch (Exception ex)
        {
            _log.Error("engine", "命令线程异常退出", ex);
        }

        _log.Info("engine", "命令线程已退出");
    }
}
