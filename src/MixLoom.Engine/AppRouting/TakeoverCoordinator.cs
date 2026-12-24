using System.Diagnostics;
using MixLoom.Engine.AudioDevices;
using MixLoom.Engine.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MixLoom.Engine.AppRouting;

/// <summary>
/// 应用接管的改道与恢复。只在命令线程调用：
/// 先落恢复记录，再改进程树输出；停止、删除、退出、stopAll 都要恢复。
/// 没有配置中转设备时退化为「只采集不改道」。
/// </summary>
internal sealed class TakeoverCoordinator : IDisposable
{
    private static readonly AudioRole[] Roles =
    {
        AudioRole.Console,
        AudioRole.Multimedia,
        AudioRole.Communications
    };

    private readonly RecoveryStore _store;
    private readonly EngineLog _log;
    private readonly Dictionary<string, TakeoverRecovery> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _roots = new(StringComparer.Ordinal);
    private int _disposed;

    public TakeoverCoordinator(RecoveryStore store, EngineLog log)
    {
        _store = store;
        _log = log;
    }

    /// <summary>启动接管：返回要采集的根进程 PID。</summary>
    public int Start(string inputId, string processPath, string? relayDeviceId)
    {
        var root = FindRootProcess(processPath)
                   ?? throw new InvalidOperationException("该应用当前没有运行，无法接管");

        if (string.IsNullOrWhiteSpace(relayDeviceId))
        {
            _roots[inputId] = root;
            _log.Info("takeover", $"「{processPath}」未配置中转设备，只采集不改道（根进程 {root}）");
            return root;
        }

        EnsureRelayAvailable(relayDeviceId);
        _roots[inputId] = root;

        var record = BuildRecord(inputId, root, processPath, relayDeviceId);
        _store.Upsert(record);
        try
        {
            Apply(record);
        }
        catch (Exception ex)
        {
            // 改道只成功了一部分，先尽量还原，再把失败抛给命令层。
            TryRestore(record);
            _store.Remove(record.RouteId);
            _roots.Remove(inputId);
            throw new InvalidOperationException($"应用输出改道失败：{ex.Message}", ex);
        }

        _active[inputId] = record;
        _log.Info("takeover", $"「{processPath}」已改道到中转设备 {relayDeviceId}");
        return root;
    }

    public void Stop(string inputId)
    {
        _roots.Remove(inputId);
        if (!_active.Remove(inputId, out var record))
        {
            return;
        }

        if (Restore(record))
        {
            _store.Remove(record.RouteId);
            _log.Info("takeover", $"已恢复 {(record.RootProcessPath ?? record.RootProcessId.ToString())} 的原输出");
        }
        else
        {
            _log.Warn("recovery", "恢复未完全成功，记录已保留，下次启动继续尝试");
        }
    }

    /// <summary>宿主启动时先处理上次遗留的恢复记录，避免应用一直停在中转设备上。</summary>
    public void RestorePending()
    {
        foreach (var record in _store.Records)
        {
            if (Restore(record))
            {
                _store.Remove(record.RouteId);
                _log.Info("recovery", $"已恢复遗留记录 {record.RouteId}");
            }
        }
    }

    public bool IsRootAlive(string inputId)
    {
        if (!_roots.TryGetValue(inputId, out var pid))
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    public int? RootProcessId(string inputId) =>
        _roots.TryGetValue(inputId, out var pid) ? pid : null;

    /// <summary>
    /// 按进程路径判断应用是否又跑起来了（不看是否在发声）。用于应用退出后自动恢复接管，
    /// 只按可执行文件名取候选，再比对完整路径，比全量枚举进程与音频会话轻。
    /// </summary>
    public bool IsApplicationRunning(string processPath)
    {
        if (string.IsNullOrWhiteSpace(processPath))
        {
            return false;
        }

        var name = Path.GetFileNameWithoutExtension(processPath);
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(name);
        }
        catch
        {
            return false;
        }

        foreach (var process in processes)
        {
            try
            {
                if (process.Id == Environment.ProcessId)
                {
                    continue;
                }

                var path = AppSessionCatalog.TryGetProcessPath(process.Id);
                if (string.Equals(path, processPath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // 受保护进程读不到模块路径，跳过。
            }
            finally
            {
                process.Dispose();
            }
        }

        return false;
    }

    private static void EnsureRelayAvailable(string relayDeviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(relayDeviceId);
            if (device.DataFlow != DataFlow.Render)
            {
                throw new InvalidOperationException("中转设备不是播放设备");
            }
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("中转设备不存在或已断开", ex);
        }
    }

    private static int? FindRootProcess(string processPath)
    {
        var candidates = new List<int>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id == Environment.ProcessId)
                {
                    continue;
                }

                var path = AppSessionCatalog.TryGetProcessPath(process.Id);
                if (string.IsNullOrWhiteSpace(path) ||
                    !string.Equals(path, processPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                candidates.Add(process.Id);
            }
            catch
            {
                // 受保护进程读不到模块路径，跳过。
            }
            finally
            {
                process.Dispose();
            }
        }

        // 浏览器、短视频这类应用都是一个主进程带一堆同路径的子进程，而采集只覆盖「根进程整棵树」。
        // 挑到子进程的话只能采到那一个的音频，用户换个标签页、换个视频就没声音了，所以先取顶层主进程。
        var roots = ProcessTree.TopmostRoots(candidates);
        if (roots.Count <= 1)
        {
            return roots.Count == 1 ? roots[0] : null;
        }

        // 同一程序多开时优先接管「树里正在出声」的那一个。
        var playing = FindPlayingProcessIds();
        foreach (var root in roots)
        {
            if (ProcessTree.GetFamily(root).Any(item => playing.Contains((uint)item.ProcessId)))
            {
                return root;
            }
        }

        return roots[0];
    }

