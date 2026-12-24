using System.Text.Json;
using MixLoom.Engine;
using MixLoom.Engine.Contracts;
using MixLoom.Engine.Diagnostics;
using MixLoom.Host.Hosting;
namespace MixLoom.Host.Contracts;

/// <summary>
/// 宿主 ↔ 页面的消息协议。页面只能发命令，宿主只能推事件，
/// 每条命令必须回一条 commandResult，不允许页面轮询引擎。
/// </summary>
internal sealed class HostMessages
{
    private readonly IAudioEngine _engine;
    private readonly EngineLog _log;
    private readonly WebViewHost _web;

    /// <summary>页面切换主题时通知宿主改原生标题栏，不动音频与配置。</summary>
    public Action<bool>? ThemeChanged { get; set; }

    public HostMessages(IAudioEngine engine, EngineLog log, WebViewHost web)
    {
        _engine = engine;
        _log = log;
        _web = web;
    }

    public void HandleMessage(string json)
    {
        _ = HandleMessageAsync(json);
    }

    public void PushReady()
    {
        _web.PostJson(new
        {
            type = "ready",
            payload = new
            {
                protocol = 2,
                version = typeof(HostMessages).Assembly.GetName().Version?.ToString() ?? "0.0.0"
            }
        });
    }

    public void PushStatus(string level, string message)
    {
        _web.PostJson(new { type = "status", payload = new { level, message } });
    }

    public void PushTopology(GraphSnapshot snapshot)
    {
        _web.PostJson(new { type = "topology", payload = snapshot });
    }

    public void PushMeters(MeterSample sample)
    {
        _web.PostJson(new
        {
            type = "meters",
            payload = new
            {
                version = sample.Version,
                at = sample.At,
                inputs = sample.Inputs,
                outputs = sample.Outputs,
                connections = sample.Connections
            }
        });
    }

