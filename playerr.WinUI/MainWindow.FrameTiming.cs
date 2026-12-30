using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Microsoft.UI.Dispatching;

namespace playerr.WinUI;

public sealed partial class MainWindow
{
    private const uint RenderingTimerResolutionMilliseconds = 1;

    // 6 ms ~= 166 updates/sec. This is slightly faster than the 144 Hz
    // display used by the app and bypasses the throttled Rendering callback.
    private const uint ScrollUpdateIntervalMilliseconds = 6;
    private const uint ScrollTimerWaitTimeoutMilliseconds = 100;

    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint WaitableTimerModifyState = 0x00000002;
    private const uint SynchronizeAccess = 0x00100000;
    private const uint WaitObject0 = 0x00000000;
    private const uint WaitFailed = 0xFFFFFFFF;

    private bool _renderingTimerResolutionRequested;
    private uint _lastTimeBeginPeriodResult = uint.MaxValue;
    private uint _lastTimeEndPeriodResult = uint.MaxValue;

    private CancellationTokenSource? _scrollTimerCancellation;
    private DispatcherQueueTimer? _scrollTimerFallback;
    private int _scrollTimerGeneration;
    private int _scrollTickQueued;

    internal bool RenderingTimerResolutionRequested =>
        _renderingTimerResolutionRequested;

    internal uint LastTimeBeginPeriodResult =>
        _lastTimeBeginPeriodResult;

    internal uint LastTimeEndPeriodResult =>
        _lastTimeEndPeriodResult;

