using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MixLoom.Engine.AudioCapture;

/// <summary>
/// 进程回环采集（Windows 10 Build 20348+）：不改应用输出，直接拿目标进程树的渲染流。
/// 激活走 ActivateAudioInterfaceAsync + AUDIOCLIENT_ACTIVATION_PARAMS，必须在自己创建的
/// MTA 线程上完成，激活回调也由该线程泵入。输出固定 16bit / 48k / 2ch，
/// 由 AUTOCONVERTPCM 让音频引擎完成设备格式转换。
/// </summary>
internal sealed class ProcessLoopbackCapture : IDisposable
{
    private const int AuditclntStreamFlagsLoopback = 0x00020000;
    private const int AuditclntStreamFlagsEventCallback = 0x00040000;
    private const int AuditclntStreamFlagsAutoConvertPcm = unchecked((int)0x80000000);
    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");

    private readonly int _processId;
    private readonly bool _includeProcessTree;
    private IProcessAudioClient? _audioClient;
    private IProcessCaptureClient? _captureClient;
    private Thread? _captureThread;
    private AutoResetEvent? _sampleEvent;
    private CancellationTokenSource? _stopCts;
    private int _disposed;

    public ProcessLoopbackCapture(int processId, bool includeProcessTree = true)
    {
        if (Environment.OSVersion.Version.Build < 20348)
        {
            throw new PlatformNotSupportedException("进程回环需要 Windows 10 Build 20348 或更高版本。");
        }

        _processId = processId;
        _includeProcessTree = includeProcessTree;
        WaveFormat = new WaveFormat(48000, 16, 2);
    }

    public WaveFormat WaveFormat { get; }

    public int ProcessId => _processId;

    public event EventHandler<WaveInEventArgs>? DataAvailable;

    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _stopCts = new CancellationTokenSource();
        _sampleEvent = new AutoResetEvent(false);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _captureThread = new Thread(() => CaptureThreadMain(ready))
        {
            IsBackground = true,
            Name = "MixLoom Process Loopback"
        };
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();

        if (!ready.Task.Wait(TimeSpan.FromSeconds(5)))
        {
            Stop();
            JoinCaptureThread();
            throw new TimeoutException("进程回环初始化超时，请确认应用仍在运行并正在播放声音。");
        }

