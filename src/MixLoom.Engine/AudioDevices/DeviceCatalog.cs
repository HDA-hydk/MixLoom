using NAudio.CoreAudioApi;
using MixLoom.Engine.Contracts;

namespace MixLoom.Engine.AudioDevices;

/// <summary>
/// 端点枚举。全部是 COM 调用，因此只能在命令线程（或 Cli 主线程）上调用，
/// 绝不允许从音频线程或界面线程直接调用。
/// </summary>
public static class DeviceCatalog
{
    /// <summary>
    /// 端点友好名缓存。实测读一次友好名要 50~120 ms（每次都是一趟 Audiosrv 属性查询），
    /// 19 个播放 + 17 个录音端点就是两秒多，而自动化枚举每 5 秒一轮。
    /// 缓存键是端点 ID，改名会换 ID，所以按 ID 缓存不会读到过期的名字。
    /// </summary>
    private static readonly object NameGate = new();
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>取端点友好名，第一次读之后走缓存。读的时候持锁，让并发调用共用同一次查询。</summary>
    public static string FriendlyName(MMDevice device)
    {
        var id = device.ID;
        lock (NameGate)
        {
            if (Names.TryGetValue(id, out var cached))
            {
                return cached;
            }

            var name = device.FriendlyName;
            Names[id] = name;
            return name;
        }
    }

    public static DeviceDescriptor[] List(AudioFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        var dataFlow = flow == AudioFlow.Render ? DataFlow.Render : DataFlow.Capture;
        var defaultId = TryGetDefaultId(enumerator, dataFlow);
        var devices = enumerator.EnumerateAudioEndPoints(dataFlow, DeviceState.Active);
        var result = new List<DeviceDescriptor>(devices.Count);
        foreach (var device in devices)
        {
            try
            {
                result.Add(new DeviceDescriptor(
                    device.ID,
                    FriendlyName(device),
                    flow,
                    string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase)));
            }
            finally
            {
                device.Dispose();
            }
        }

        // 默认设备永远排第一，其余按名称排序，保证界面顺序稳定（不随枚举顺序抖动）。
        result.Sort((a, b) =>
        {
            if (a.IsDefault != b.IsDefault)
            {
                return a.IsDefault ? -1 : 1;
            }

            return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        });
        return result.ToArray();
    }

    private static string? TryGetDefaultId(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        try
        {
            using var device = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            return device.ID;
        }
        catch
        {
            return null;
        }
    }
}
