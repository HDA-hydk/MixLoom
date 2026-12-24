using System.ComponentModel;
using System.Runtime.InteropServices;
using MixLoom.Engine.Contracts;
using MixLoom.Engine.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MixLoom.Engine.AudioDevices;

/// <summary>
/// 系统默认设备锁定。Windows 没有"禁止切换默认设备"的公开接口，
/// 因此这里监听默认设备变化并立刻改回锁定目标，另由命令线程按低频节拍兜底。
/// 所有 COM 调用都必须在命令线程上执行：Initialize / Apply / Dispose。
/// 任何失败只记录日志，绝不抛到命令链上。
/// </summary>
public sealed class DefaultDeviceLock : IDisposable
{
    private readonly EngineLog _log;
    private readonly Action<Action> _post;

    private MMDeviceEnumerator? _enumerator;
    private NotificationClient? _client;
    private PolicyConfigEndpoint? _policy;
    private string? _outputTarget;
    private string? _inputTarget;
    private string? _lastWarn;
    private DateTimeOffset _lastWarnAt = DateTimeOffset.MinValue;
    private int _renderCorrections;
    private int _captureCorrections;
    private long _renderWindowStart;
    private long _captureWindowStart;
    private long _renderCooldownUntil;
    private long _captureCooldownUntil;
    private int _disposed;

    public DefaultDeviceLock(EngineLog log, Action<Action> post)
    {
        _log = log;
        _post = post;
    }

    public bool HasTargets => _outputTarget is not null || _inputTarget is not null;

    /// <summary>
    /// 系统默认设备发生变化的通知（无论是否在锁定）。由命令线程执行，
    /// 宿主用它刷新端点与快照，界面上的「系统默认」标记才不会停在旧设备上。
    /// </summary>
    public Action? DefaultChanged { get; set; }

    public void Initialize()
    {
        if (Volatile.Read(ref _disposed) != 0 || _enumerator is not null)
        {
            return;
        }

        try
        {
            var enumerator = new MMDeviceEnumerator();
            var client = new NotificationClient(this);
            var hr = enumerator.RegisterEndpointNotificationCallback(client);
            if (hr < 0)
            {
                _log.Warn("devices", $"默认设备变化监听注册失败：0x{hr & 0xFFFFFFFF:X8}，改为定时兜底");
            }
            else
            {
                _log.Info("devices", "默认设备变化监听已启动");
            }

            _client = client;
            _enumerator = enumerator;
        }
        catch (Exception ex)
        {
            _log.Warn("devices", $"默认设备变化监听不可用：{ex.Message}");
        }

        try
        {
            _policy ??= new PolicyConfigEndpoint();
        }
        catch (Exception ex)
        {
            // 没有策略接口就只能记录，锁定降级为"不生效"，不影响音频图。
            _log.Warn("devices", $"系统默认设备无法改写：{ex.Message}");
        }
    }

    /// <summary>设置锁定目标；null 表示该方向不锁定。</summary>
    public void SetTargets(string? outputDeviceId, string? inputDeviceId)
    {
        _outputTarget = string.IsNullOrEmpty(outputDeviceId) ? null : outputDeviceId;
        _inputTarget = string.IsNullOrEmpty(inputDeviceId) ? null : inputDeviceId;
    }

    /// <summary>把被系统改掉的默认设备改回锁定目标。只在命令线程调用。</summary>
    public void Apply()
    {
        if (Volatile.Read(ref _disposed) != 0 || _enumerator is null)
        {
            return;
        }

        Enforce(AudioFlow.Render, _outputTarget);
        Enforce(AudioFlow.Capture, _inputTarget);
    }

    private void Enforce(AudioFlow flow, string? target)
    {
        if (target is null)
        {
            return;
        }

        var render = flow == AudioFlow.Render;
        var now = Environment.TickCount64;

        // 和别的程序/驱动互相改默认设备时，每次回写都会让系统所有音频流迁移一次，
        // 那在 Audiosrv 里是很重的操作（实测能把占用顶到 30%）。短时间连续被改写就退避。
        if (now < (render ? _renderCooldownUntil : _captureCooldownUntil))
        {
            return;
        }

        var current = ReadDefault(flow);
        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
        {
            if (render)
            {
                _renderCorrections = 0;
            }
            else
            {
                _captureCorrections = 0;
            }

            return;
        }

        if (_policy is null)
        {
            Warn("系统默认设备被改动，但当前系统不允许改写默认设备");
            return;
        }

        try
        {
            _policy.SetDefaultEndpoint(target);
            var corrections = (render ? _renderCorrections : _captureCorrections) + 1;
            var windowStart = render ? _renderWindowStart : _captureWindowStart;
            if (now - windowStart > 30000)
            {
                corrections = 1;
                windowStart = now;
            }

            if (render)
            {
                _renderCorrections = corrections;
                _renderWindowStart = windowStart;
            }
            else
            {
                _captureCorrections = corrections;
                _captureWindowStart = windowStart;
            }

            if (corrections >= 3)
            {
                const int cooldown = 60000;
                if (render)
                {
                    _renderCorrections = 0;
                    _renderCooldownUntil = now + cooldown;
                }
                else
                {
                    _captureCorrections = 0;
                    _captureCooldownUntil = now + cooldown;
                }

                _log.Warn(
                    "devices",
                    $"系统默认{(render ? "播放" : "录音")}设备在 30 秒内被反复改写 3 次，已暂停锁定 60 秒（避免和设备/驱动来回抢，拖高 Windows 音频服务占用）");
                return;
            }

            _log.Info(
                "devices",
                $"系统默认{(render ? "播放" : "录音")}设备被改为「{Describe(current)}」，已改回锁定目标「{Describe(target)}」");
        }
        catch (Exception ex)
        {
            Warn($"锁定系统默认{(render ? "播放" : "录音")}设备失败：{ex.Message}");
        }
    }

