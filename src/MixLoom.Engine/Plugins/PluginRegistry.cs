using MixLoom.Engine.Contracts;
using MixLoom.Engine.Diagnostics;

namespace MixLoom.Engine.Plugins;

/// <summary>
/// 内置插件登记表。插件都是随程序编译进来的（不扫描外部 DLL），
/// 是否启用由配置决定；停用只释放插件自己的资源，不动音频图。
/// 所有方法都在命令线程上调用。
/// </summary>
public sealed class PluginRegistry : IDisposable
{
    private readonly EngineLog _log;
    private readonly HashSet<string> _enabled;
    private readonly Action<string, bool> _persistEnabled;
    private readonly List<IDevicePlugin> _devices = new();
    private readonly List<IAudioProcessingPlugin> _processing = new();
    private int _disposed;

    public PluginRegistry(EngineLog log, IEnumerable<string> enabledIds, Action<string, bool> persistEnabled)
    {
        _log = log;
        _persistEnabled = persistEnabled;
        _enabled = new HashSet<string>(enabledIds, StringComparer.OrdinalIgnoreCase);
    }

    public void Register(IDevicePlugin plugin)
    {
        _devices.Add(plugin);
        _log.Info("plugins", $"登记设备插件 {plugin.Descriptor.Id} {plugin.Descriptor.Name} {plugin.Descriptor.Version}");
    }

    public void Register(IAudioProcessingPlugin plugin)
    {
        _processing.Add(plugin);
        _log.Info("plugins", $"登记处理插件 {plugin.Descriptor.Id} {plugin.Descriptor.Name} {plugin.Descriptor.Version}");
    }

    public IReadOnlyList<PluginDescriptor> Descriptors
    {
        get
        {
            var items = new List<PluginDescriptor>(_devices.Count + _processing.Count);
            foreach (var plugin in _devices)
            {
                var descriptor = plugin.Descriptor;
                var enabled = _enabled.Contains(descriptor.Id);
                items.Add(descriptor with
                {
                    Enabled = enabled,
                    Status = enabled ? descriptor.Status : PluginStatus.Disabled,
                    Error = enabled ? descriptor.Error : null
                });
            }

            foreach (var plugin in _processing)
            {
                var descriptor = plugin.Descriptor;
                var enabled = _enabled.Contains(descriptor.Id);
                items.Add(descriptor with
                {
                    Enabled = enabled,
                    Status = enabled ? descriptor.Status : PluginStatus.Disabled,
                    Error = enabled ? descriptor.Error : null
                });
            }

            return items;
        }
    }

    /// <summary>启动所有已启用的设备插件。启动失败只把插件标成 error，不影响引擎。</summary>
    public void StartEnabled()
    {
        foreach (var plugin in _devices)
        {
            if (!_enabled.Contains(plugin.Descriptor.Id))
            {
                continue;
            }

            try
            {
                plugin.Start();
            }
            catch (Exception ex)
            {
                _log.Error("plugins", $"插件 {plugin.Descriptor.Id} 启动失败", ex);
            }
        }
    }

    public IReadOnlyList<PluginDescriptor> SetEnabled(string id, bool enabled)
    {
        var descriptor = Descriptors.FirstOrDefault(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (descriptor is null)
        {
            throw new InvalidOperationException($"未知插件：{id}");
        }

        var device = _devices.FirstOrDefault(item =>
            string.Equals(item.Descriptor.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));

        if (enabled)
        {
            _enabled.Add(descriptor.Id);
            if (device is not null)
            {
                try
                {
                    device.Start();
                }
                catch (Exception ex)
                {
                    _log.Error("plugins", $"插件 {descriptor.Id} 启动失败", ex);
                }
            }
        }
        else
        {
            _enabled.Remove(descriptor.Id);
            if (device is not null)
            {
                device.Stop();
            }
        }

        _persistEnabled(descriptor.Id, enabled);
        _log.Info("plugins", $"插件 {descriptor.Id} 已{(enabled ? "启用" : "停用")}");
        return Descriptors;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var plugin in _devices)
        {
            try
            {
                plugin.Stop();
                plugin.Dispose();
            }
            catch (Exception ex)
            {
                _log.Error("plugins", $"插件 {plugin.Descriptor.Id} 关闭失败", ex);
            }
        }

        _devices.Clear();
        _processing.Clear();
    }
}
