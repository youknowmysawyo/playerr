using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using playerr.WinUI.Layouts;
using Microsoft.Win32;
using Windows.Foundation;
using Windows.Graphics.Display;

namespace playerr.WinUI;

/// <summary>
/// Собирает измерения прокрутки только во время явного диагностического захвата.
/// Не записывает музыкальные названия и содержимое библиотеки.
/// </summary>
internal sealed class ScrollDiagnostics : IDisposable
{
    private const int MaximumFrames = 30000;
    private const int MaximumVisualSamples = 10000;
    private const int MaximumEvents = 4000;
    private static readonly TimeSpan DispatcherProbeInterval =
        TimeSpan.FromMilliseconds(100);

    private readonly List<FrameSample> _frames = new();
    private readonly List<DispatcherSample> _dispatcherSamples = new();
    private readonly List<RowVisualSample> _visualSamples = new();
    private readonly List<string> _events = new();
    private readonly Dictionary<string, DurationStats> _layoutStats =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _layoutDecisions =
        new(StringComparer.Ordinal);
    private readonly HashSet<Image> _trackedImages = new();

    private DispatcherQueueTimer? _dispatcherTimer;
    private ArcTrackLayout? _layout;
    private Grid? _root;
    private ItemsRepeater? _repeater;
    private Process? _process;

    private DateTime _startedUtc;
    private DateTime _stoppedUtc;
    private long _captureStartTicks;
    private long _lastFrameTicks;
    private long _lastVisualSampleTicks;
    private long _lastDispatcherExpectedTicks;
    private long _frameSequence;
    private long _rootLayoutUpdatedCount;

    private TimeSpan _processCpuAtStart;
    private long _allocatedBytesAtStart;
    private long _privateBytesAtStart;
    private long _workingSetAtStart;
    private int _gc0AtStart;
    private int _gc1AtStart;
    private int _gc2AtStart;

    private int _imageLoaded;
    private int _imageUnloaded;
    private int _imageOpened;
    private int _imageFailed;

    private bool _frameTruncated;
    private bool _visualTruncated;
    private bool _eventTruncated;
    private bool _dispatcherTruncated;
    private bool _disposed;

    private double _displayRefreshRate;
    private uint _displayWidth;
    private uint _displayHeight;
    private double _rasterizationScale;
    private double _rootWidth;
    private double _rootHeight;
    private int _trackCount;
    private bool _rootLayoutRounding;
    private bool _repeaterLayoutRounding;
    private bool _timerResolutionRequestedAtStart;
    private uint _timeBeginPeriodResultAtStart;
    private uint _timeEndPeriodResultAtStart;

    public bool IsCapturing { get; private set; }

    public void Start(
        ArcTrackLayout layout,
        Grid root,
        ItemsRepeater repeater,
        int trackCount,
        bool timerResolutionRequested,
        uint timeBeginPeriodResult,
        uint timeEndPeriodResult)
    {
        if (IsCapturing)
            return;

        ClearCaptureData();

        _layout = layout;
        _root = root;
        _repeater = repeater;
        _trackCount = trackCount;

        _startedUtc = DateTime.UtcNow;
        _captureStartTicks = Stopwatch.GetTimestamp();
        _lastFrameTicks = 0;
        _lastVisualSampleTicks = 0;
        _frameSequence = 0;
        _rootLayoutUpdatedCount = 0;

        _timerResolutionRequestedAtStart = timerResolutionRequested;
        _timeBeginPeriodResultAtStart = timeBeginPeriodResult;
        _timeEndPeriodResultAtStart = timeEndPeriodResult;

        _rootWidth = root.ActualWidth;
        _rootHeight = root.ActualHeight;
        _rootLayoutRounding = root.UseLayoutRounding;
        _repeaterLayoutRounding = repeater.UseLayoutRounding;
        _rasterizationScale = root.XamlRoot?.RasterizationScale ?? 0.0;

        try
        {
            DisplayInformation display = DisplayInformation.GetForCurrentView();
            _displayWidth = display.ScreenWidthInRawPixels;
            _displayHeight = display.ScreenHeightInRawPixels;
        }
        catch
        {
            _displayWidth = 0;
            _displayHeight = 0;
        }

        _displayRefreshRate = QueryPrimaryDisplayRefreshRate();

        _process = Process.GetCurrentProcess();
        _processCpuAtStart = _process.TotalProcessorTime;
        _allocatedBytesAtStart = GC.GetTotalAllocatedBytes(false);
        _privateBytesAtStart = SafeGetPrivateBytes(_process);
        _workingSetAtStart = SafeGetWorkingSet(_process);
        _gc0AtStart = GC.CollectionCount(0);
        _gc1AtStart = GC.CollectionCount(1);
        _gc2AtStart = GC.CollectionCount(2);

        IsCapturing = true;
        layout.SetDiagnostics(this);
        layout.BeginDiagnosticsCapture();

        root.LayoutUpdated += Root_LayoutUpdated;

        StartDispatcherProbe();

        AddEvent(
            "CAPTURE_START",
            $"tracks={trackCount}; root={F(_rootWidth)}x{F(_rootHeight)}; refresh={F(_displayRefreshRate)}Hz");
    }

    public long GetCaptureStartTimestamp() =>
        _captureStartTicks;

    public void RecordConfiguration(
        string name,
        string details)
    {
        AddEvent("CONFIG_" + name, details);
    }

    public void RecordDiagnosticError(
        string category,
        string details)
    {
        AddEvent("DIAGNOSTIC_ERROR_" + category, details);
    }

    public void RecordTimerResolutionAction(
        string action,
        uint result,
        bool requested)
    {
        if (!IsCapturing)
            return;

        AddEvent(
            "TIMER_RESOLUTION",
            $"{action}; result={result}; requestActive={requested}");
    }

