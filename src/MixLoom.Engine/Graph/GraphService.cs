using MixLoom.Engine.AudioDevices;
using MixLoom.Engine.AudioGraph;
using MixLoom.Engine.Config;
using MixLoom.Engine.Contracts;
using MixLoom.Engine.Diagnostics;
using MixLoom.Engine.Processing;

namespace MixLoom.Engine.Graph;

/// <summary>
/// 路由图的配置态：谁在输入、谁在输出、谁连到谁。全部在命令线程上读写，
/// 每次改动都产出新的不可变快照，并把配置交给防抖写入器。
/// 音频运行态由 <see cref="AudioRuntime"/> 负责，这里只负责把配置对齐过去并投影成快照。
/// </summary>
internal sealed class GraphService
{
    private const float MaxGain = 4f;

    private readonly EngineLog _log;
    private readonly GraphConfigStore _store;
    private readonly AudioRuntime _runtime;
    private readonly ActivityTracker _activity;
    private readonly GraphConfig _config;
    private readonly Dictionary<string, DeviceDescriptor> _render = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DeviceDescriptor> _capture = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _suspendedTakeovers = new(StringComparer.Ordinal);

    private long _version;

    public GraphService(EngineLog log, GraphConfigStore store, AudioRuntime runtime, ActivityTracker activity)
    {
        _log = log;
        _store = store;
        _runtime = runtime;
        _activity = activity;
        _config = store.Load();
    }

    public string ConfigPath => _store.FilePath;

    public GraphSnapshot Current => Build(_version);

    /// <summary>两个自动化开关都关着时不必每 5 秒枚举设备与应用会话（每次几百毫秒）。</summary>
    public bool AutomationEnabled =>
        _config.Settings.AutoAttachApps || _config.Settings.AutoAddEndpoints;

    /// <summary>按当前运行态重建快照并递增版本号（活跃度变化推送用，实时长对齐）。</summary>
    public GraphSnapshot Rebuild() => Build(++_version);

    public GraphSnapshot Refresh() =>
        Refresh(DeviceCatalog.List(AudioFlow.Render), DeviceCatalog.List(AudioFlow.Capture));

    /// <summary>端点已在后台枚举好时直接应用，避免命令线程做设备枚举。</summary>
    public GraphSnapshot Refresh(DeviceDescriptor[] render, DeviceDescriptor[] capture)
    {
        ApplyDevices(render, capture);
        _runtime.Sync(_config, _suspendedTakeovers);
        return Build(++_version);
    }