    [DllImport(
        "winmm.dll",
        EntryPoint = "timeBeginPeriod",
        ExactSpelling = true)]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport(
        "winmm.dll",
        EntryPoint = "timeEndPeriod",
        ExactSpelling = true)]
    private static extern uint TimeEndPeriod(uint period);

    [DllImport(
        "kernel32.dll",
        EntryPoint = "CreateWaitableTimerExW",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(
        IntPtr timerAttributes,
        string? timerName,
        uint flags,
        uint desiredAccess);

    [DllImport(
        "kernel32.dll",
        EntryPoint = "SetWaitableTimer",
        ExactSpelling = true,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(
        SafeWaitHandle timer,
        ref long dueTime,
        int periodMilliseconds,
        IntPtr completionRoutine,
        IntPtr argument,
        [MarshalAs(UnmanagedType.Bool)] bool resume);

    [DllImport(
        "kernel32.dll",
        EntryPoint = "WaitForSingleObject",
        ExactSpelling = true,
        SetLastError = true)]
    private static extern uint WaitForSingleObject(
        SafeWaitHandle handle,
        uint milliseconds);

    private void BeginRenderingTimerResolution()
    {
        if (_renderingTimerResolutionRequested)
            return;

        try
        {
            _lastTimeBeginPeriodResult =
                TimeBeginPeriod(RenderingTimerResolutionMilliseconds);

            _renderingTimerResolutionRequested =
                _lastTimeBeginPeriodResult == 0;
        }
        catch (DllNotFoundException)
        {
            _renderingTimerResolutionRequested = false;
        }
        catch (EntryPointNotFoundException)
        {
            _renderingTimerResolutionRequested = false;
        }
    }

    private void EndRenderingTimerResolution()
    {
        if (!_renderingTimerResolutionRequested)
            return;

        _renderingTimerResolutionRequested = false;

        try
        {
            _lastTimeEndPeriodResult =
                TimeEndPeriod(RenderingTimerResolutionMilliseconds);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    private void StartScrollUpdateTimer()
    {
        DispatcherQueue dispatcherQueue =
            DispatcherQueue.GetForCurrentThread();

        int generation = Interlocked.Increment(
            ref _scrollTimerGeneration);

        var cancellation = new CancellationTokenSource();
        _scrollTimerCancellation = cancellation;

        Interlocked.Exchange(ref _scrollTickQueued, 0);

        _ = Task.Factory.StartNew(
            () => RunHighResolutionScrollTimer(
                dispatcherQueue,
                generation,
                cancellation),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void StopScrollUpdateTimer()
    {
        Interlocked.Increment(ref _scrollTimerGeneration);

        CancellationTokenSource? cancellation =
            Interlocked.Exchange(
                ref _scrollTimerCancellation,
                null);

        cancellation?.Cancel();

        Interlocked.Exchange(ref _scrollTickQueued, 0);

        DispatcherQueueTimer? fallback = _scrollTimerFallback;
        if (fallback != null)
        {
            fallback.Stop();
            fallback.Tick -= ScrollTimerFallback_Tick;
            _scrollTimerFallback = null;
        }
    }

    private void RunHighResolutionScrollTimer(
        DispatcherQueue dispatcherQueue,
        int generation,
        CancellationTokenSource cancellation)
    {
        CancellationToken token = cancellation.Token;

        try
        {
            using SafeWaitHandle timer = CreateWaitableTimerExW(
                IntPtr.Zero,
                null,
                CreateWaitableTimerHighResolution,
                WaitableTimerModifyState | SynchronizeAccess);

            if (timer.IsInvalid)
            {
                QueueScrollTimerFallback(dispatcherQueue, generation);
                return;
            }

            long dueTime =
                -(long)ScrollUpdateIntervalMilliseconds * 10_000L;

            if (!SetWaitableTimer(
                timer,
                ref dueTime,
                (int)ScrollUpdateIntervalMilliseconds,
                IntPtr.Zero,
                IntPtr.Zero,
                false))
            {
                QueueScrollTimerFallback(dispatcherQueue, generation);
                return;
            }

            DispatcherQueueHandler tickHandler = () =>
            {
                try
                {
                    if (generation ==
                            Volatile.Read(ref _scrollTimerGeneration) &&
                        _renderingScrollActive)
                    {
                        Scroll_Rendering(this, EventArgs.Empty);
                    }
                }
                finally
                {
                    if (generation ==
                        Volatile.Read(ref _scrollTimerGeneration))
                    {
                        Interlocked.Exchange(ref _scrollTickQueued, 0);
                    }
                }
            };

            while (!token.IsCancellationRequested)
            {
                uint waitResult = WaitForSingleObject(
                    timer,
                    ScrollTimerWaitTimeoutMilliseconds);

                if (token.IsCancellationRequested)
                    break;

                if (waitResult == WaitObject0)
                {
                    if (Interlocked.CompareExchange(
                            ref _scrollTickQueued,
                            1,
                            0) == 0 &&
                        !dispatcherQueue.TryEnqueue(
                            DispatcherQueuePriority.High,
                            tickHandler))
                    {
                        Interlocked.Exchange(ref _scrollTickQueued, 0);
                        break;
                    }
                }
                else if (waitResult == WaitFailed)
                {
                    QueueScrollTimerFallback(
                        dispatcherQueue,
                        generation);
                    break;
                }
            }
        }
        catch (DllNotFoundException)
        {
            QueueScrollTimerFallback(dispatcherQueue, generation);
        }
        catch (EntryPointNotFoundException)
        {
            QueueScrollTimerFallback(dispatcherQueue, generation);
        }
        finally
        {
            Interlocked.CompareExchange(
                ref _scrollTimerCancellation,
                null,
                cancellation);

            cancellation.Dispose();
        }
    }

    private void QueueScrollTimerFallback(
        DispatcherQueue dispatcherQueue,
        int generation)
    {
        dispatcherQueue.TryEnqueue(
            DispatcherQueuePriority.High,
            () =>
            {
                if (generation !=
                        Volatile.Read(ref _scrollTimerGeneration) ||
                    !_renderingScrollActive ||
                    _scrollTimerFallback != null)
                {
                    return;
                }

                DispatcherQueueTimer fallback =
                    dispatcherQueue.CreateTimer();

                fallback.Interval = TimeSpan.FromMilliseconds(
                    ScrollUpdateIntervalMilliseconds);

                fallback.IsRepeating = true;
                fallback.Tick += ScrollTimerFallback_Tick;

                _scrollTimerFallback = fallback;
                fallback.Start();
            });
    }

    private void ScrollTimerFallback_Tick(
        DispatcherQueueTimer sender,
        object args)
    {
        if (_renderingScrollActive)
            Scroll_Rendering(this, args);
    }
}