    public long BeginRenderingFrame(
        long timestamp,
        double rawDeltaMilliseconds,
        double position,
        double velocity,
        double snapTarget,
        bool isSnapping,
        bool isMiddleDragScrolling,
        bool isOutsideBounds,
        int pendingImpulseRampCount,
        bool timerResolutionRequested)
    {
        if (!IsCapturing)
            return 0;

        double intervalMs = _lastFrameTicks == 0
            ? 0.0
            : Stopwatch.GetElapsedTime(_lastFrameTicks, timestamp).TotalMilliseconds;

        _lastFrameTicks = timestamp;

        string mode =
            isMiddleDragScrolling ? "MiddleDrag" :
            isOutsideBounds ? "BoundarySpring" :
            isSnapping ? "Snap" :
            pendingImpulseRampCount > 0 ? "ImpulseRamp" :
            "Inertia";

        _pendingFrame = new PendingFrame
        {
            Timestamp = timestamp,
            IntervalMs = intervalMs,
            RawDeltaMs = rawDeltaMilliseconds,
            PositionBefore = position,
            VelocityBefore = velocity,
            SnapTarget = snapTarget,
            Mode = mode,
            PendingImpulseRampCount = pendingImpulseRampCount,
            TimerResolutionRequested = timerResolutionRequested
        };

        return timestamp;
    }

    private PendingFrame _pendingFrame;

    public void EndRenderingFrame(
        long startedAt,
        long finishedAt,
        double positionAfter,
        double velocityAfter,
        double snapTargetAfter,
        bool isSnappingAfter,
        bool isMiddleDragAfter,
        bool timerResolutionRequested)
    {
        if (!IsCapturing || startedAt == 0 || _frames.Count >= MaximumFrames)
        {
            if (IsCapturing && _frames.Count >= MaximumFrames)
                _frameTruncated = true;

            return;
        }

        double handlerMs =
            Stopwatch.GetElapsedTime(startedAt, finishedAt).TotalMilliseconds;

        double clampedDeltaMs = _pendingFrame.RawDeltaMs <= 0.0
            ? 0.0
            : Math.Clamp(_pendingFrame.RawDeltaMs, 1.0, 40.0);

        _frames.Add(
            new FrameSample
            {
                Sequence = ++_frameSequence,
                TimeMs = Stopwatch.GetElapsedTime(
                    _captureStartTicks,
                    finishedAt).TotalMilliseconds,
                IntervalMs = _pendingFrame.IntervalMs,
                HandlerMs = handlerMs,
                RawDeltaMs = _pendingFrame.RawDeltaMs,
                ClampedDeltaMs = clampedDeltaMs,
                PositionBefore = _pendingFrame.PositionBefore,
                PositionAfter = positionAfter,
                PositionStep = positionAfter - _pendingFrame.PositionBefore,
                VelocityBefore = _pendingFrame.VelocityBefore,
                VelocityAfter = velocityAfter,
                SnapTargetBefore = _pendingFrame.SnapTarget,
                SnapTargetAfter = snapTargetAfter,
                Mode = _pendingFrame.Mode,
                PendingImpulseRampCount = _pendingFrame.PendingImpulseRampCount,
                IsSnappingAfter = isSnappingAfter,
                IsMiddleDragAfter = isMiddleDragAfter,
                TimerResolutionRequested =
                    _pendingFrame.TimerResolutionRequested ||
                    timerResolutionRequested
            });
    }

    public void RecordWheelInput(
        double steps,
        double intervalMs,
        double speedFactor,
        double impulse,
        double position,
        double velocity,
        int pendingRamps)
    {
        AddEvent(
            "WHEEL",
            $"steps={F(steps)}; intervalMs={F(intervalMs)}; speedFactor={F(speedFactor)}; impulse={F(impulse)}; position={F(position)}; velocity={F(velocity)}; pendingRamps={pendingRamps}");
    }

    public void RecordPointerEvent(
        string eventName,
        Point position,
        double velocity,
        double targetVelocity)
    {
        AddEvent(
            eventName,
            $"pointer=({F(position.X)},{F(position.Y)}); velocity={F(velocity)}; targetVelocity={F(targetVelocity)}");
    }

    public void RecordLayoutDecision(
        string decision,
        int firstIndex,
        int lastIndex,
        double verticalOffset)
    {
        if (!IsCapturing)
            return;

        if (_layoutDecisions.TryGetValue(decision, out int count))
            _layoutDecisions[decision] = count + 1;
        else
            _layoutDecisions.Add(decision, 1);

        if (decision.StartsWith("Invalidate", StringComparison.Ordinal))
        {
            AddEvent(
                "LAYOUT_DECISION",
                $"{decision}; range={firstIndex}..{lastIndex}; offset={F(verticalOffset)}");
        }
    }

    public void RecordLayoutOperation(
        string operation,
        long startedAt,
        int realizedCount,
        int firstIndex,
        int lastIndex)
    {
        if (!IsCapturing || startedAt == 0)
            return;

        double elapsedMs =
            Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

        if (!_layoutStats.TryGetValue(operation, out DurationStats stats))
            stats = default;

        stats.Add(elapsedMs);
        _layoutStats[operation] = stats;

        if (elapsedMs >= 2.0)
        {
            AddEvent(
                "SLOW_LAYOUT",
                $"{operation}; durationMs={F(elapsedMs)}; realized={realizedCount}; range={firstIndex}..{lastIndex}");
        }
    }

    public bool ShouldCaptureVisualSample(long timestamp)
    {
        if (!IsCapturing || _visualTruncated)
            return false;

        if (_lastVisualSampleTicks != 0 &&
            Stopwatch.GetElapsedTime(
                _lastVisualSampleTicks,
                timestamp).TotalMilliseconds < 100.0)
        {
            return false;
        }

        _lastVisualSampleTicks = timestamp;
        return true;
    }