    public GraphSnapshot AddInput(InputKind kind, string? deviceId, string? processPath, string? relayDeviceId)
    {
        RefreshDevices();
        var normalizedDeviceId = deviceId?.Trim();
        var normalizedPath = processPath?.Trim();
        string? relayId = null;
        var followDefault = false;

        string name;
        switch (kind)
        {
            case InputKind.Microphone:
            {
                var device = RequireCapture(normalizedDeviceId);
                if (_config.Inputs.Any(item =>
                        item.Kind == InputKind.Microphone &&
                        string.Equals(item.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException($"麦克风「{device.Name}」已在输入列表中");
                }

                name = device.Name;
                normalizedDeviceId = device.Id;
                break;
            }

            case InputKind.DeviceLoopback:
            {
                // 不指定端点表示「监听系统默认播放设备」：默认设备一变就自动跟过去。
                followDefault = string.IsNullOrWhiteSpace(normalizedDeviceId);
                if (followDefault &&
                    _config.Inputs.Any(item => item.Kind == InputKind.DeviceLoopback && item.FollowDefaultOutput))
                {
                    throw new InvalidOperationException("已经在监听系统默认播放设备");
                }

                var device = followDefault
                    ? _render.Values.FirstOrDefault(item => item.IsDefault)
                      ?? throw new InvalidOperationException("没有可用的系统默认播放设备")
                    : RequireRender(normalizedDeviceId);
                if (!followDefault && _config.Inputs.Any(item =>
                        item.Kind == InputKind.DeviceLoopback &&
                        string.Equals(item.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException($"设备「{device.Name}」的回环已在输入列表中");
                }

                name = device.Name;
                normalizedDeviceId = device.Id;
                break;
            }

            case InputKind.AppTakeover:
            {
                if (string.IsNullOrWhiteSpace(normalizedPath))
                {
                    throw new InvalidOperationException("没有指定应用路径");
                }

                if (!File.Exists(normalizedPath))
                {
                    throw new InvalidOperationException("应用路径不存在");
                }

                if (_config.Inputs.Any(item =>
                        item.Kind == InputKind.AppTakeover &&
                        string.Equals(item.ProcessPath, normalizedPath, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException("该应用已在输入列表中");
                }

                relayId = ResolveRelayDevice(relayDeviceId);
                name = AppSessionCatalog.DescribeProcess(normalizedPath);
                break;
            }

            default:
                throw new InvalidOperationException($"不支持的输入类型：{kind}");
        }

        _config.Inputs.Add(new InputConfig
        {
            Id = NextId("in"),
            Kind = kind,
            Name = name,
            DeviceId = kind == InputKind.AppTakeover ? null : normalizedDeviceId,
            ProcessPath = kind == InputKind.AppTakeover ? normalizedPath : null,
            RelayDeviceId = relayId,
            FollowDefaultOutput = followDefault
        });

        _log.Info("graph", $"新增输入 {kind} {name}");
        return Commit();
    }

    public GraphSnapshot RemoveInput(string inputId)
    {
        var input = RequireInput(inputId);
        _config.Inputs.Remove(input);
        _suspendedTakeovers.Remove(inputId);
        var removed = _config.Connections.RemoveAll(item => item.InputId == input.Id);
        _log.Info("graph", $"移除输入 {input.Name}，同时断开 {removed} 条连接");
        return Commit();
    }

    /// <summary>
    /// 批量补齐输入。kind 为 null 表示麦克风与应用接管两类；扬声器监听只能由用户手动添加，
    /// 自动流程永不创建 deviceLoopback 条目，因此 "all"/"loopback" 都不会产出监听。
    /// </summary>
    public GraphSnapshot AddAllInputs(InputKind? kind)
    {
        RefreshDevices();
        var added = 0;

        if (kind is null or InputKind.Microphone)
        {
            foreach (var device in _capture.Values)
            {
                if (_config.Inputs.Any(item =>
                        item.Kind == InputKind.Microphone &&
                        string.Equals(item.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                _config.Inputs.Add(new InputConfig
                {
                    Id = NextId("in"),
                    Kind = InputKind.Microphone,
                    Name = device.Name,
                    DeviceId = device.Id
                });
                added++;
            }
        }

        if (kind is null or InputKind.AppTakeover)
        {
            foreach (var session in AppSessionCatalog.List())
            {
                if (_config.Inputs.Any(item =>
                        item.Kind == InputKind.AppTakeover &&
                        string.Equals(item.ProcessPath, session.ProcessPath, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                _config.Inputs.Add(new InputConfig
                {
                    Id = NextId("in"),
                    Kind = InputKind.AppTakeover,
                    Name = session.Name,
                    ProcessPath = session.ProcessPath,
                    RelayDeviceId = ResolveRelayDevice(null)
                });
                added++;
            }
        }

        if (added == 0)
        {
            return Build(_version);
        }

        _log.Info("graph", $"批量添加输入 {added} 个");
        return Commit();
    }

    /// <summary>批量补齐输出：所有尚未添加的播放端点。</summary>
    public GraphSnapshot AddAllOutputs()
    {
        RefreshDevices();
        var added = 0;

        foreach (var device in _render.Values)
        {
            if (_config.Outputs.Any(item =>
                    string.Equals(item.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _config.Outputs.Add(new OutputConfig
            {
                Id = NextId("out"),
                DeviceId = device.Id,
                Name = device.Name
            });
            added++;
        }

        if (added == 0)
        {
            return Build(_version);
        }

        _log.Info("graph", $"批量添加输出 {added} 个");
        return Commit();
    }

    public GraphSnapshot UpdateInput(string inputId, EndpointPatch patch)
    {
        var input = RequireInput(inputId);
        Apply(input, patch);
        // 用户重新启用被 stopAll 暂停的接管输入，下一轮同步才会重新改道。
        if (patch.Disabled == false && _suspendedTakeovers.Remove(inputId))
        {
            _log.Info("graph", $"重新启用应用接管：{input.Name}");
        }

        if (IsLevelOnly(patch))
        {
            _runtime.ConfigureInputLevel(input.Id, input.Gain, input.Muted);
            return CommitLevels();
        }

        return Commit();
    }

    public GraphSnapshot AddOutput(string? deviceId)
    {
        RefreshDevices();
        var device = RequireRender(deviceId);
        if (_config.Outputs.Any(item => string.Equals(item.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"播放设备「{device.Name}」已在输出列表中");
        }

        _config.Outputs.Add(new OutputConfig
        {
            Id = NextId("out"),
            DeviceId = device.Id,
            Name = device.Name
        });

        _log.Info("graph", $"新增输出 {device.Name}");
        return Commit();
    }

    public GraphSnapshot RemoveOutput(string outputId)
    {
        var output = RequireOutput(outputId);
        _config.Outputs.Remove(output);
        var removed = _config.Connections.RemoveAll(item => item.OutputId == output.Id);
        _log.Info("graph", $"移除输出 {output.Name}，同时断开 {removed} 条连接");
        return Commit();
    }

    public GraphSnapshot UpdateOutput(string outputId, EndpointPatch patch)
    {
        var output = RequireOutput(outputId);
        Apply(output, patch);
        if (IsLevelOnly(patch))
        {
            _runtime.ConfigureOutputLevel(output.Id, output.Gain, output.Muted);
            return CommitLevels();
        }

        return Commit();
    }

    public GraphSnapshot Connect(string inputId, string outputId)
    {
        var input = RequireInput(inputId);
        var output = RequireOutput(outputId);
        if (input.Kind == InputKind.AppTakeover &&
            !string.IsNullOrWhiteSpace(input.RelayDeviceId) &&
            string.Equals(input.RelayDeviceId, output.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("接管输入不能连接到它自己的中转设备");
        }

        _suspendedTakeovers.Remove(inputId);
        if (_config.Connections.Any(item => item.InputId == inputId && item.OutputId == outputId))
        {
            return Build(_version);
        }

        // 用户手动连线即视为接管：之后自动化不再替他补线。
        input.AutoAttached = true;
        _config.Connections.Add(new ConnectionConfig { InputId = inputId, OutputId = outputId });
        _log.Info("graph", $"连接 {input.Name} → {output.Name}");
        return Commit();
    }

    public GraphSnapshot Disconnect(string inputId, string outputId)
    {
        var input = _config.Inputs.FirstOrDefault(item => item.Id == inputId);
        var removed = _config.Connections.RemoveAll(item =>
            item.InputId == inputId && item.OutputId == outputId);
        if (removed == 0)
        {
            return Build(_version);
        }

        // 手动断开之后，自动化不再把这条连接加回来。
        if (input is not null)
        {
            input.AutoAttached = true;
        }

        return Commit();
    }

    public GraphSnapshot UpdateConnection(string inputId, string outputId, EndpointPatch patch)
    {
        var connection = _config.Connections.FirstOrDefault(item =>
                             item.InputId == inputId && item.OutputId == outputId)
                         ?? throw new InvalidOperationException("连接不存在");

        if (patch.Gain is { } gain)
        {
            connection.Gain = Math.Clamp(gain, 0f, MaxGain);
        }

        if (patch.Muted is { } muted)
        {
            connection.Muted = muted;
        }

        if (IsLevelOnly(patch))
        {
            _runtime.ConfigureConnectionLevel(connection.InputId, connection.OutputId, connection.Gain, connection.Muted);
            return CommitLevels();
        }

        return Commit();
    }

    /// <summary>内置处理模块目录：界面据此生成处理链编辑器，不得硬编码模块列表。</summary>
    public ProcessorDescriptor[] ListProcessors() => ProcessorCatalog.Descriptors.ToArray();

    /// <summary>在一个固定位置的处理链末尾（或指定序号）插入模块。</summary>
    public GraphSnapshot AddProcessor(
        string? scope,
        string? inputId,
        string? outputId,
        string kind,
        IReadOnlyDictionary<string, double>? parameters,
        int? index)
    {
        var list = ResolveProcessors(scope, inputId, outputId);
        var normalizedKind = kind.Trim().ToLowerInvariant();
        var normalized = ProcessorCatalog.Normalize(normalizedKind, parameters)
                         ?? throw new InvalidOperationException($"无法识别的处理模块：{kind}");

        var processor = new ProcessorConfig
        {
            Id = NextId("pr"),
            Kind = normalizedKind,
            Params = normalized
        };

        var position = index is { } requested ? Math.Clamp(requested, 0, list.Count) : list.Count;
        list.Insert(position, processor);
        _log.Info("graph", $"处理链新增 {ProcessorCatalog.Name(normalizedKind)}，位置 {position}");
        return Commit();
    }

    public GraphSnapshot UpdateProcessor(
        string? scope,
        string? inputId,
        string? outputId,
        string processorId,
        bool? enabled,
        IReadOnlyDictionary<string, double>? parameters)
    {
        var list = ResolveProcessors(scope, inputId, outputId);
        var processor = list.FirstOrDefault(item => item.Id == processorId)
                        ?? throw new InvalidOperationException("处理模块不存在");

        if (enabled is { } flag)
        {
            processor.Enabled = flag;
        }

        if (parameters is not null)
        {
            var merged = new Dictionary<string, double>(processor.Params, StringComparer.Ordinal);
            foreach (var pair in parameters)
            {
                merged[pair.Key] = pair.Value;
            }

            processor.Params = ProcessorCatalog.Normalize(processor.Kind, merged) ?? processor.Params;
        }

        return Commit();
    }

    public GraphSnapshot RemoveProcessor(string? scope, string? inputId, string? outputId, string processorId)
    {
        var list = ResolveProcessors(scope, inputId, outputId);
        if (list.RemoveAll(item => item.Id == processorId) == 0)
        {
            throw new InvalidOperationException("处理模块不存在");
        }

        return Commit();
    }

    public GraphSnapshot MoveProcessor(
        string? scope,
        string? inputId,
        string? outputId,
        string processorId,
        int index)
    {
        var list = ResolveProcessors(scope, inputId, outputId);
        var position = list.FindIndex(item => item.Id == processorId);
        if (position < 0)
        {
            throw new InvalidOperationException("处理模块不存在");
        }

        var target = Math.Clamp(index, 0, list.Count - 1);
        if (target == position)
        {
            return Build(_version);
        }

        var processor = list[position];
        list.RemoveAt(position);
        list.Insert(target, processor);
        return Commit();
    }

    /// <summary>
    /// 定位处理链：scope 缺省时按传入的 id 推断（两个都给是连接，只给一个是输入/输出）。
    /// </summary>
    private List<ProcessorConfig> ResolveProcessors(string? scope, string? inputId, string? outputId)
    {
        var hasInput = !string.IsNullOrWhiteSpace(inputId);
        var hasOutput = !string.IsNullOrWhiteSpace(outputId);
        var normalized = string.IsNullOrWhiteSpace(scope)
            ? hasInput && hasOutput ? "connection" : hasInput ? "input" : hasOutput ? "output" : string.Empty
            : scope.Trim().ToLowerInvariant();

        switch (normalized)
        {
            case "input":
                return hasInput
                    ? RequireInput(inputId!).Processors
                    : throw new InvalidOperationException("没有指定 inputId");

            case "output":
                return hasOutput
                    ? RequireOutput(outputId!).Processors
                    : throw new InvalidOperationException("没有指定 outputId");

            case "connection":
            {
                if (!hasInput || !hasOutput)
                {
                    throw new InvalidOperationException("连接处理链需要同时指定 inputId 与 outputId");
                }

                var connection = _config.Connections.FirstOrDefault(item =>
                                     item.InputId == inputId && item.OutputId == outputId)
                                 ?? throw new InvalidOperationException("连接不存在");
                return connection.Processors;
            }

            default:
                throw new InvalidOperationException($"无法识别的处理链位置：{scope ?? "(空)"}");
        }
    }

    /// <summary>「全部停止并恢复」：断开全部连接，恢复被接管应用的原输出，并暂停这些输入，
    /// 直到用户重新连接或重新启用它们，避免下一轮同步立刻又改道回去。</summary>
    public GraphSnapshot StopAll()
    {
        var removed = _config.Connections.Count;
        _config.Connections.Clear();
        foreach (var input in _config.Inputs)
        {
            if (input.Kind == InputKind.AppTakeover)
            {
                _suspendedTakeovers.Add(input.Id);
                // 全部停止也是用户的明确意图，自动化不再补线。
                input.AutoAttached = true;
            }
        }

        _runtime.StopAppTakeovers();
        _log.Info("graph", $"全部停止：断开 {removed} 条连接，应用接管已恢复原输出");
        return Commit();
    }

    /// <summary>
    /// 「重置所有配置」：先断开全部连接（含连接处理链），再删除全部输入与输出（含各自处理链），
    /// 最后把设置恢复默认值。任何一步失败都整体回滚，不留下半完成状态；
    /// 插件启用状态不在重置范围内。只在命令线程调用。
    /// </summary>
    public GraphSnapshot ResetConfig()
    {
        var inputsBackup = new List<InputConfig>(_config.Inputs);
        var outputsBackup = new List<OutputConfig>(_config.Outputs);
        var connectionsBackup = new List<ConnectionConfig>(_config.Connections);
        var settingsBackup = _config.Settings;

        try
        {
            _config.Connections.Clear();
            _config.Inputs.Clear();
            _config.Outputs.Clear();
            _suspendedTakeovers.Clear();
            // 新实例即全部默认值：中转设备 null、四个开关 false、默认输出集合为空（回落到系统默认播放设备）。
            _config.Settings = new SettingsConfig();
            _store.Save(_config);
            _runtime.Sync(_config, _suspendedTakeovers);
        }
        catch (Exception ex)
        {
            _config.Connections = connectionsBackup;
            _config.Inputs = inputsBackup;
            _config.Outputs = outputsBackup;
            _config.Settings = settingsBackup;
            _store.Save(_config);
            try
            {
                _runtime.Sync(_config, _suspendedTakeovers);
            }
            catch (Exception restore)
            {
                _log.Error("graph", "重置回滚后重新同步音频失败", restore);
            }

            _log.Error("graph", "重置配置失败，已回滚", ex);
            throw new InvalidOperationException($"重置失败：{ex.Message}", ex);
        }

        _log.Info(
            "graph",
            $"已重置全部配置：断开 {connectionsBackup.Count} 条连接，删除 {inputsBackup.Count} 个输入、{outputsBackup.Count} 个输出");
        return Build(++_version);
    }

    public EngineSettings GetSettings()
    {
        var settings = _config.Settings;
        return new EngineSettings(
            settings.RelayDeviceId,
            settings.LockDefaultOutput,
            settings.LockDefaultInput,
            settings.AutoAttachApps,
            settings.AutoAddEndpoints,
            settings.DefaultOutputIds.ToArray());
    }

    /// <summary>默认设备锁定的当前目标；未开启锁定的方向为 null。</summary>
    public DeviceLockTargets DeviceLockTargets
    {
        get
        {
            var settings = _config.Settings;
            return new DeviceLockTargets(
                settings.LockDefaultOutput ? settings.LockedDefaultOutputId : null,
                settings.LockDefaultInput ? settings.LockedDefaultInputId : null);
        }
    }

    /// <summary>配置里启用的插件。老配置（没有 plugins 节点）按空启用集处理。</summary>
    public IReadOnlyList<string> PluginEnabledIds
    {
        get
        {
            _config.Plugins ??= new PluginsConfig();
            return _config.Plugins.Enabled.ToArray();
        }
    }

    public void SetPluginEnabled(string id, bool enabled)
    {
        _config.Plugins ??= new PluginsConfig();
        var list = _config.Plugins.Enabled;
        var exists = list.Any(item => string.Equals(item, id, StringComparison.OrdinalIgnoreCase));
        if (enabled && !exists)
        {
            list.Add(id);
        }
        else if (!enabled && exists)
        {
            list.RemoveAll(item => string.Equals(item, id, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            return;
        }

        _store.Save(_config);
        _log.Info("plugins", $"插件开关已保存：{id} = {enabled}");
    }

    /// <summary>设置的局部更新：null 表示这一项不改，其余按传入值整体生效。</summary>
    public EngineSettings UpdateSettings(SettingsPatch patch)
    {
        var settings = _config.Settings;
        var changed = false;

        if (patch.RelayDeviceId is not null)
        {
            RefreshDevices();
            var trimmed = patch.RelayDeviceId.Trim();
            settings.RelayDeviceId = trimmed.Length == 0 ? null : RequireRender(trimmed).Id;
            _log.Info("settings", $"全局中转设备：{settings.RelayDeviceId ?? "(未设置)"}");
            changed = true;
        }

        if (patch.DefaultOutputIds is not null)
        {
            RefreshDevices();
            settings.DefaultOutputIds = NormalizeDefaultOutputs(patch.DefaultOutputIds);
            _log.Info(
                "settings",
                settings.DefaultOutputIds.Count == 0
                    ? "默认输出设备：回落到系统默认播放设备"
                    : $"默认输出设备 {settings.DefaultOutputIds.Count} 个");
            changed = true;
        }

        if (patch.LockDefaultOutput is { } lockOutput)
        {
            RefreshDevices();
            settings.LockDefaultOutput = lockOutput;
            // 解锁时清空目标，下次开启重新跟随当时的系统默认设备，符合用户直觉。
            settings.LockedDefaultOutputId = lockOutput
                ? settings.LockedDefaultOutputId ?? _render.Values.FirstOrDefault(item => item.IsDefault)?.Id
                : null;
            _log.Info("settings", $"锁定系统默认播放设备：{lockOutput}");
            changed = true;
        }

        if (patch.LockDefaultInput is { } lockInput)
        {
            RefreshDevices();
            settings.LockDefaultInput = lockInput;
            settings.LockedDefaultInputId = lockInput
                ? settings.LockedDefaultInputId ?? _capture.Values.FirstOrDefault(item => item.IsDefault)?.Id
                : null;
            _log.Info("settings", $"锁定系统默认录音设备：{lockInput}");
            changed = true;
        }

        if (patch.AutoAttachApps is { } autoAttach)
        {
            settings.AutoAttachApps = autoAttach;
            _log.Info("settings", $"新应用自动接到默认输出：{autoAttach}");
            changed = true;
        }

        if (patch.AutoAddEndpoints is { } autoAdd)
        {
            settings.AutoAddEndpoints = autoAdd;
            _log.Info("settings", $"自动添加新输入输出：{autoAdd}");
            changed = true;
        }

        if (changed)
        {
            _store.Save(_config);
        }

        return GetSettings();
    }

    /// <summary>
    /// 默认输出集合是完整替换：去重、必须是在线端点，且非空时必须包含系统默认播放设备。
    /// 空集合表示回落到系统默认设备，因此不做"包含默认设备"的校验。
    /// </summary>
    private List<string> NormalizeDefaultOutputs(string[] requested)
    {
        var ids = new List<string>(requested.Length);
        foreach (var raw in requested)
        {
            var id = raw?.Trim();
            if (string.IsNullOrEmpty(id) ||
                ids.Any(existing => string.Equals(existing, id, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            ids.Add(RequireRender(id).Id);
        }

        if (ids.Count == 0)
        {
            return ids;
        }

        var systemDefault = _render.Values.FirstOrDefault(item => item.IsDefault);
        if (systemDefault is not null &&
            !ids.Any(id => string.Equals(id, systemDefault.Id, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"默认输出设备必须包含系统默认播放设备「{systemDefault.Name}」");
        }

        return ids;
    }

    /// <summary>
    /// 自动化节拍：按设置把新应用、新插入的麦克风/扬声器补进列表，并可把正在发声的应用
    /// 接到默认输出。返回 null 表示没有任何变化（版本号不动）。
    /// </summary>
    public GraphSnapshot? AutomationTick(
        DeviceDescriptor[] render,
        DeviceDescriptor[] capture,
        AppSession[] sessions)
    {
        var settings = _config.Settings;
        if (!settings.AutoAddEndpoints && !settings.AutoAttachApps)
        {
            return null;
        }

        ApplyDevices(render, capture);
        var addedInputs = 0;
        var addedOutputs = 0;
        var addedConnections = 0;

        if (settings.AutoAddEndpoints)
        {
            foreach (var device in _capture.Values)
            {
                if (_config.Inputs.Any(item =>
                        item.Kind == InputKind.Microphone && Same(item.DeviceId, device.Id)))
                {
                    continue;
                }

                _config.Inputs.Add(new InputConfig
                {
                    Id = NextId("in"),
                    Kind = InputKind.Microphone,
                    Name = device.Name,
                    DeviceId = device.Id
                });
                addedInputs++;
            }

            foreach (var device in _render.Values)
            {
                if (_config.Outputs.Any(item => Same(item.DeviceId, device.Id)))
                {
                    continue;
                }

                _config.Outputs.Add(new OutputConfig
                {
                    Id = NextId("out"),
                    DeviceId = device.Id,
                    Name = device.Name
                });
                addedOutputs++;
            }

            foreach (var session in sessions)
            {
                if (_config.Inputs.Any(item =>
                        item.Kind == InputKind.AppTakeover && Same(item.ProcessPath, session.ProcessPath)))
                {
                    continue;
                }

                _config.Inputs.Add(new InputConfig
                {
                    Id = NextId("in"),
                    Kind = InputKind.AppTakeover,
                    Name = session.Name,
                    ProcessPath = session.ProcessPath,
                    RelayDeviceId = ResolveRelayDevice(null)
                });
                addedInputs++;
            }
        }

        if (settings.AutoAttachApps)
        {
            var outputs = new List<OutputConfig>();
            addedOutputs += EnsureAutomationOutputs(outputs);
            foreach (var session in sessions)
            {
                if (!session.IsPlaying)
                {
                    continue;
                }

                var input = _config.Inputs.FirstOrDefault(item =>
                    item.Kind == InputKind.AppTakeover && Same(item.ProcessPath, session.ProcessPath));
                if (input is null)
                {
                    input = new InputConfig
                    {
                        Id = NextId("in"),
                        Kind = InputKind.AppTakeover,
                        Name = session.Name,
                        ProcessPath = session.ProcessPath,
                        RelayDeviceId = ResolveRelayDevice(null)
                    };
                    _config.Inputs.Add(input);
                    addedInputs++;
                }

                // stopAll 暂停过的接管不自动恢复，否则会覆盖用户刚做过的"全部停止"。
                if (_suspendedTakeovers.Contains(input.Id))
                {
                    continue;
                }

                // 自动连线只做一次：用户手动断开之后不再替你连回去。
                if (input.AutoAttached)
                {
                    continue;
                }

                var linked = 0;
                foreach (var output in outputs)
                {
                    if (Same(input.RelayDeviceId, output.DeviceId))
                    {
                        continue;
                    }

                    if (_config.Connections.Any(item =>
                            item.InputId == input.Id && item.OutputId == output.Id))
                    {
                        continue;
                    }

                    _config.Connections.Add(new ConnectionConfig
                    {
                        InputId = input.Id,
                        OutputId = output.Id
                    });
                    addedConnections++;
                    linked++;
                }

                if (linked > 0)
                {
                    input.AutoAttached = true;
                }
            }
        }

        if (addedInputs + addedOutputs + addedConnections == 0)
        {
            return null;
        }

        _log.Info("settings", $"自动添加：输入 {addedInputs}，输出 {addedOutputs}，连接 {addedConnections}");
        return Commit();
    }

    /// <summary>把默认输出集合对齐成实际条目；集合为空时回落到系统默认播放设备。</summary>
    private int EnsureAutomationOutputs(List<OutputConfig> outputs)
    {
        var ids = _config.Settings.DefaultOutputIds;
        if (ids.Count == 0)
        {
            var defaultDevice = _render.Values.FirstOrDefault(item => item.IsDefault);
            if (defaultDevice is null)
            {
                return 0;
            }

            ids = new List<string> { defaultDevice.Id };
        }

        var added = 0;
        foreach (var id in ids)
        {
            if (!_render.TryGetValue(id, out var device))
            {
                // 端点暂时不在线，等它插回来再连。
                continue;
            }

            var output = _config.Outputs.FirstOrDefault(item => Same(item.DeviceId, id));
            if (output is null)
            {
                output = new OutputConfig
                {
                    Id = NextId("out"),
                    DeviceId = device.Id,
                    Name = device.Name
                };
                _config.Outputs.Add(output);
                added++;
            }

            outputs.Add(output);
        }

        return added;
    }

    private static bool Same(string? left, string? right) =>
        !string.IsNullOrEmpty(left) &&
        !string.IsNullOrEmpty(right) &&
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>宿主退出：停设备、恢复应用原输出、把防抖窗口里的配置刷盘。</summary>
    public void Shutdown()
    {
        _runtime.Dispose();
        _store.Flush();
    }

    private GraphSnapshot Commit()
    {
        _store.Save(_config);
        _runtime.Sync(_config, _suspendedTakeovers);
        return Build(++_version);
    }

    /// <summary>只改了增益/静音的补丁：运行时目标直接写入，不做全量链路重建。</summary>
    private static bool IsLevelOnly(EndpointPatch patch) =>
        (patch.Gain.HasValue || patch.Muted.HasValue)
        && patch.Alias is null
        && patch.Disabled is null
        && patch.Hidden is null
        && patch.KeepDefaultOutput is null
        && patch.FollowDefaultOutput is null
        && patch.Exclusive is null;

    /// <summary>电平专用提交：落盘 + 新版本快照，跳过 Sync。</summary>
    private GraphSnapshot CommitLevels()
    {
        _store.Save(_config);
        return Build(++_version);
    }

    private GraphSnapshot Build(long version)
    {
        var inputs = new List<InputSnapshot>(_config.Inputs.Count);
        foreach (var input in _config.Inputs)
        {
            var status = _runtime.InputStatus(input.Id);
            var activity = _activity.Get(ActivityTracker.InputKey(input.Id));
            inputs.Add(new InputSnapshot(
                input.Id,
                input.Kind,
                input.Name,
                input.Alias,
                input.Kind == InputKind.AppTakeover ? input.ProcessPath : null,
                input.DeviceId,
                input.ProcessPath,
                input.RelayDeviceId,
                input.KeepDefaultOutput,
                input.FollowDefaultOutput,
                input.Gain,
                input.Muted,
                input.Disabled,
                input.Hidden,
                IsOnline(input),
                status.State,
                status.Error,
                status.Level,
                status.CapturedFrames,
                activity.Active,
                activity.LastActiveAt,
                activity.AvgLevel,
                BuildProcessors(input.Processors)));
        }

        var outputs = new List<OutputSnapshot>(_config.Outputs.Count);
        foreach (var output in _config.Outputs)
        {
            _render.TryGetValue(output.DeviceId, out var device);
            var status = _runtime.OutputStatus(output.Id);
            var activity = _activity.Get(ActivityTracker.OutputKey(output.Id));
            outputs.Add(new OutputSnapshot(
                output.Id,
                output.DeviceId,
                output.Name,
                output.Alias,
                output.Gain,
                output.Muted,
                output.Disabled,
                output.Hidden,
                output.Exclusive,
                device is not null,
                device?.IsDefault ?? false,
                status.State,
                status.Error,
                status.Level,
                status.BufferedMilliseconds,
                status.DroppedFrames,
                status.UnderrunFrames,
                status.ClippedSamples,
                activity.Active,
                activity.LastActiveAt,
                activity.AvgLevel,
                BuildProcessors(output.Processors)));
        }

        var connections = new List<ConnectionSnapshot>(_config.Connections.Count);
        foreach (var connection in _config.Connections)
        {
            var status = _runtime.ConnectionStatus(connection.InputId, connection.OutputId);
            var activity = _activity.Get(ActivityTracker.ConnectionKey(connection.InputId, connection.OutputId));
            connections.Add(new ConnectionSnapshot(
                connection.InputId,
                connection.OutputId,
                connection.Gain,
                connection.Muted,
                status.State,
                status.Level,
                status.BufferedMilliseconds,
                status.DroppedFrames,
                status.UnderrunFrames,
                connection.Processors.Count,
                activity.Active,
                activity.LastActiveAt,
                activity.AvgLevel,
                BuildProcessors(connection.Processors)));
        }

        return new GraphSnapshot(version, inputs, outputs, connections);
    }

    private static ProcessorSnapshot[] BuildProcessors(List<ProcessorConfig> processors)
    {
        var result = new ProcessorSnapshot[processors.Count];
        for (var i = 0; i < processors.Count; i++)
        {
            var item = processors[i];
            result[i] = new ProcessorSnapshot(
                item.Id,
                item.Kind,
                ProcessorCatalog.Name(item.Kind),
                item.Enabled,
                item.Params);
        }

        return result;
    }

    private void RefreshDevices()
    {
        ApplyDevices(DeviceCatalog.List(AudioFlow.Render), DeviceCatalog.List(AudioFlow.Capture));
    }

    /// <summary>
    /// 把已在后台枚举好的端点写回内存。设备枚举本身要几百毫秒到几秒，
    /// 放到命令线程会堵住拖音量之类的实时命令，因此枚举与写入分开。
    /// </summary>
    private void ApplyDevices(DeviceDescriptor[] render, DeviceDescriptor[] capture)
    {
        _render.Clear();
        _capture.Clear();
        foreach (var device in render)
        {
            _render[device.Id] = device;
        }

        foreach (var device in capture)
        {
            _capture[device.Id] = device;
        }

        // 跟随系统默认播放设备的回环输入：默认设备一换就改指过去，采集由运行时重建。
        var defaultRender = _render.Values.FirstOrDefault(item => item.IsDefault);
        foreach (var input in _config.Inputs)
        {
            if (!input.FollowDefaultOutput || input.Kind != InputKind.DeviceLoopback)
            {
                continue;
            }

            if (defaultRender is null || string.Equals(input.DeviceId, defaultRender.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            _log.Info("graph", $"「{input.Name}」跟随系统默认播放设备改指「{defaultRender.Name}」");
            input.DeviceId = defaultRender.Id;
            input.Name = defaultRender.Name;
        }

        // 用户可能在 Windows 里改过设备名，这里同步回来，备注（Alias）不受影响。
        foreach (var input in _config.Inputs)
        {
            if (input.Kind == InputKind.DeviceLoopback &&
                input.DeviceId is { } renderId &&
                _render.TryGetValue(renderId, out var renderDevice))
            {
                input.Name = renderDevice.Name;
            }
            else if (input.Kind == InputKind.Microphone &&
                     input.DeviceId is { } captureId &&
                     _capture.TryGetValue(captureId, out var captureDevice))
            {
                input.Name = captureDevice.Name;
            }
        }

        foreach (var output in _config.Outputs)
        {
            if (_render.TryGetValue(output.DeviceId, out var device))
            {
                output.Name = device.Name;
            }
        }

        CaptureLockTargets();
    }

    /// <summary>首次开启锁定时把当时的系统默认设备记为锁定目标；之后不再跟随。</summary>
    private void CaptureLockTargets()
    {
        var settings = _config.Settings;
        if (settings.LockDefaultOutput && settings.LockedDefaultOutputId is null)
        {
            settings.LockedDefaultOutputId = _render.Values.FirstOrDefault(item => item.IsDefault)?.Id;
        }

        if (settings.LockDefaultInput && settings.LockedDefaultInputId is null)
        {
            settings.LockedDefaultInputId = _capture.Values.FirstOrDefault(item => item.IsDefault)?.Id;
        }
    }

    private bool IsOnline(InputConfig input) => input.Kind switch
    {
        InputKind.Microphone => input.DeviceId is not null && _capture.ContainsKey(input.DeviceId),
        InputKind.DeviceLoopback => input.DeviceId is not null && _render.ContainsKey(input.DeviceId),
        // 应用只看进程是否还在跑：程序文件一直在，只判断文件会让退出的应用仍显示为在线。
        InputKind.AppTakeover => input.ProcessPath is not null && _runtime.Takeover.IsApplicationRunning(input.ProcessPath),
        _ => false
    };

    private static void Apply(InputConfig input, EndpointPatch patch)
    {
        if (patch.Alias is not null)
        {
            var alias = patch.Alias.Trim();
            input.Alias = alias.Length == 0 ? null : alias[..Math.Min(alias.Length, 80)];
        }

        if (patch.Gain is { } gain)
        {
            input.Gain = Math.Clamp(gain, 0f, MaxGain);
        }

        if (patch.Muted is { } muted)
        {
            input.Muted = muted;
        }

        if (patch.Disabled is { } disabled)
        {
            input.Disabled = disabled;
        }

        if (patch.Hidden is { } hidden)
        {
            input.Hidden = hidden;
        }

        if (patch.KeepDefaultOutput is { } keepDefault)
        {
            input.KeepDefaultOutput = keepDefault;
        }

        if (patch.FollowDefaultOutput is { } follow)
        {
            input.FollowDefaultOutput = follow && input.Kind == InputKind.DeviceLoopback;
        }
    }

    private static void Apply(OutputConfig output, EndpointPatch patch)
    {
        if (patch.Alias is not null)
        {
            var alias = patch.Alias.Trim();
            output.Alias = alias.Length == 0 ? null : alias[..Math.Min(alias.Length, 80)];
        }

        if (patch.Gain is { } gain)
        {
            output.Gain = Math.Clamp(gain, 0f, MaxGain);
        }

        if (patch.Muted is { } muted)
        {
            output.Muted = muted;
        }

        if (patch.Disabled is { } disabled)
        {
            output.Disabled = disabled;
        }

        if (patch.Hidden is { } hidden)
        {
            output.Hidden = hidden;
        }

        if (patch.Exclusive is { } exclusive)
        {
            output.Exclusive = exclusive;
        }
    }

    private InputConfig RequireInput(string inputId) =>
        _config.Inputs.FirstOrDefault(item => item.Id == inputId)
        ?? throw new InvalidOperationException("输入不存在");

    private OutputConfig RequireOutput(string outputId) =>
        _config.Outputs.FirstOrDefault(item => item.Id == outputId)
        ?? throw new InvalidOperationException("输出不存在");

    private DeviceDescriptor RequireRender(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || !_render.TryGetValue(deviceId, out var device))
        {
            throw new InvalidOperationException("播放设备不存在或已断开");
        }

        return device;
    }

    /// <summary>应用输入的中转设备：显式参数优先，缺省取全局设置；设备不存在时退化为只采集。</summary>
    private string? ResolveRelayDevice(string? requested)
    {
        var candidate = string.IsNullOrWhiteSpace(requested) ? _config.Settings.RelayDeviceId : requested.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        if (_render.TryGetValue(candidate, out var device))
        {
            return device.Id;
        }

        _log.Warn("graph", $"中转设备 {candidate} 不可用，应用输入只采集不改道");
        return null;
    }

    private DeviceDescriptor RequireCapture(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || !_capture.TryGetValue(deviceId, out var device))
        {
            throw new InvalidOperationException("录音设备不存在或已断开");
        }

        return device;
    }

    private static string NextId(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..12];
}

/// <summary>默认设备锁定的目标端点；某一方向为 null 表示该方向不锁定。</summary>
internal readonly record struct DeviceLockTargets(string? OutputDeviceId, string? InputDeviceId);
