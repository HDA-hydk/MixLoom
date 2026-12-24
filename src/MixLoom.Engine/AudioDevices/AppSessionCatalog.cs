using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using MixLoom.Engine.Contracts;

namespace MixLoom.Engine.AudioDevices;

/// <summary>
/// 枚举"正在使用音频"的应用会话。按进程完整路径去重：同一程序多开也只有一个条目，
/// 因为配置与应用接管都以路径为唯一标识。全部是 COM + 进程查询，只能在命令线程调用。
/// </summary>
public static class AppSessionCatalog
{
    /// <summary>PROCESS_QUERY_LIMITED_INFORMATION：受保护的进程通常仍允许这个权限。</summary>
    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>
    /// 取进程可执行文件路径。带反作弊的游戏（例如星布谷地 PetitPlanet）会拒绝他人读 PEB，
    /// 这时 <see cref="Process.MainModule"/> 直接抛异常、整个会话被当成"无法识别"丢掉，
    /// 界面上就表现为"有声音但扫不出来"。改用 QueryFullProcessImageName 走内核取镜像路径，
    /// 只有它失败时才退回 MainModule。
    /// </summary>
    public static string? TryGetProcessPath(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle != IntPtr.Zero)
        {
            try
            {
                var buffer = new StringBuilder(1024);
                var size = buffer.Capacity;
                if (QueryFullProcessImageName(handle, 0, buffer, ref size) && size > 0)
                {
                    return buffer.ToString(0, size);
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            return process.MainModule?.FileName;
        }
        catch
        {
            // 进程已退出，或连内核路径都拿不到（系统级受保护进程）。
            return null;
        }
    }

    public static AppSession[] List()
    {
        var found = new Dictionary<string, AppSession>(StringComparer.OrdinalIgnoreCase);
        var processCache = new Dictionary<uint, ProcessInfo?>();
        var self = Environment.ProcessId;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var device in devices)
            {
                try
                {
                    EnumerateDevice(device, self, processCache, found);
                }
                catch
                {
                    // 单个设备枚举失败（被独占、正在拔插）不影响其他设备。
                }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch
        {
            // 没有可用播放设备时返回空列表即可。
        }

        var result = found.Values.ToList();
        result.Sort((a, b) =>
        {
            if (a.IsPlaying != b.IsPlaying)
            {
                return a.IsPlaying ? -1 : 1;
            }

            return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        });
        return result.ToArray();
    }

    /// <summary>
    /// 查某个进程当前是否在发声。给 deviceId 时只查那一个端点；不给时先查默认播放设备，
    /// 没命中再遍历其余播放端点——应用可能被 Windows 的「每应用输出设备」策略钉在非默认端点上
    /// （例如游戏被指定到 HDMI），只查默认设备会把它误判成"没在放音"。
    /// 设备和枚举器都缓存复用（每次新建 COM 设备要 3~5 ms），单端点约 1 ms。
    /// </summary>
    public static bool IsProcessPlaying(int processId, string? deviceId = null)
    {
        if (processId <= 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(deviceId))
        {
            return ProbeOnce(processId, deviceId);
        }

        if (ProbeOnce(processId, null))
        {
            return true;
        }

        foreach (var id in RenderEndpointIds())
        {
            if (ProbeOnce(processId, id))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ProbeOnce(int processId, string? deviceId)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                lock (ProbeGate)
                {
                    if (!Probes.TryGetValue(deviceId ?? string.Empty, out var probe))
                    {
                        probe = new Probe(deviceId);
                        Probes[deviceId ?? string.Empty] = probe;
                    }

                    return probe.HasActive((uint)processId);
                }
            }
            catch
            {
                DropProbe(deviceId);
            }
        }

        return false;
    }

    /// <summary>当前活动的播放端点 ID，用于「不限定端点」的探测。</summary>
    private static string[] RenderEndpointIds()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            var ids = new List<string>(devices.Count);
            for (var i = 0; i < devices.Count; i++)
            {
                var device = devices[i];
                try
                {
                    ids.Add(device.ID);
                }
                catch
                {
                    // 该端点正在拔出，跳过。
                }
                finally
                {
                    device.Dispose();
                }
            }

