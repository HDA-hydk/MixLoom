using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MixLoom.Engine.AppRouting;

public enum AudioRole
{
    Console = 0,
    Multimedia = 1,
    Communications = 2
}

/// <summary>
/// MMDevice ID 与按应用音频策略里的设备字符串互转。
/// 策略接口使用 "\\?\SWD#MMDEVAPI#..." 形式，带接口 GUID 后缀。
/// </summary>
public static class PolicyDeviceId
{
    public const string RenderInterfaceId = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    public const string CaptureInterfaceId = "#{2eef81be-33fa-4800-9670-1cd474972c3f}";
    private const string MmDevicePrefix = @"\\?\SWD#MMDEVAPI#";

    public static string PackRender(string? deviceId) => Pack(deviceId, RenderInterfaceId);

    public static string? Unpack(string? policyDeviceId)
    {
        if (string.IsNullOrWhiteSpace(policyDeviceId))
        {
            return null;
        }

        var value = policyDeviceId;
        if (value.StartsWith(MmDevicePrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[MmDevicePrefix.Length..];
        }

        foreach (var interfaceId in new[] { RenderInterfaceId, CaptureInterfaceId })
        {
            if (value.EndsWith(interfaceId, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^interfaceId.Length];
                break;
            }
        }

        return value;
    }

    private static string Pack(string? deviceId, string interfaceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return string.Empty;
        }

        if (deviceId.StartsWith(MmDevicePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return deviceId;
        }

        return MmDevicePrefix + deviceId + interfaceId;
    }
}

/// <summary>
/// Windows 按应用的输出路由策略（Windows.Media.Internal.AudioPolicyConfig）。
/// 这是接管改道的核心：写之前必须先落恢复记录，任何失败都要还原。
/// </summary>
public sealed class AudioPolicyConfig : IDisposable
{
    private const int SetPersistedDefaultEndpointIndex = 25;
    private const int GetPersistedDefaultEndpointIndex = 26;
    private const int ErrorNotFound = unchecked((int)0x80070490);
    private static readonly Guid PolicyConfig21H2 = new("ab3d4648-e242-459f-b02f-541c70306324");
    private static readonly Guid PolicyConfigDownlevel = new("2a59116d-6c4f-45e0-a74f-707e3fef9258");

    private IntPtr _factory;

    public AudioPolicyConfig()
    {
        var classId = "Windows.Media.Internal.AudioPolicyConfig";
        var build = Environment.OSVersion.Version.Build;
        var iid = build >= 21390 ? PolicyConfig21H2 : PolicyConfigDownlevel;
        using var classIdHString = new HString(classId);
        var hr = RoGetActivationFactory(classIdHString.DangerousGetHandle(), ref iid, out _factory);
        if (hr < 0)
        {
            throw new Win32Exception(hr, $"无法激活 Windows 按应用音频策略接口：0x{hr & 0xFFFFFFFF:X8}");
        }
    }

    public string? GetOutputEndpoint(int processId, AudioRole role)
    {
        var get = GetDelegate<GetEndpointDelegate>(GetPersistedDefaultEndpointIndex);
        var hr = get(_factory, (uint)processId, 0, (int)role, out var hstring);
        if (hr == ErrorNotFound || hstring == IntPtr.Zero)
        {
            if (hstring != IntPtr.Zero)
            {
                WindowsDeleteString(hstring);
            }

            return null;
        }

        if (hr < 0)
        {
            throw new Win32Exception(hr, $"读取 PID {processId} 的应用输出路由失败：0x{hr & 0xFFFFFFFF:X8}");
        }

        try
        {
            return PolicyDeviceId.Unpack(HStringToString(hstring));
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
    }

    /// <summary>deviceId 传 null 表示清除该进程的按应用覆盖，回到系统默认。</summary>
    public void SetOutputEndpoint(int processId, AudioRole role, string? deviceId)
    {
        using var hstring = new HString(PolicyDeviceId.PackRender(deviceId));
        var set = GetDelegate<SetEndpointDelegate>(SetPersistedDefaultEndpointIndex);
        var hr = set(_factory, (uint)processId, 0, (int)role, hstring.DangerousGetHandle());
        if (hr < 0)
        {
            throw new Win32Exception(hr, $"设置 PID {processId} 的应用输出路由失败：0x{hr & 0xFFFFFFFF:X8}");
        }
    }

    public void Dispose()
    {
        var factory = Interlocked.Exchange(ref _factory, IntPtr.Zero);
        if (factory == IntPtr.Zero)
        {
            return;
        }

        var vtable = Marshal.ReadIntPtr(factory);
        var releasePtr = Marshal.ReadIntPtr(vtable, 2 * IntPtr.Size);
        var release = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(releasePtr);
        release(factory);
    }

    private T GetDelegate<T>(int vtableIndex) where T : Delegate
    {
        if (_factory == IntPtr.Zero)
        {
            throw new ObjectDisposedException(nameof(AudioPolicyConfig));
        }

        var vtable = Marshal.ReadIntPtr(_factory);
        var function = Marshal.ReadIntPtr(vtable, vtableIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(function);
    }

    private static string? HStringToString(IntPtr hstring)
    {
        var buffer = WindowsGetStringRawBuffer(hstring, out var length);
        return buffer == IntPtr.Zero ? null : Marshal.PtrToStringUni(buffer, (int)length);
    }

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetEndpointDelegate(IntPtr @this, uint processId, int dataFlow, int role, IntPtr deviceId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetEndpointDelegate(IntPtr @this, uint processId, int dataFlow, int role, out IntPtr deviceId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr @this);

    private sealed class HString : IDisposable
    {
        private IntPtr _handle;

        public HString(string value)
        {
            var hr = WindowsCreateString(value, (uint)value.Length, out _handle);
            if (hr < 0)
            {
                throw new Win32Exception(hr, "WindowsCreateString 失败");
            }
        }

        public IntPtr DangerousGetHandle() => _handle;

        public void Dispose()
        {
            var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (handle != IntPtr.Zero)
            {
                WindowsDeleteString(handle);
            }
        }
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);
}
