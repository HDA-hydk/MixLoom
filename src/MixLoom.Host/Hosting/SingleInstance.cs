namespace MixLoom.Host.Hosting;

/// <summary>
/// 单实例：第二个实例不弹窗，只唤醒已经存在的窗口。
/// 音频程序被启动两次会抢同一批端点，这是必须挡住的。
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _signal;
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _listener;
    private bool _disposed;

    private SingleInstance(Mutex mutex, EventWaitHandle signal, Action onSecondInstance)
    {
        _mutex = mutex;
        _signal = signal;
        _listener = new Thread(() =>
        {
            var handles = new[] { _signal, _stop.Token.WaitHandle };
            while (true)
            {
                var index = WaitHandle.WaitAny(handles);
                if (index != 0)
                {
                    return;
                }

                try
                {
                    onSecondInstance();
                }
                catch
                {
                    // 唤醒失败不影响首个实例继续运行。
                }
            }
        })
        {
            IsBackground = true,
            Name = "MixLoom Single Instance"
        };

        _listener.Start();
    }

    /// <summary>拿到实例返回对象；已有实例在运行时唤醒它并返回 null。</summary>
    public static SingleInstance? Acquire(string name, Action onSecondInstance)
    {
        // 内核对象同名但类型不同会直接抛，互斥量与事件必须用不同的名字。
        var mutexName = name + ".mutex";
        var signalName = name + ".signal";
        var mutex = new Mutex(true, mutexName, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            SignalExisting(signalName);
            return null;
        }

        var signal = new EventWaitHandle(false, EventResetMode.AutoReset, signalName);
        return new SingleInstance(mutex, signal, onSecondInstance);
    }

    private static void SignalExisting(string name)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var handle = EventWaitHandle.OpenExisting(name);
                handle.Set();
                return;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                Thread.Sleep(50);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        if (_listener.ManagedThreadId != Environment.CurrentManagedThreadId)
        {
            _listener.Join(500);
        }

        _signal.Dispose();
        _mutex.ReleaseMutex();
        _mutex.Dispose();
        _stop.Dispose();
    }
}