        ready.Task.GetAwaiter().GetResult();
    }

    public void Stop()
    {
        var cts = _stopCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            return;
        }

        cts.Cancel();
        _sampleEvent?.Set();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        JoinCaptureThread();
        if (_captureThread is not null && !_captureThread.IsAlive)
        {
            _sampleEvent?.Dispose();
            _stopCts?.Dispose();
            _sampleEvent = null;
            _stopCts = null;
        }
    }

    private void JoinCaptureThread()
    {
        if (_captureThread is null || Environment.CurrentManagedThreadId == _captureThread.ManagedThreadId)
        {
            return;
        }

        _captureThread.Join(3000);
    }

    private void CaptureThreadMain(TaskCompletionSource ready)
    {
        Exception? error = null;
        try
        {
            ActivateAndStart();
            ready.TrySetResult();
            CaptureLoop();
        }
        catch (Exception ex)
        {
            error = ex;
            ready.TrySetException(ex);
        }
        finally
        {
            try
            {
                _audioClient?.Stop();
            }
            catch
            {
                // 释放阶段不关心返回值。
            }

            if (_captureClient is not null)
            {
                Marshal.ReleaseComObject(_captureClient);
                _captureClient = null;
            }

            if (_audioClient is not null)
            {
                Marshal.ReleaseComObject(_audioClient);
                _audioClient = null;
            }

            RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
        }
    }

    private void ActivateAndStart()
    {
        var activationParams = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.PROCESS_LOOPBACK,
            ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
            {
                TargetProcessId = (uint)_processId,
                ProcessLoopbackMode = _includeProcessTree
                    ? PROCESS_LOOPBACK_MODE.INCLUDE_TARGET_PROCESS_TREE
                    : PROCESS_LOOPBACK_MODE.EXCLUDE_TARGET_PROCESS_TREE
            }
        };

        var activationSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        var activationPtr = Marshal.AllocHGlobal(activationSize);
        var propVariantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PROPVARIANT>());
        var activationReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ActivationHandler(activationReady);
        try
        {
            Marshal.StructureToPtr(activationParams, activationPtr, false);
            var propVariant = new PROPVARIANT
            {
                vt = 65, // VT_BLOB
                blobSize = activationSize,
                blobData = activationPtr
            };
            Marshal.StructureToPtr(propVariant, propVariantPtr, false);
            var iidAudioClient = IidAudioClient;
            var result = ActivateAudioInterfaceAsync(
                @"VAD\Process_Loopback",
                ref iidAudioClient,
                propVariantPtr,
                handler,
                out _);
            Marshal.ThrowExceptionForHR(result);
            if (!activationReady.Task.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("进程回环激活超时。");
            }

            activationReady.Task.GetAwaiter().GetResult();
            _audioClient = handler.AudioClient
                           ?? throw new InvalidOperationException("进程回环激活未返回音频客户端。");
        }
        finally
        {
            Marshal.DestroyStructure<PROPVARIANT>(propVariantPtr);
            Marshal.FreeHGlobal(propVariantPtr);
            Marshal.DestroyStructure<AUDIOCLIENT_ACTIVATION_PARAMS>(activationPtr);
            Marshal.FreeHGlobal(activationPtr);
        }

        var formatPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
        try
        {
            Marshal.StructureToPtr(new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = 2,
                nSamplesPerSec = 48000,
                wBitsPerSample = 16,
                nBlockAlign = 4,
                nAvgBytesPerSec = 192000,
                cbSize = 0
            }, formatPtr, false);

            var sessionGuid = Guid.Empty;
            var hr = _audioClient.Initialize(
                AudioClientShareMode.Shared,
                unchecked((AudioClientStreamFlags)(AuditclntStreamFlagsLoopback |
                                                    AuditclntStreamFlagsEventCallback |
                                                    AuditclntStreamFlagsAutoConvertPcm)),
                0,
                0,
                formatPtr,
                ref sessionGuid);
            Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            Marshal.FreeHGlobal(formatPtr);
        }

        var captureGuid = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        Marshal.ThrowExceptionForHR(_audioClient.GetService(ref captureGuid, out var captureObject));
        _captureClient = (IProcessCaptureClient)captureObject;
        Marshal.ThrowExceptionForHR(_audioClient.SetEventHandle(_sampleEvent!.SafeWaitHandle.DangerousGetHandle()));
        Marshal.ThrowExceptionForHR(_audioClient.Start());
    }

    private void CaptureLoop()
    {
        var buffer = new byte[192000];
        while (!_stopCts!.IsCancellationRequested)
        {
            _sampleEvent!.WaitOne(100);
            while (!_stopCts.IsCancellationRequested)
            {
                var hr = _captureClient!.GetNextPacketSize(out var frames);
                if (hr < 0)
                {
                    Marshal.ThrowExceptionForHR(hr);
                }

                if (frames == 0)
                {
                    break;
                }

                hr = _captureClient.GetBuffer(out var data, out frames, out var flags, out _, out _);
                if (hr < 0)
                {
                    Marshal.ThrowExceptionForHR(hr);
                }

                var bytes = checked((int)frames * WaveFormat.BlockAlign);
                if ((flags & AudioClientBufferFlags.Silent) == 0 && bytes > 0)
                {
                    if (bytes > buffer.Length)
                    {
                        buffer = new byte[bytes];
                    }

                    Marshal.Copy(data, buffer, 0, bytes);
                    DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, bytes));
                }

                _captureClient.ReleaseBuffer(frames);
            }
        }
    }

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        string deviceInterfacePath,
        ref Guid interfaceId,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport]
    [Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject
    {
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly TaskCompletionSource _tcs;

        public ActivationHandler(TaskCompletionSource tcs) => _tcs = tcs;

        public IProcessAudioClient? AudioClient { get; private set; }

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                operation.GetActivateResult(out var hr, out var activated);
                Marshal.ThrowExceptionForHR(hr);
                AudioClient = activated as IProcessAudioClient;
                if (AudioClient is null)
                {
                    throw new InvalidCastException("激活结果不是音频客户端。");
                }

                _tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public int blobSize;
        [FieldOffset(16)] public IntPtr blobData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public AUDIOCLIENT_ACTIVATION_TYPE ActivationType;
        public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
    }

    private enum AUDIOCLIENT_ACTIVATION_TYPE
    {
        DEFAULT = 0,
        PROCESS_LOOPBACK = 1
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
    {
        public uint TargetProcessId;
        public PROCESS_LOOPBACK_MODE ProcessLoopbackMode;
    }

    private enum PROCESS_LOOPBACK_MODE
    {
        INCLUDE_TARGET_PROCESS_TREE = 0,
        EXCLUDE_TARGET_PROCESS_TREE = 1
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProcessAudioClient
    {
        [PreserveSig]
        int Initialize(
            AudioClientShareMode shareMode,
            AudioClientStreamFlags streamFlags,
            long bufferDuration,
            long periodicity,
            IntPtr format,
            ref Guid sessionGuid);

        int GetBufferSize(out uint bufferSize);

        long GetStreamLatency();

        int GetCurrentPadding(out int currentPadding);

        int IsFormatSupported(AudioClientShareMode shareMode, IntPtr format, out IntPtr closestFormat);

        int GetMixFormat(out IntPtr format);

        int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        int Start();

        int Stop();

        int Reset();

        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService([In] ref Guid interfaceId, [Out, MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProcessCaptureClient
    {
        [PreserveSig]
        int GetBuffer(
            out IntPtr dataBuffer,
            out int framesToRead,
            out AudioClientBufferFlags flags,
            out long devicePosition,
            out long qpcPosition);

        int ReleaseBuffer(int framesRead);

        int GetNextPacketSize(out int framesInNextPacket);
    }
}