    private static HashSet<uint> FindPlayingProcessIds()
    {
        var result = new HashSet<uint>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        AudioSessionControl? session = null;
                        try
                        {
                            session = sessions[i];
                            if (session.State == AudioSessionState.AudioSessionStateActive)
                            {
                                result.Add(session.GetProcessID);
                            }
                        }
                        finally
                        {
                            session?.Dispose();
                        }
                    }
                }
                catch
                {
                    // 单个设备枚举失败不影响其他设备。
                }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch
        {
            // 没有可用设备时按顺序挑选即可。
        }

        return result;
    }

    private static TakeoverRecovery BuildRecord(string inputId, int rootPid, string processPath, string relayDeviceId)
    {
        using var policy = new AudioPolicyConfig();
        var record = new TakeoverRecovery
        {
            RouteId = inputId,
            RootProcessId = rootPid,
            RootProcessPath = processPath,
            RelayDeviceId = relayDeviceId
        };

        foreach (var process in ProcessTree.GetFamily(rootPid))
        {
            if (process.ProcessId <= 0)
            {
                continue;
            }

            var recovery = new ProcessRouteRecovery
            {
                ProcessId = process.ProcessId,
                ProcessPath = process.Path
            };

            try
            {
                foreach (var role in Roles)
                {
                    recovery.OriginalOverrides.Add(new EndpointOverride
                    {
                        Role = (int)role,
                        DeviceId = policy.GetOutputEndpoint(process.ProcessId, role)
                    });
                }
            }
            catch
            {
                // 读不到原路由的进程不去改它，避免留下无法还原的改动。
                continue;
            }

            record.Processes.Add(recovery);
        }

        if (record.Processes.Count == 0)
        {
            throw new InvalidOperationException("没有找到可改道的进程");
        }

        return record;
    }

    private void Apply(TakeoverRecovery record)
    {
        using var policy = new AudioPolicyConfig();
        var applied = 0;
        foreach (var process in record.Processes)
        {
            if (!IsSameProcess(process.ProcessId, process.ProcessPath))
            {
                continue;
            }

            try
            {
                foreach (var role in Roles)
                {
                    policy.SetOutputEndpoint(process.ProcessId, role, record.RelayDeviceId);
                }

                applied++;
            }
            catch (Exception ex)
            {
                _log.Warn("takeover", $"PID {process.ProcessId} 改道失败：{ex.Message}");
            }
        }

        if (applied == 0)
        {
            throw new InvalidOperationException("进程已退出或没有权限改道");
        }
    }

    private bool Restore(TakeoverRecovery record)
    {
        using var policy = new AudioPolicyConfig();
        var failed = 0;
        foreach (var process in record.Processes)
        {
            if (!IsSameProcess(process.ProcessId, process.ProcessPath))
            {
                if (IsProcessAlive(process.ProcessId))
                {
                    // PID 已被别的程序复用，不能按旧记录改它的路由。
                    failed++;
                }

                continue;
            }

            foreach (var original in process.OriginalOverrides)
            {
                try
                {
                    policy.SetOutputEndpoint(process.ProcessId, (AudioRole)original.Role, original.DeviceId);
                }
                catch (Exception ex)
                {
                    failed++;
                    _log.Warn("recovery", $"PID {process.ProcessId} 恢复失败：{ex.Message}");
                }
            }
        }

        return failed == 0;
    }

    private void TryRestore(TakeoverRecovery record)
    {
        try
        {
            Restore(record);
        }
        catch
        {
            // 保留原始改道异常。
        }
    }

    private static bool IsSameProcess(int processId, string? expectedPath)
    {
        if (string.IsNullOrWhiteSpace(expectedPath))
        {
            return IsProcessAlive(processId);
        }

        try
        {
            var actualPath = AppSessionCatalog.TryGetProcessPath(processId);
            return string.IsNullOrWhiteSpace(actualPath) ||
                   string.Equals(actualPath, expectedPath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var inputId in _active.Keys.ToArray())
        {
            Stop(inputId);
        }
    }
}