    public void RecordRowVisualSample(
        int itemIndex,
        double timeMs,
        Vector2 expectedTranslation,
        Vector3 elementTranslation,
        Vector3 visualOffset,
        Vector2 visualSize,
        bool? isPixelSnappingEnabled,
        bool rowLayoutRounding,
        bool titleLayoutRounding,
        bool artistLayoutRounding,
        bool imageLayoutRounding,
        Rect titleRect,
        Rect artistRect,
        Rect imageRect,
        string? imageSourceType,
        int imageSourceIdentity)
    {
        if (!IsCapturing)
            return;

        if (_visualSamples.Count >= MaximumVisualSamples)
        {
            _visualTruncated = true;
            return;
        }

        _visualSamples.Add(
            new RowVisualSample
            {
                TimeMs = timeMs,
                ItemIndex = itemIndex,
                ExpectedX = expectedTranslation.X,
                ExpectedY = expectedTranslation.Y,
                ElementTranslationX = elementTranslation.X,
                ElementTranslationY = elementTranslation.Y,
                ElementTranslationZ = elementTranslation.Z,
                VisualOffsetX = visualOffset.X,
                VisualOffsetY = visualOffset.Y,
                VisualSizeX = visualSize.X,
                VisualSizeY = visualSize.Y,
                PixelSnapping = isPixelSnappingEnabled,
                RowLayoutRounding = rowLayoutRounding,
                TitleLayoutRounding = titleLayoutRounding,
                ArtistLayoutRounding = artistLayoutRounding,
                ImageLayoutRounding = imageLayoutRounding,
                TitleX = titleRect.X,
                TitleY = titleRect.Y,
                TitleWidth = titleRect.Width,
                TitleHeight = titleRect.Height,
                ArtistX = artistRect.X,
                ArtistY = artistRect.Y,
                ArtistWidth = artistRect.Width,
                ArtistHeight = artistRect.Height,
                ImageX = imageRect.X,
                ImageY = imageRect.Y,
                ImageWidth = imageRect.Width,
                ImageHeight = imageRect.Height,
                ImageSourceType = imageSourceType ?? "null",
                ImageSourceIdentity = imageSourceIdentity
            });
    }

    public void TrackImage(Image image)
    {
        if (!IsCapturing || !_trackedImages.Add(image))
            return;

        image.Loaded += Image_Loaded;
        image.Unloaded += Image_Unloaded;
        image.ImageOpened += Image_Opened;
        image.ImageFailed += Image_Failed;
    }

    private void Image_Loaded(object sender, RoutedEventArgs e)
    {
        if (IsCapturing)
            _imageLoaded++;
    }

    private void Image_Unloaded(object sender, RoutedEventArgs e)
    {
        if (IsCapturing)
            _imageUnloaded++;
    }

    private void Image_Opened(object sender, RoutedEventArgs e)
    {
        if (IsCapturing)
            _imageOpened++;
    }

    private void Image_Failed(object sender, ExceptionRoutedEventArgs e)
    {
        if (IsCapturing)
        {
            _imageFailed++;
            AddEvent("IMAGE_FAILED", e.ErrorMessage ?? "no error text");
        }
    }

    private void Root_LayoutUpdated(object? sender, object e)
    {
        if (IsCapturing)
            _rootLayoutUpdatedCount++;
    }

    private void StartDispatcherProbe()
    {
        DispatcherQueue? queue = DispatcherQueue.GetForCurrentThread();

        if (queue == null)
        {
            AddEvent("DISPATCHER_PROBE", "DispatcherQueue.GetForCurrentThread returned null");
            return;
        }

        _dispatcherTimer = queue.CreateTimer();
        _dispatcherTimer.Interval = DispatcherProbeInterval;
        _dispatcherTimer.IsRepeating = true;
        _dispatcherTimer.Tick += DispatcherTimer_Tick;

        _lastDispatcherExpectedTicks =
            Stopwatch.GetTimestamp() +
            (long)(DispatcherProbeInterval.TotalSeconds * Stopwatch.Frequency);

        _dispatcherTimer.Start();
    }

    private void DispatcherTimer_Tick(
        DispatcherQueueTimer sender,
        object args)
    {
        if (!IsCapturing)
            return;

        long now = Stopwatch.GetTimestamp();
        double actualIntervalMs = Stopwatch.GetElapsedTime(
            _lastDispatcherExpectedTicks -
            (long)(DispatcherProbeInterval.TotalSeconds * Stopwatch.Frequency),
            now).TotalMilliseconds;

        double latenessMs = Math.Max(
            0.0,
            Stopwatch.GetElapsedTime(
                _lastDispatcherExpectedTicks,
                now).TotalMilliseconds);

        _lastDispatcherExpectedTicks +=
            (long)(DispatcherProbeInterval.TotalSeconds * Stopwatch.Frequency);

        if (_dispatcherSamples.Count < 4000)
        {
            _dispatcherSamples.Add(
                new DispatcherSample(
                    Stopwatch.GetElapsedTime(_captureStartTicks, now).TotalMilliseconds,
                    actualIntervalMs,
                    latenessMs));
        }
        else
        {
            _dispatcherTruncated = true;
        }

        // If the UI queue was blocked for a long time, rebase the expected
        // deadline instead of generating a cascade of immediately-due ticks.
        if (latenessMs > 500.0)
        {
            _lastDispatcherExpectedTicks =
                now +
                (long)(DispatcherProbeInterval.TotalSeconds * Stopwatch.Frequency);
        }
    }