    private async Task HandleMessageAsync(string json)
    {
        var id = string.Empty;
        var name = string.Empty;
        var receivedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var typeElement) ||
                !string.Equals(typeElement.GetString(), "command", StringComparison.Ordinal))
            {
                return;
            }

            id = root.TryGetProperty("id", out var idElement) ? idElement.GetString() ?? string.Empty : string.Empty;
            name = root.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? string.Empty : string.Empty;
            var args = root.TryGetProperty("args", out var argsElement) ? argsElement : default;

            var data = await DispatchAsync(name, args);
            _web.PostJson(new { type = "commandResult", id, ok = true, data });

            // 端点命令得到的是回包总耗时（含等待 UI 线程与引擎队列），和引擎侧的慢命令日志对照即可定位。
            var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(receivedAt).TotalMilliseconds;
            if (elapsed >= 100)
            {
                _log.Warn("host", $"命令 {name} 回包耗时 {elapsed}ms");
            }
        }
        catch (Exception ex)
        {
            _log.Error("host", "命令执行失败", ex);
            _web.PostJson(new { type = "commandResult", id, ok = false, message = ex.Message });
        }
    }

    private async Task<object?> DispatchAsync(string name, JsonElement args)
    {
        switch (name)
        {
            case "ping":
                return new { serverTime = DateTimeOffset.Now, version = typeof(HostMessages).Assembly.GetName().Version?.ToString() };

            case "snapshot":
                return await _engine.RefreshSnapshotAsync();

            case "scan":
                return await _engine.ScanAsync();

            case "devices":
            {
                var flow = ReadFlow(args);
                var devices = await _engine.ListDevicesAsync(flow);
                return devices;
            }

            case "listApps":
                return await _engine.ListAppSessionsAsync();

            case "addInput":
            {
                var kind = ReadInputKind(args);
                return await _engine.AddInputAsync(
                    kind,
                    ReadString(args, "deviceId"),
                    ReadString(args, "processPath"),
                    ReadString(args, "relayDeviceId"));
            }

            case "addAllInputs":
            {
                var text = ReadString(args, "kind");
                InputKind? kind = string.IsNullOrWhiteSpace(text) || text.Equals("all", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : ReadInputKind(args);
                return await _engine.AddAllInputsAsync(kind);
            }

            case "removeInput":
                return await _engine.RemoveInputAsync(RequireString(args, "inputId"));

            case "updateInput":
                return await _engine.UpdateInputAsync(RequireString(args, "inputId"), ReadPatch(args));

            case "addOutput":
                return await _engine.AddOutputAsync(RequireString(args, "deviceId"));

            case "addAllOutputs":
                return await _engine.AddAllOutputsAsync();

            case "removeOutput":
                return await _engine.RemoveOutputAsync(RequireString(args, "outputId"));

            case "updateOutput":
                return await _engine.UpdateOutputAsync(RequireString(args, "outputId"), ReadPatch(args));

            case "connect":
                return await _engine.ConnectAsync(
                    RequireString(args, "inputId"),
                    RequireString(args, "outputId"));

            case "disconnect":
                return await _engine.DisconnectAsync(
                    RequireString(args, "inputId"),
                    RequireString(args, "outputId"));

            case "updateConnection":
                return await _engine.UpdateConnectionAsync(
                    RequireString(args, "inputId"),
                    RequireString(args, "outputId"),
                    ReadPatch(args));

            case "stopAll":
                return await _engine.StopAllAsync();

            case "resetConfig":
                return await _engine.ResetConfigAsync();

            case "processors":
                return new { items = await _engine.ListProcessorsAsync() };

            case "addProcessor":
                return await _engine.AddProcessorAsync(
                    ReadString(args, "scope"),
                    ReadString(args, "inputId"),
                    ReadString(args, "outputId"),
                    RequireString(args, "kind"),
                    ReadDoubleMap(args, "params"),
                    ReadInt(args, "index"));

            case "updateProcessor":
                return await _engine.UpdateProcessorAsync(
                    ReadString(args, "scope"),
                    ReadString(args, "inputId"),
                    ReadString(args, "outputId"),
                    RequireString(args, "processorId"),
                    ReadBoolean(args, "enabled"),
                    ReadDoubleMap(args, "params"));

            case "removeProcessor":
                return await _engine.RemoveProcessorAsync(
                    ReadString(args, "scope"),
                    ReadString(args, "inputId"),
                    ReadString(args, "outputId"),
                    RequireString(args, "processorId"));

            case "moveProcessor":
                return await _engine.MoveProcessorAsync(
                    ReadString(args, "scope"),
                    ReadString(args, "inputId"),
                    ReadString(args, "outputId"),
                    RequireString(args, "processorId"),
                    RequireInt(args, "index"));

            case "settings":
                return await _engine.GetSettingsAsync();

            case "updateSettings":
            {
                // 参数缺省表示不改；relayDeviceId 传空字符串表示清除全局中转设备。
                string? relayDeviceId = null;
                if (args.ValueKind == JsonValueKind.Object &&
                    args.TryGetProperty("relayDeviceId", out var relayElement) &&
                    relayElement.ValueKind == JsonValueKind.String)
                {
                    relayDeviceId = relayElement.GetString() ?? string.Empty;
                }

                return await _engine.UpdateSettingsAsync(new SettingsPatch(
                    RelayDeviceId: relayDeviceId,
                    LockDefaultOutput: ReadBoolean(args, "lockDefaultOutput"),
                    LockDefaultInput: ReadBoolean(args, "lockDefaultInput"),
                    AutoAttachApps: ReadBoolean(args, "autoAttachApps"),
                    AutoAddEndpoints: ReadBoolean(args, "autoAddEndpoints"),
                    DefaultOutputIds: ReadStringArray(args, "defaultOutputIds")));
            }

            case "plugins":
                return new { items = await _engine.ListPluginsAsync() };

            case "setPlugin":
                return new
                {
                    items = await _engine.SetPluginEnabledAsync(
                        RequireString(args, "id"),
                        ReadBoolean(args, "enabled") ?? throw new InvalidOperationException("命令缺少参数 enabled"))
                };

            case "paths":
                return new
                {
                    root = AppPaths.Root,
                    config = AppPaths.GraphConfigFile,
                    log = AppPaths.LogFile("host"),
                    recovery = AppPaths.RecoveryFile
                };

            case "clientLog":
            {
                // 页面没有控制台可见性，JS 异常与关键节点写进宿主日志，避免"界面白屏但没有任何证据"。
                var level = ReadString(args, "level") ?? "info";
                var message = ReadString(args, "message") ?? string.Empty;
                switch (level)
                {
                    case "error":
                        _log.Error("webview", message);
                        break;
                    case "warn":
                        _log.Warn("webview", message);
                        break;
                    default:
                        _log.Info("webview", message);
                        break;
                }

                return true;
            }

            case "log":
            {
                var take = args.ValueKind == JsonValueKind.Object &&
                           args.TryGetProperty("take", out var takeElement) &&
                           takeElement.TryGetInt32(out var parsed)
                    ? Math.Clamp(parsed, 1, 2000)
                    : 200;
                return _log.Recent(take);
            }

            case "openDevTools":
                _web.OpenDevTools();
                return true;

            case "setTheme":
                ThemeChanged?.Invoke(
                    ReadBoolean(args, "dark") ?? throw new InvalidOperationException("命令缺少参数 dark"));
                return true;

            default:
                throw new InvalidOperationException($"未知命令：{name}");
        }
    }

    private static EndpointPatch ReadPatch(JsonElement args) => new(
        Alias: ReadString(args, "alias"),
        Gain: ReadSingle(args, "gain"),
        Muted: ReadBoolean(args, "muted"),
        Disabled: ReadBoolean(args, "disabled"),
        Hidden: ReadBoolean(args, "hidden"),
        KeepDefaultOutput: ReadBoolean(args, "keepDefaultOutput"),
        FollowDefaultOutput: ReadBoolean(args, "followDefaultOutput"),
        Exclusive: ReadBoolean(args, "exclusive"));

    private static InputKind ReadInputKind(JsonElement args)
    {
        var text = ReadString(args, "kind");
        return text?.ToLowerInvariant() switch
        {
            "mic" or "microphone" => InputKind.Microphone,
            "app" or "apptakeover" => InputKind.AppTakeover,
            "loopback" or "deviceloopback" => InputKind.DeviceLoopback,
            _ => throw new InvalidOperationException($"无法识别的输入类型：{text ?? "(空)"}")
        };
    }

    private static AudioFlow ReadFlow(JsonElement args)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty("flow", out var flowElement))
        {
            var text = flowElement.GetString();
            if (string.Equals(text, "capture", StringComparison.OrdinalIgnoreCase))
            {
                return AudioFlow.Capture;
            }
        }

        return AudioFlow.Render;
    }

    private static string RequireString(JsonElement args, string property) =>
        ReadString(args, property) ?? throw new InvalidOperationException($"命令缺少参数 {property}");

    private static int RequireInt(JsonElement args, string property) =>
        ReadInt(args, property) ?? throw new InvalidOperationException($"命令缺少参数 {property}");

    private static int? ReadInt(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(property, out var element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt32(out var value) => value,
            JsonValueKind.String when int.TryParse(element.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static string? ReadString(JsonElement args, string property)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(property, out var element) &&
            element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        return null;
    }

    private static string[]? ReadStringArray(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty(property, out var element) ||
            element.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var values = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                values.Add(item.GetString() ?? string.Empty);
            }
        }

        return values.ToArray();
    }

    private static bool? ReadBoolean(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(property, out var element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    /// <summary>处理模块参数：JSON 对象，值允许是数字或数字字符串。</summary>
    private static Dictionary<string, double>? ReadDoubleMap(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty(property, out var element) ||
            element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var parameter in element.EnumerateObject())
        {
            if (parameter.Value.ValueKind == JsonValueKind.Number &&
                parameter.Value.TryGetDouble(out var number))
            {
                values[parameter.Name] = number;
            }
            else if (parameter.Value.ValueKind == JsonValueKind.String &&
                     double.TryParse(
                         parameter.Value.GetString(),
                         System.Globalization.NumberStyles.Float,
                         System.Globalization.CultureInfo.InvariantCulture,
                         out var parsed))
            {
                values[parameter.Name] = parsed;
            }
        }

        return values;
    }

    private static float? ReadSingle(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(property, out var element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetSingle(out var value) => value,
            JsonValueKind.String when float.TryParse(
                element.GetString(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => null
        };
    }
}