    /// <summary>把端点 id 变成友好名，日志里才能看出是谁把默认设备抢走了。</summary>
    private string Describe(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId) || _enumerator is null)
        {
            return deviceId ?? "（无）";
        }

        try
        {
            using var device = _enumerator.GetDevice(deviceId);
            return device.FriendlyName;
        }
        catch
        {
            return deviceId;
        }
    }

    private string? ReadDefault(AudioFlow flow)
    {
        try
        {
            using var device = _enumerator!.GetDefaultAudioEndpoint(
                flow == AudioFlow.Render ? DataFlow.Render : DataFlow.Capture,
                Role.Multimedia);
            return device.ID;
        }
        catch
        {
            // 设备被全部拔出时没有默认端点，等下一次变化再试。
            return null;
        }
    }

    /// <summary>锁定失败会每 2 秒重试一次，日志按内容去重，避免刷屏。</summary>
    private void Warn(string message)
    {
        var now = DateTimeOffset.Now;
        if (string.Equals(message, _lastWarn, StringComparison.Ordinal) &&
            now - _lastWarnAt < TimeSpan.FromMinutes(2))
        {
            return;
        }

        _lastWarn = message;
        _lastWarnAt = now;
        _log.Warn("devices", message);
    }

    /// <summary>COM 回调线程只负责把"该检查了"排进命令队列。</summary>
    private void OnDefaultChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // 先纠偏（有锁定目标时），再通知宿主刷新；两者都只在命令线程执行。
        if (HasTargets)
        {
            _post(Apply);
        }

        var notify = DefaultChanged;
        if (notify is not null)
        {
            _post(notify);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (_enumerator is not null && _client is not null)
            {
                _enumerator.UnregisterEndpointNotificationCallback(_client);
            }
        }
        catch
        {
            // 注销失败只影响回调，进程退出时系统会回收。
        }

        _client = null;
        _enumerator?.Dispose();
        _enumerator = null;
        _policy?.Dispose();
        _policy = null;
    }

    private sealed class NotificationClient : IMMNotificationClient
    {
        private readonly DefaultDeviceLock _owner;

        public NotificationClient(DefaultDeviceLock owner) => _owner = owner;

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) =>
            _owner.OnDefaultChanged();

        public void OnDeviceAdded(string pwstrDeviceId)
        {
        }

        public void OnDeviceRemoved(string deviceId)
        {
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
        }
    }
}

/// <summary>
/// 未公开的 IPolicyConfig（CLSID 870af99c-…）：只有它能改写系统默认端点。
/// 用 vtable 直调，避免为未公开接口声明整份 COM 接口。
/// </summary>
internal sealed class PolicyConfigEndpoint : IDisposable
{
    /// <summary>IPolicyConfig 的 SetDefaultEndpoint 在 vtable 里的序号（IUnknown 之后第 11 个）。</summary>
    private const int SetDefaultEndpointIndex = 13;

    private const uint ClsContextAll = 0x17;

    private static readonly Guid ClassId = new("870af99c-171d-4f9e-af0d-e63df40c2bc9");
    private static readonly Guid InterfaceId = new("f8679f50-850a-41cf-9c72-430f290290c8");

    private IntPtr _instance;

    public PolicyConfigEndpoint()
    {
        var classId = ClassId;
        var interfaceId = InterfaceId;
        var hr = CoCreateInstance(ref classId, IntPtr.Zero, ClsContextAll, ref interfaceId, out var instance);
        if (hr < 0)
        {
            throw new Win32Exception(hr, $"无法创建系统音频策略接口：0x{hr & 0xFFFFFFFF:X8}");
        }

        _instance = instance;
    }

    /// <summary>把端点设为系统默认。控制台/多媒体/通信三个角色各设一次，避免只生效一个。</summary>
    public void SetDefaultEndpoint(string deviceId)
    {
        if (_instance == IntPtr.Zero)
        {
            throw new ObjectDisposedException(nameof(PolicyConfigEndpoint));
        }

        var set = GetDelegate<SetEndpointDelegate>(SetDefaultEndpointIndex);
        for (var role = 0; role <= 2; role++)
        {
            var hr = set(_instance, deviceId, role);
            if (hr < 0)
            {
                throw new Win32Exception(hr, $"设置系统默认设备失败：0x{hr & 0xFFFFFFFF:X8}");
            }
        }
    }

    private T GetDelegate<T>(int vtableIndex) where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(_instance);
        var function = Marshal.ReadIntPtr(vtable, vtableIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(function);
    }

    public void Dispose()
    {
        var instance = Interlocked.Exchange(ref _instance, IntPtr.Zero);
        if (instance == IntPtr.Zero)
        {
            return;
        }

        var vtable = Marshal.ReadIntPtr(instance);
        var releasePtr = Marshal.ReadIntPtr(vtable, 2 * IntPtr.Size);
        var release = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(releasePtr);
        release(instance);
    }

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int CoCreateInstance(
        ref Guid classId,
        IntPtr outer,
        uint clsContext,
        ref Guid interfaceId,
        out IntPtr instance);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetEndpointDelegate(IntPtr @this, [MarshalAs(UnmanagedType.LPWStr)] string deviceName, int role);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr @this);
}
