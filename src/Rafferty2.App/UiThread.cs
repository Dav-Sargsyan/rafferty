using System.Collections.Concurrent;
using static Rafferty2.App.Native;

namespace Rafferty2.App;

/// <summary>
/// Runs the Win32 message loop and lets other threads queue work onto it. Awaits started on the UI
/// thread come back to it, which WebView2 requires: its objects may only be touched from the thread
/// that created them.
/// </summary>
internal sealed unsafe class UiThread : SynchronizationContext
{
    public const uint WM_RUN_QUEUED = WM_APP + 7;
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private nint _hwnd;

    public static new UiThread Current { get; private set; } = null!;

    public static UiThread Install()
    {
        Current = new UiThread();
        SetSynchronizationContext(Current);
        return Current;
    }

    /// <summary>The window that receives the wake-up message. Work queued before it exists runs once it is attached.</summary>
    public void Attach(nint hwnd)
    {
        _hwnd = hwnd;
        if (!_queue.IsEmpty) PostMessage(_hwnd, WM_RUN_QUEUED, 0, 0);
    }

    public bool IsCurrent => Environment.CurrentManagedThreadId == _threadId;

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        if (_hwnd != 0) PostMessage(_hwnd, WM_RUN_QUEUED, 0, 0);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (IsCurrent) { d(state); return; }
        using var done = new ManualResetEventSlim();
        Exception? error = null;
        Post(_ => { try { d(state); } catch (Exception ex) { error = ex; } finally { done.Set(); } }, null);
        done.Wait();
        if (error is not null) throw new AggregateException(error);
    }

    public override SynchronizationContext CreateCopy() => this;

    public void Run(Action action) => Post(_ => action(), null);

    /// <summary>Runs queued work. Called by the window procedure on <see cref="WM_RUN_QUEUED"/>.</summary>
    public void Drain()
    {
        while (_queue.TryDequeue(out var item))
        {
            try { item.Callback(item.State); }
            catch (Exception ex) { Program.Report(ex); }
        }
    }

    public static int Loop()
    {
        MSG msg;
        while (GetMessage(&msg, 0, 0, 0) > 0)
        {
            TranslateMessage(&msg);
            DispatchMessage(&msg);
        }
        return (int)msg.wParam;
    }
}