            return ids.ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static void DropProbe(string? deviceId)
    {
        lock (ProbeGate)
        {
            if (Probes.Remove(deviceId ?? string.Empty, out var probe))
            {
                probe.Dispose();
            }
        }
    }

    private static readonly object ProbeGate = new();
    private static readonly Dictionary<string, Probe> Probes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>一台设备上的会话查询，缓存设备与枚举器，避免每次重新做 COM 激活。</summary>
    private sealed class Probe : IDisposable
    {
        private readonly string? _deviceId;
        private MMDeviceEnumerator? _enumerator;
        private MMDevice? _device;

        public Probe(string? deviceId) => _deviceId = deviceId;

        public bool HasActive(uint processId)
        {
            _enumerator ??= new MMDeviceEnumerator();
            if (_device is null)
            {
                _device = _deviceId is null
                    ? _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                    : _enumerator.GetDevice(_deviceId);
            }

            var manager = _device.AudioSessionManager;
            // 不调 RefreshSessions：它会要求 Audiosrv 重新扫描全部会话，是服务端开销的大头。
            // Sessions 每次读取本身就会重新枚举。
            var sessions = manager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                AudioSessionControl? session = null;
                try
                {
                    session = sessions[i];
                    if (session.GetProcessID == processId &&
                        session.State == AudioSessionState.AudioSessionStateActive)
                    {
                        return true;
                    }
                }
                catch (COMException)
                {
                    // 会话在枚举过程中结束是常态。
                }
                finally
                {
                    session?.Dispose();
                }
            }

            return false;
        }

        public void Dispose()
        {
            _device?.Dispose();
            _device = null;
            _enumerator?.Dispose();
            _enumerator = null;
        }
    }

    private static void EnumerateDevice(
        MMDevice device,
        int self,
        Dictionary<uint, ProcessInfo?> processCache,
        Dictionary<string, AppSession> found)
    {
        var manager = device.AudioSessionManager;
        // 不调 RefreshSessions：每调一次都要 Audiosrv 把该设备的全部会话重扫一遍，
        // 20 个播放端点 × 每 5 秒一轮，是本进程和音频服务共同的 CPU 大头。
        // 这里的 device/manager 每轮都是新激活的，Sessions 拿到的已经是当前会话。
        var sessions = manager.Sessions;
        for (var i = 0; i < sessions.Count; i++)
        {
            AudioSessionControl? session = null;
            try
            {
                session = sessions[i];
                var pid = session.GetProcessID;
                if (pid == 0 || pid == (uint)self)
                {
                    continue;
                }

                if (!processCache.TryGetValue(pid, out var info))
                {
                    info = ResolveProcess(pid);
                    processCache[pid] = info;
                }

                if (info is null)
                {
                    continue;
                }

                var playing = session.State == AudioSessionState.AudioSessionStateActive;
                if (found.TryGetValue(info.Path, out var existing))
                {
                    found[info.Path] = existing with { IsPlaying = existing.IsPlaying || playing };
                }
                else
                {
                    found[info.Path] = new AppSession(info.Path, info.Name, playing);
                }
            }
            catch (COMException)
            {
                // 会话在枚举过程中结束是常态。
            }
            catch
            {
                // 同上，任何单条会话的失败都不应中断整轮枚举。
            }
            finally
            {
                session?.Dispose();
            }
        }
    }

    private static ProcessInfo? ResolveProcess(uint pid)
    {
        var path = TryGetProcessPath((int)pid);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        // 系统级宿主进程（svchost 之类）接管没有意义。
        if (path.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new ProcessInfo(path, DescribeProcess(path, Path.GetFileNameWithoutExtension(path)));
    }

    /// <summary>取可执行文件的友好名（文件说明优先，退回家文件名）。</summary>
    public static string DescribeProcess(string path, string? fallback = null)
    {
        try
        {
            var description = FileVersionInfo.GetVersionInfo(path).FileDescription;
            if (!string.IsNullOrWhiteSpace(description))
            {
                return description.Trim();
            }
        }
        catch
        {
            // 读取版本信息失败时退回文件名。
        }

        return string.IsNullOrWhiteSpace(fallback) ? Path.GetFileNameWithoutExtension(path) : fallback!;
    }

    private sealed record ProcessInfo(string Path, string Name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(
        IntPtr handle,
        uint flags,
        StringBuilder buffer,
        ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