    public async Task<string> StopAndSaveAsync(
        bool timerResolutionRequested,
        uint lastTimeBeginPeriodResult,
        uint lastTimeEndPeriodResult)
    {
        if (!IsCapturing)
            throw new InvalidOperationException("Диагностический захват не запущен.");

        IsCapturing = false;
        _stoppedUtc = DateTime.UtcNow;

        _dispatcherTimer?.Stop();
        if (_dispatcherTimer != null)
            _dispatcherTimer.Tick -= DispatcherTimer_Tick;
        _dispatcherTimer = null;

        if (_root != null)
            _root.LayoutUpdated -= Root_LayoutUpdated;

        if (_layout != null)
        {
            _layout.EndDiagnosticsCapture();
            _layout.SetDiagnostics(null);
        }

        foreach (Image image in _trackedImages)
        {
            image.Loaded -= Image_Loaded;
            image.Unloaded -= Image_Unloaded;
            image.ImageOpened -= Image_Opened;
            image.ImageFailed -= Image_Failed;
        }

        _trackedImages.Clear();

        string localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);

        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile);

        string directory = Path.Combine(localAppData, "playerr", "Diagnostics");
        Directory.CreateDirectory(directory);

        string filePath = Path.Combine(
            directory,
            "scroll-diagnostics-" +
            _stoppedUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) +
            ".txt");

        string report = BuildReport(
            timerResolutionRequested,
            lastTimeBeginPeriodResult,
            lastTimeEndPeriodResult);

        await File.WriteAllTextAsync(
            filePath,
            report,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        return filePath;
    }

    private string BuildReport(
        bool timerResolutionRequested,
        uint lastTimeBeginPeriodResult,
        uint lastTimeEndPeriodResult)
    {
        var sb = new StringBuilder(256 * 1024);

        sb.AppendLine("PLAYERR — ДИАГНОСТИКА ПРОКРУТКИ");
        sb.AppendLine("================================");
        sb.AppendLine($"Начало UTC: {_startedUtc:O}");
        sb.AppendLine($"Конец UTC:  {_stoppedUtc:O}");
        sb.AppendLine($"Длительность захвата: {F((_stoppedUtc - _startedUtc).TotalSeconds)} s");
        sb.AppendLine($"Частота Stopwatch: {Stopwatch.Frequency} ticks/s");
        sb.AppendLine();

        AppendEnvironment(sb);
        AppendFrameSummary(sb);
        AppendDispatcherSummary(sb);
        AppendLayoutSummary(sb);
        AppendImageSummary(sb);
        AppendRuntimeSummary(sb);

        sb.AppendLine("СОСТОЯНИЕ ТАЙМЕРА В КОНЦЕ ЗАХВАТА");
        sb.AppendLine("--------------------------------");
        sb.AppendLine($"timeBeginPeriod request active: {timerResolutionRequested}");
        sb.AppendLine($"Последний timeBeginPeriod result: {lastTimeBeginPeriodResult}");
        sb.AppendLine($"Последний timeEndPeriod result: {lastTimeEndPeriodResult}");
        AppendSystemTimerResolution(sb);
        sb.AppendLine();

        AppendRowVisualSummary(sb);
        AppendEventLog(sb);
        AppendFrameLog(sb);
        AppendDispatcherLog(sb);
        AppendVisualLog(sb);

        sb.AppendLine();
        sb.AppendLine("ОГРАНИЧЕНИЯ ИЗМЕРЕНИЯ");
        sb.AppendLine("---------------------");
        sb.AppendLine("CompositionTarget.Rendering измеряется как callback приложения, а не как подтверждённый момент физической презентации кадра.");
        sb.AppendLine("Фактические DWM/DXGI Present intervals, GPU queue, dropped presents и compositor-thread waits не читаются из обычного WinUI API.");
        sb.AppendLine("Если callback-интервалы ровные, а визуальная лесенка остаётся, следующий уровень проверки — ETW/WPR/GPUView и сравнение с DXGI PresentMon.");
        sb.AppendLine("Диагностические таймер и выборка геометрии активны только между нажатием горячей клавиши запуска и остановки.");
        sb.AppendLine();

        return sb.ToString();
    }

    private void AppendEnvironment(StringBuilder sb)
    {
        sb.AppendLine("СИСТЕМА И ОКНО");
        sb.AppendLine("--------------");
        sb.AppendLine($"OS version: {Environment.OSVersion.Version}");
        sb.AppendLine($"OS description: {RuntimeInformation.OSDescription}");
        sb.AppendLine($"OS architecture: {RuntimeInformation.OSArchitecture}");
        sb.AppendLine($"Process architecture: {RuntimeInformation.ProcessArchitecture}");
        sb.AppendLine($"64-bit process: {Environment.Is64BitProcess}");
        sb.AppendLine($".NET: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"Environment.ProcessorCount: {Environment.ProcessorCount}");
        sb.AppendLine($"Windows build: {ReadRegistryValue("CurrentBuildNumber")}");
        sb.AppendLine($"Windows UBR: {ReadRegistryValue("UBR")}");
        sb.AppendLine($"Windows display version: {ReadRegistryValue("DisplayVersion")}");
        sb.AppendLine("Windows App SDK NuGet reference: 2.7.2");
        sb.AppendLine($"Primary desktop display refresh rate (GetDeviceCaps VREFRESH): {F(_displayRefreshRate)} Hz");
        sb.AppendLine($"Display raw resolution: {_displayWidth} x {_displayHeight}");
        sb.AppendLine($"RootGrid size: {F(_rootWidth)} x {F(_rootHeight)} DIP");
        sb.AppendLine($"RootGrid RasterizationScale: {F(_rasterizationScale)}");
        sb.AppendLine($"RootGrid UseLayoutRounding: {_rootLayoutRounding}");
        sb.AppendLine($"ItemsRepeater UseLayoutRounding: {_repeaterLayoutRounding}");
        sb.AppendLine($"Track count at capture start: {_trackCount}");
        sb.AppendLine($"Root layout rounding enabled: {_rootLayoutRounding}");
        sb.AppendLine($"Timer resolution requested at capture start: {_timerResolutionRequestedAtStart}");
        sb.AppendLine($"timeBeginPeriod result at capture start: {_timeBeginPeriodResultAtStart}");
        sb.AppendLine($"timeEndPeriod result at capture start: {_timeEndPeriodResultAtStart}");
        sb.AppendLine($"Power status: {ReadPowerStatus()}");
        sb.AppendLine($"Process priority: {ReadProcessPriority()}");
        sb.AppendLine();

        AppendSystemTimerResolution(sb);
        sb.AppendLine();
    }

    private void AppendSystemTimerResolution(StringBuilder sb)
    {
        try
        {
            int status = NtQueryTimerResolution(
                out uint maximum,
                out uint minimum,
                out uint current);

            if (status == 0)
            {
                sb.AppendLine("System timer resolution (NtQueryTimerResolution):");
                sb.AppendLine($"  Current: {F(current / 10000.0)} ms");
                sb.AppendLine($"  Minimum: {F(minimum / 10000.0)} ms");
                sb.AppendLine($"  Maximum: {F(maximum / 10000.0)} ms");
            }
            else
            {
                sb.AppendLine($"NtQueryTimerResolution NTSTATUS: 0x{status:X8}");
            }
        }
        catch (Exception exception)
        {
            sb.AppendLine($"NtQueryTimerResolution unavailable: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private void AppendFrameSummary(StringBuilder sb)
    {
        sb.AppendLine("FRAME PACING / Scroll_Rendering");
        sb.AppendLine("-------------------------------");

        double[] intervals = _frames
            .Select(frame => frame.IntervalMs)
            .Where(value => value > 0.0 && double.IsFinite(value))
            .ToArray();

        double[] handlerTimes = _frames
            .Select(frame => frame.HandlerMs)
            .Where(value => value >= 0.0 && double.IsFinite(value))
            .ToArray();

        double[] rawDeltaTimes = _frames
            .Select(frame => frame.RawDeltaMs)
            .Where(value => value > 0.0 && double.IsFinite(value))
            .ToArray();

        double[] positionSteps = _frames
            .Select(frame => Math.Abs(frame.PositionStep))
            .Where(value => double.IsFinite(value))
            .ToArray();

        double measuredFps = intervals.Length > 0 && Average(intervals) > 0.0
            ? 1000.0 / Average(intervals)
            : 0.0;

        sb.AppendLine($"Rendering callbacks: {_frames.Count}");
        sb.AppendLine($"Estimated callback FPS from mean interval: {F(measuredFps)}");
        sb.AppendLine($"Expected refresh interval from monitor: {F(_displayRefreshRate > 0.0 ? 1000.0 / _displayRefreshRate : 0.0)} ms");
        AppendDistribution(sb, "Callback interval", intervals);
        AppendDistribution(sb, "Scroll_Rendering handler", handlerTimes);
        AppendDistribution(sb, "Raw deltaTime", rawDeltaTimes);
        AppendDistribution(sb, "Absolute position step", positionSteps);

        if (intervals.Length > 0)
        {
            double threshold20 = _displayRefreshRate > 0.0
                ? (1000.0 / _displayRefreshRate) * 1.5
                : 20.0;
            double threshold30 = _displayRefreshRate > 0.0
                ? (1000.0 / _displayRefreshRate) * 2.0
                : 30.0;

            sb.AppendLine($"Intervals > 20 ms: {intervals.Count(value => value > 20.0)}");
            sb.AppendLine($"Intervals > 30 ms: {intervals.Count(value => value > 30.0)}");
            sb.AppendLine($"Intervals > 1.5 x expected refresh ({F(threshold20)} ms): {intervals.Count(value => value > threshold20)}");
            sb.AppendLine($"Intervals > 2.0 x expected refresh ({F(threshold30)} ms): {intervals.Count(value => value > threshold30)}");
            sb.AppendLine($"Raw deltaTime clamped to 40 ms: {rawDeltaTimes.Count(value => value > 40.0)}");
        }

        int directionChanges = 0;
        int previousDirection = 0;

        foreach (FrameSample frame in _frames)
        {
            int direction = Math.Abs(frame.PositionStep) < 0.0001
                ? 0
                : Math.Sign(frame.PositionStep);

            if (direction != 0 && previousDirection != 0 && direction != previousDirection)
                directionChanges++;

            if (direction != 0)
                previousDirection = direction;
        }

        sb.AppendLine($"Position direction changes in captured frames: {directionChanges}");
        sb.AppendLine($"Frame samples truncated: {_frameTruncated}");
        sb.AppendLine();
    }

    private void AppendDispatcherSummary(StringBuilder sb)
    {
        sb.AppendLine("UI DISPATCHER PROBE");
        sb.AppendLine("-------------------");

        double[] intervals = _dispatcherSamples
            .Select(sample => sample.IntervalMs)
            .Where(value => value > 0.0 && double.IsFinite(value))
            .ToArray();

        double[] lateness = _dispatcherSamples
            .Select(sample => sample.LatenessMs)
            .Where(value => value >= 0.0 && double.IsFinite(value))
            .ToArray();

        sb.AppendLine($"DispatcherQueueTimer ticks: {_dispatcherSamples.Count}");
        AppendDistribution(sb, "Dispatcher timer interval (target 100 ms)", intervals);
        AppendDistribution(sb, "Dispatcher timer lateness", lateness);
        sb.AppendLine($"Dispatcher lateness > 50 ms: {lateness.Count(value => value > 50.0)}");
        sb.AppendLine($"Dispatcher lateness > 100 ms: {lateness.Count(value => value > 100.0)}");
        sb.AppendLine($"Dispatcher lateness > 250 ms: {lateness.Count(value => value > 250.0)}");
        sb.AppendLine($"RootGrid LayoutUpdated count: {_rootLayoutUpdatedCount}");
        sb.AppendLine($"Dispatcher samples truncated: {_dispatcherTruncated}");
        sb.AppendLine();
    }

    private void AppendLayoutSummary(StringBuilder sb)
    {
        sb.AppendLine("VIRTUALIZATION / LAYOUT");
        sb.AppendLine("-----------------------");

        foreach (KeyValuePair<string, DurationStats> pair in _layoutStats)
        {
            DurationStats value = pair.Value;
            sb.AppendLine(
                $"{pair.Key}: count={value.Count}; avgMs={F(value.Average)}; maxMs={F(value.Maximum)}");
        }

        foreach (KeyValuePair<string, int> pair in _layoutDecisions)
            sb.AppendLine($"{pair.Key}: {pair.Value}");

        sb.AppendLine($"Visual geometry samples: {_visualSamples.Count}");
        sb.AppendLine($"Visual samples truncated: {_visualTruncated}");
        sb.AppendLine();
    }

    private void AppendImageSummary(StringBuilder sb)
    {
        sb.AppendLine("ARTWORK IMAGE EVENTS");
        sb.AppendLine("--------------------");
        sb.AppendLine($"Image Loaded: {_imageLoaded}");
        sb.AppendLine($"Image Unloaded: {_imageUnloaded}");
        sb.AppendLine($"Image ImageOpened: {_imageOpened}");
        sb.AppendLine($"Image ImageFailed: {_imageFailed}");
        sb.AppendLine();
    }

    private void AppendRuntimeSummary(StringBuilder sb)
    {
        sb.AppendLine("PROCESS / GC");
        sb.AppendLine("------------");

        try
        {
            using Process process = Process.GetCurrentProcess();
            TimeSpan cpuDelta = process.TotalProcessorTime - _processCpuAtStart;
            double durationMs = Math.Max(
                1.0,
                (_stoppedUtc - _startedUtc).TotalMilliseconds);

            double cpuPercent =
                cpuDelta.TotalMilliseconds /
                (durationMs * Math.Max(1, Environment.ProcessorCount)) *
                100.0;

            sb.AppendLine($"Process CPU time during capture: {F(cpuDelta.TotalMilliseconds)} ms");
            sb.AppendLine($"Approx process CPU utilization (all logical processors): {F(cpuPercent)} %");
            sb.AppendLine($"Process thread count at stop: {process.Threads.Count}");
            sb.AppendLine($"Private memory at start: {_privateBytesAtStart / 1024 / 1024} MB");
            sb.AppendLine($"Private memory at stop: {process.PrivateMemorySize64 / 1024 / 1024} MB");
            sb.AppendLine($"Working set at start: {_workingSetAtStart / 1024 / 1024} MB");
            sb.AppendLine($"Working set at stop: {process.WorkingSet64 / 1024 / 1024} MB");
            sb.AppendLine($"GC allocated bytes during capture: {GC.GetTotalAllocatedBytes(false) - _allocatedBytesAtStart}");
            sb.AppendLine($"GC collections Gen0/Gen1/Gen2: {GC.CollectionCount(0) - _gc0AtStart}/{GC.CollectionCount(1) - _gc1AtStart}/{GC.CollectionCount(2) - _gc2AtStart}");
        }
        catch (Exception exception)
        {
            sb.AppendLine($"Process metrics error: {exception.GetType().Name}: {exception.Message}");
        }

        sb.AppendLine();
    }

    private void AppendRowVisualSummary(StringBuilder sb)
    {
        sb.AppendLine("ROW / CHILD VISUAL GEOMETRY");
        sb.AppendLine("---------------------------");

        if (_visualSamples.Count == 0)
        {
            sb.AppendLine("No visual samples captured. Start capture after the vinyl list is open.");
            sb.AppendLine();
            return;
        }

        foreach (IGrouping<int, RowVisualSample> group in
                 _visualSamples.GroupBy(sample => sample.ItemIndex).OrderBy(group => group.Key))
        {
            double[] gaps = group
                .Select(sample => sample.ArtistY - sample.TitleY)
                .ToArray();

            double[] titleX = group.Select(sample => sample.TitleX).ToArray();
            double[] titleY = group.Select(sample => sample.TitleY).ToArray();
            double[] artistX = group.Select(sample => sample.ArtistX).ToArray();
            double[] artistY = group.Select(sample => sample.ArtistY).ToArray();
            double[] imageX = group.Select(sample => sample.ImageX).ToArray();
            double[] imageY = group.Select(sample => sample.ImageY).ToArray();

            sb.AppendLine(
                $"Item {group.Key}: samples={group.Count()}; artist-title gap range={F(gaps.Min())}..{F(gaps.Max())} DIP; titleX range={F(titleX.Min())}..{F(titleX.Max())}; titleY range={F(titleY.Min())}..{F(titleY.Max())}; artistX range={F(artistX.Min())}..{F(artistX.Max())}; artistY range={F(artistY.Min())}..{F(artistY.Max())}; imageX range={F(imageX.Min())}..{F(imageX.Max())}; imageY range={F(imageY.Min())}");
        }

        RowVisualSample first = _visualSamples[0];
        sb.AppendLine($"First visual sample pixel snapping: {first.PixelSnapping?.ToString() ?? "not available (XAML Translation facade)"}");
        sb.AppendLine($"First visual sample layout rounding row/title/artist/image: {first.RowLayoutRounding}/{first.TitleLayoutRounding}/{first.ArtistLayoutRounding}/{first.ImageLayoutRounding}");
        sb.AppendLine();
    }

    private void AppendEventLog(StringBuilder sb)
    {
        sb.AppendLine("INPUT / STATE / SLOW-LAYOUT EVENTS");
        sb.AppendLine("----------------------------------");

        foreach (string entry in _events)
            sb.AppendLine(entry);

        sb.AppendLine($"Event log truncated: {_eventTruncated}");
        sb.AppendLine();
    }

    private void AppendFrameLog(StringBuilder sb)
    {
        sb.AppendLine("FRAME TRACE");
        sb.AppendLine("-----------");
        sb.AppendLine("seq\ttimeMs\tintervalMs\thandlerMs\trawDtMs\tclampedDtMs\tmode\tpendingRamps\tpositionBefore\tpositionAfter\tstep\tvelocityBefore\tvelocityAfter\tacceleration\tsnapTargetBefore\tsnapTargetAfter\tsnappingAfter\tmiddleDragAfter\ttimer1ms");

        foreach (FrameSample frame in _frames)
        {
            sb.Append(frame.Sequence).Append('\t')
                .Append(F(frame.TimeMs)).Append('\t')
                .Append(F(frame.IntervalMs)).Append('\t')
                .Append(F(frame.HandlerMs)).Append('\t')
                .Append(F(frame.RawDeltaMs)).Append('\t')
                .Append(F(frame.ClampedDeltaMs)).Append('\t')
                .Append(frame.Mode).Append('\t')
                .Append(frame.PendingImpulseRampCount).Append('\t')
                .Append(F(frame.PositionBefore)).Append('\t')
                .Append(F(frame.PositionAfter)).Append('\t')
                .Append(F(frame.PositionStep)).Append('\t')
                .Append(F(frame.VelocityBefore)).Append('\t')
                .Append(F(frame.VelocityAfter)).Append('\t')
                .Append(F(frame.RawDeltaMs > 0.0
                    ? (frame.VelocityAfter - frame.VelocityBefore) /
                      (frame.ClampedDeltaMs / 1000.0)
                    : 0.0)).Append('\t')
                .Append(F(frame.SnapTargetBefore)).Append('\t')
                .Append(F(frame.SnapTargetAfter)).Append('\t')
                .Append(frame.IsSnappingAfter).Append('\t')
                .Append(frame.IsMiddleDragAfter).Append('\t')
                .AppendLine(frame.TimerResolutionRequested ? "true" : "false");
        }

        sb.AppendLine();
    }

    private void AppendDispatcherLog(StringBuilder sb)
    {
        sb.AppendLine("DISPATCHER TRACE");
        sb.AppendLine("----------------");
        sb.AppendLine("timeMs\tintervalMs\tlatenessMs");

        foreach (DispatcherSample sample in _dispatcherSamples)
        {
            sb.Append(F(sample.TimeMs)).Append('\t')
                .Append(F(sample.IntervalMs)).Append('\t')
                .AppendLine(F(sample.LatenessMs));
        }

        sb.AppendLine();
    }

    private void AppendVisualLog(StringBuilder sb)
    {
        sb.AppendLine("ROW VISUAL TRACE");
        sb.AppendLine("----------------");
        sb.AppendLine("timeMs\titem\texpectedX\texpectedY\telementTranslationX\telementTranslationY\telementTranslationZ\tvisualOffsetX\tvisualOffsetY\tvisualSizeX\tvisualSizeY\tpixelSnap\trowRounding\ttitleRounding\tartistRounding\timageRounding\ttitleX\ttitleY\ttitleW\ttitleH\tartistX\tartistY\tartistW\tartistH\timageX\timageY\timageW\timageH\timageSourceType\timageSourceId");

        foreach (RowVisualSample sample in _visualSamples)
        {
            sb.Append(F(sample.TimeMs)).Append('\t')
                .Append(sample.ItemIndex).Append('\t')
                .Append(F(sample.ExpectedX)).Append('\t')
                .Append(F(sample.ExpectedY)).Append('\t')
                .Append(F(sample.ElementTranslationX)).Append('\t')
                .Append(F(sample.ElementTranslationY)).Append('\t')
                .Append(F(sample.ElementTranslationZ)).Append('\t')
                .Append(F(sample.VisualOffsetX)).Append('\t')
                .Append(F(sample.VisualOffsetY)).Append('\t')
                .Append(F(sample.VisualSizeX)).Append('\t')
                .Append(F(sample.VisualSizeY)).Append('\t')
                .Append(sample.PixelSnapping?.ToString() ?? "n/a").Append('\t')
                .Append(sample.RowLayoutRounding).Append('\t')
                .Append(sample.TitleLayoutRounding).Append('\t')
                .Append(sample.ArtistLayoutRounding).Append('\t')
                .Append(sample.ImageLayoutRounding).Append('\t')
                .Append(F(sample.TitleX)).Append('\t')
                .Append(F(sample.TitleY)).Append('\t')
                .Append(F(sample.TitleWidth)).Append('\t')
                .Append(F(sample.TitleHeight)).Append('\t')
                .Append(F(sample.ArtistX)).Append('\t')
                .Append(F(sample.ArtistY)).Append('\t')
                .Append(F(sample.ArtistWidth)).Append('\t')
                .Append(F(sample.ArtistHeight)).Append('\t')
                .Append(F(sample.ImageX)).Append('\t')
                .Append(F(sample.ImageY)).Append('\t')
                .Append(F(sample.ImageWidth)).Append('\t')
                .Append(F(sample.ImageHeight)).Append('\t')
                .Append(sample.ImageSourceType.Replace('\t', ' '))
                .Append('\t')
                .AppendLine(sample.ImageSourceIdentity.ToString(CultureInfo.InvariantCulture));
        }

        sb.AppendLine();
    }

    private void AddEvent(string eventName, string details)
    {
        if (!IsCapturing)
            return;

        if (_events.Count >= MaximumEvents)
        {
            _eventTruncated = true;
            return;
        }

        double timeMs = Stopwatch.GetElapsedTime(
            _captureStartTicks,
            Stopwatch.GetTimestamp()).TotalMilliseconds;

        _events.Add($"{F(timeMs)}ms\t{eventName}\t{details}");
    }

    private void ClearCaptureData()
    {
        _frames.Clear();
        _dispatcherSamples.Clear();
        _visualSamples.Clear();
        _events.Clear();
        _layoutStats.Clear();
        _layoutDecisions.Clear();
        _trackedImages.Clear();

        _imageLoaded = 0;
        _imageUnloaded = 0;
        _imageOpened = 0;
        _imageFailed = 0;

        _frameTruncated = false;
        _visualTruncated = false;
        _eventTruncated = false;
        _dispatcherTruncated = false;
    }

    private static void AppendDistribution(
        StringBuilder sb,
        string label,
        double[] values)
    {
        if (values.Length == 0)
        {
            sb.AppendLine($"{label}: no samples");
            return;
        }

        sb.AppendLine(
            $"{label}: n={values.Length}; avg={F(Average(values))} ms; p50={F(Percentile(values, 0.50))} ms; p95={F(Percentile(values, 0.95))} ms; p99={F(Percentile(values, 0.99))} ms; max={F(values.Max())} ms");
    }

    private static double Average(double[] values)
    {
        return values.Length == 0 ? 0.0 : values.Average();
    }

    private static double Percentile(double[] values, double percentile)
    {
        if (values.Length == 0)
            return 0.0;

        double[] sorted = values.OrderBy(value => value).ToArray();
        int index = (int)Math.Ceiling(
            percentile * sorted.Length) - 1;

        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private static string F(double value)
    {
        return value.ToString("F3", CultureInfo.InvariantCulture);
    }

    private static long SafeGetPrivateBytes(Process process)
    {
        try { return process.PrivateMemorySize64; }
        catch { return 0; }
    }

    private static long SafeGetWorkingSet(Process process)
    {
        try { return process.WorkingSet64; }
        catch { return 0; }
    }

    private static string ReadRegistryValue(string name)
    {
        try
        {
            object? value = Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion",
                name,
                null);

            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "unknown";
        }
        catch (Exception exception)
        {
            return $"unavailable ({exception.GetType().Name})";
        }
    }

    private static string ReadProcessPriority()
    {
        try
        {
            using Process process = Process.GetCurrentProcess();
            return process.PriorityClass.ToString();
        }
        catch (Exception exception)
        {
            return $"unavailable ({exception.GetType().Name})";
        }
    }

    private static string ReadPowerStatus()
    {
        try
        {
            if (!GetSystemPowerStatus(out SystemPowerStatus status))
                return $"GetSystemPowerStatus failed: {Marshal.GetLastWin32Error()}";

            string ac = status.ACLineStatus switch
            {
                0 => "battery",
                1 => "AC",
                _ => "unknown"
            };

            return $"{ac}; battery={status.BatteryLifePercent}%";
        }
        catch (Exception exception)
        {
            return $"unavailable ({exception.GetType().Name})";
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (IsCapturing)
        {
            IsCapturing = false;
            _dispatcherTimer?.Stop();

            if (_root != null)
                _root.LayoutUpdated -= Root_LayoutUpdated;

            if (_layout != null)
            {
                _layout.EndDiagnosticsCapture();
                _layout.SetDiagnostics(null);
            }
        }

        if (_dispatcherTimer != null)
            _dispatcherTimer.Tick -= DispatcherTimer_Tick;

        _dispatcherTimer = null;

        foreach (Image image in _trackedImages)
        {
            image.Loaded -= Image_Loaded;
            image.Unloaded -= Image_Unloaded;
            image.ImageOpened -= Image_Opened;
            image.ImageFailed -= Image_Failed;
        }

        _trackedImages.Clear();
    }

    private static string? ReadTextBlockSource(TextBlock? textBlock)
    {
        if (textBlock == null)
            return null;

        return textBlock.Text;
    }

    private readonly struct PendingFrame
    {
        public long Timestamp { get; init; }
        public double IntervalMs { get; init; }
        public double RawDeltaMs { get; init; }
        public double PositionBefore { get; init; }
        public double VelocityBefore { get; init; }
        public double SnapTarget { get; init; }
        public string Mode { get; init; }
        public int PendingImpulseRampCount { get; init; }
        public bool TimerResolutionRequested { get; init; }
    }

    private readonly struct FrameSample
    {
        public long Sequence { get; init; }
        public double TimeMs { get; init; }
        public double IntervalMs { get; init; }
        public double HandlerMs { get; init; }
        public double RawDeltaMs { get; init; }
        public double ClampedDeltaMs { get; init; }
        public double PositionBefore { get; init; }
        public double PositionAfter { get; init; }
        public double PositionStep { get; init; }
        public double VelocityBefore { get; init; }
        public double VelocityAfter { get; init; }
        public double SnapTargetBefore { get; init; }
        public double SnapTargetAfter { get; init; }
        public string Mode { get; init; }
        public int PendingImpulseRampCount { get; init; }
        public bool IsSnappingAfter { get; init; }
        public bool IsMiddleDragAfter { get; init; }
        public bool TimerResolutionRequested { get; init; }
    }

    private readonly struct DispatcherSample
    {
        public DispatcherSample(double timeMs, double intervalMs, double latenessMs)
        {
            TimeMs = timeMs;
            IntervalMs = intervalMs;
            LatenessMs = latenessMs;
        }

        public double TimeMs { get; }
        public double IntervalMs { get; }
        public double LatenessMs { get; }
    }

    private readonly struct RowVisualSample
    {
        public double TimeMs { get; init; }
        public int ItemIndex { get; init; }
        public double ExpectedX { get; init; }
        public double ExpectedY { get; init; }
        public double ElementTranslationX { get; init; }
        public double ElementTranslationY { get; init; }
        public double ElementTranslationZ { get; init; }
        public double VisualOffsetX { get; init; }
        public double VisualOffsetY { get; init; }
        public double VisualSizeX { get; init; }
        public double VisualSizeY { get; init; }
        public bool? PixelSnapping { get; init; }
        public bool RowLayoutRounding { get; init; }
        public bool TitleLayoutRounding { get; init; }
        public bool ArtistLayoutRounding { get; init; }
        public bool ImageLayoutRounding { get; init; }
        public double TitleX { get; init; }
        public double TitleY { get; init; }
        public double TitleWidth { get; init; }
        public double TitleHeight { get; init; }
        public double ArtistX { get; init; }
        public double ArtistY { get; init; }
        public double ArtistWidth { get; init; }
        public double ArtistHeight { get; init; }
        public double ImageX { get; init; }
        public double ImageY { get; init; }
        public double ImageWidth { get; init; }
        public double ImageHeight { get; init; }
        public string ImageSourceType { get; init; }
        public int ImageSourceIdentity { get; init; }
    }

    private struct DurationStats
    {
        public int Count;
        public double Total;
        public double Maximum;

        public double Average => Count == 0 ? 0.0 : Total / Count;

        public void Add(double value)
        {
            Count++;
            Total += value;
            Maximum = Math.Max(Maximum, value);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    private static double QueryPrimaryDisplayRefreshRate()
    {
        const int VREFRESH = 116;
        IntPtr deviceContext = IntPtr.Zero;

        try
        {
            deviceContext = GetDC(IntPtr.Zero);
            if (deviceContext == IntPtr.Zero)
                return 0.0;

            int refreshRate = GetDeviceCaps(deviceContext, VREFRESH);
            return refreshRate > 1 ? refreshRate : 0.0;
        }
        catch
        {
            return 0.0;
        }
        finally
        {
            if (deviceContext != IntPtr.Zero)
                _ = ReleaseDC(IntPtr.Zero, deviceContext);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(
        IntPtr windowHandle,
        IntPtr deviceContext);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(
        IntPtr deviceContext,
        int index);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryTimerResolution(
        out uint maximumResolution,
        out uint minimumResolution,
        out uint currentResolution);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(
        out SystemPowerStatus systemPowerStatus);
}
