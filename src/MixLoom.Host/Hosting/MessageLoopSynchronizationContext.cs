using System.Collections.Concurrent;

namespace MixLoom.Host.Hosting;

/// <summary>
/// 纯 Win32 消息循环没有 SynchronizationContext，而 WebView2 的异步初始化
/// 必须回到创建窗口的线程才能碰 Controller。这里用一个自投递消息把回调拉回 UI 线程。
/// </summary>
internal sealed class MessageLoopSynchronizationContext : SynchronizationContext
{
    public const uint DrainMessage = NativeMethods.WmApp + 3;

    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

    public IntPtr TargetWindow { get; set; }

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        if (TargetWindow != IntPtr.Zero)
        {
            NativeMethods.PostMessage(TargetWindow, DrainMessage, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public override void Send(SendOrPostCallback d, object? state) =>
        throw new NotSupportedException("同步回调会阻塞消息循环，宿主不使用。");

    public override SynchronizationContext CreateCopy() => this;

    public void Drain()
    {
        while (_queue.TryDequeue(out var item))
        {
            try
            {
                item.Callback(item.State);
            }
            catch
            {
                // 单个回调异常不应该中断整个消息泵。
            }
        }
    }
}
