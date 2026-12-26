using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace playerr
{
    /// <summary>
    /// Короткий профайлер движения пластинки.
    /// Собирает временные интервалы на UI-потоке, а отчёт показывает
    /// отдельный watchdog-поток, поэтому он доступен и при зависшем UI.
    /// </summary>
    internal static class VinylMotionDiagnostics
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct UnsignedRatio
        {
            public uint Numerator;
            public uint Denominator;
        }

        // Полное native-представление DWM_TIMING_INFO. В dwmapi.h структура
        // объявлена с Pack=1; QPC_TIME и DWM_FRAME_COUNT имеют тип ULONGLONG.
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct DwmTimingInfo
        {
            public uint Size;
            public UnsignedRatio RefreshRate;
            public ulong RefreshPeriod;
            public UnsignedRatio ComposeRate;
            public ulong VBlank;
            public ulong RefreshCount;
            public uint DirectXRefreshCount;
            public ulong ComposeTime;
            public ulong Frame;
            public uint DirectXPresent;
            public ulong RefreshFrame;
            public ulong FrameSubmitted;
            public uint DirectXPresentSubmitted;
            public ulong FrameConfirmed;
            public uint DirectXPresentConfirmed;
            public ulong RefreshConfirmed;
            public uint DirectXRefreshConfirmed;
            public ulong FramesLate;
            public uint FramesOutstanding;
            public ulong FrameDisplayed;
            public ulong FrameDisplayedQpc;
            public ulong RefreshFrameDisplayed;
            public ulong FrameComplete;
            public ulong FrameCompleteQpc;
            public ulong FramePending;
            public ulong FramePendingQpc;
            public ulong FramesDisplayed;
            public ulong FramesComplete;
            public ulong FramesPending;
            public ulong FramesAvailable;
            public ulong FramesDropped;
            public ulong FramesMissed;
            public ulong RefreshNextDisplayed;
            public ulong RefreshNextPresented;
            public ulong RefreshesDisplayed;
            public ulong RefreshesPresented;
            public ulong RefreshStarted;
            public ulong PixelsReceived;
            public ulong PixelsDrawn;
            public ulong EmptyBuffers;
        }

        private const int MaximumSamples = 2048;
        private const double ReportAfterCompletionMilliseconds = 1200.0;
        private const double RenderSilenceReportMilliseconds = 1800.0;
        private const double MaximumSessionMilliseconds = 15000.0;

        // Автоматически показываем отчёт после завершения движения пластинки.
        private const bool ShowAutomaticReportWindow = true;

        private const uint MessageBoxOk = 0x00000000;
        private const uint MessageBoxIconInformation = 0x00000040;
        private const uint MessageBoxSystemModal = 0x00001000;
        private const uint MessageBoxSetForeground = 0x00010000;

        private static readonly object Sync = new();

        private static int _active;
        private static int _sessionVersion;
        private static long _startedTicks;
        private static long _completedTicks;
        private static long _firstFrameTicks;
        private static long _lastFrameTicks;
        private static long _lastUiHeartbeatTicks;
        private static TimeSpan _gcPauseAtStart;
        private static TimeSpan _gcPauseAtCompletion;
        private static bool _hasGcPauseCompletionSnapshot;

        private static DwmTimingInfo _dwmAtStart;
        private static bool _hasDwmStartSnapshot;
        private static int _dwmStartHResult;

        private static DwmTimingInfo _dwmAtCompletion;
        private static bool _hasDwmCompletionSnapshot;
        private static int _dwmCompletionHResult;

        private static string _direction = string.Empty;
        private static int _uiThreadId;
        private static int _itemCountAtStart;
        private static int _realizedCountAtStart;
        private static int _renderTier;
        private static string _renderMode = string.Empty;
        private static bool _artworkBatchRunningAtStart;
        private static bool _artworkBatchRunningAtCompletion;
        private static bool _hasCompletionSnapshot;

        private static long[] _frameIntervals = new long[MaximumSamples];
        private static int _frameIntervalCount;
        private static long[] _renderingTimeIntervals = new long[MaximumSamples];
        private static int _renderingTimeIntervalCount;
        private static long _lastRenderingTimeTicks;
        private static bool _hasLastRenderingTime;
        private static long _renderingTimeDuplicateCount;
        private static long _renderingTimeBackwardsCount;
        private static long[] _uiIntervals = new long[MaximumSamples];
        private static int _uiIntervalCount;

        private readonly struct VisualMotionFrame
        {
            public VisualMotionFrame(
                long ticks,
                double vinylX,
                double vinylAngle,
                double coverX)
            {
                Ticks = ticks;
                VinylX = vinylX;
                VinylAngle = vinylAngle;
                CoverX = coverX;
            }

            public long Ticks { get; }
            public double VinylX { get; }
            public double VinylAngle { get; }
            public double CoverX { get; }
        }

        private static readonly VisualMotionFrame[] _visualMotionFrames =
            new VisualMotionFrame[MaximumSamples];
        private static int _visualMotionFrameCount;

        private static readonly DurationMetric MotionPreparation = new();
        private static readonly DurationMetric RenderCallback = new();
        private static readonly DurationMetric PanelMeasure = new();
        private static readonly DurationMetric PanelArrange = new();
        private static readonly DurationMetric TitleMask = new();
        private static readonly DurationMetric ArtworkRefresh = new();
        private static readonly DurationMetric ArtworkBindingRefresh = new();
        private static readonly DurationMetric ArtworkMotionSetup = new();
        private static readonly DurationMetric ArtworkPreloadPlanning = new();
        private static readonly DurationMetric ForcedLayoutUpdate = new();
        private static readonly DurationMetric ArtworkBatch = new();
        private static long _titleMaskCacheHits;
        private static readonly DurationMetric PlaybackMonitorTick = new();
        private static readonly DurationMetric PlaybackTimelineUpdate = new();
        private static long _playbackTimelineHiddenSkips;
        private static long _syncProgressReports;
        private static long _syncProgressUiUpdates;

        private static readonly DurationMetric OpenStopScrolling = new();
        private static readonly DurationMetric OpenRequestArtworkRefresh = new();
        private static readonly DurationMetric OpenHidePlaybackTimeline = new();
        private static readonly DurationMetric OpenArtworkMotionSetup = new();
        private static readonly DurationMetric OpenStartVinylMotion = new();
        private static readonly DurationMetric StartMotionPanelLookup = new();
        private static readonly DurationMetric StartMotionPanelPreparation = new();
        private static readonly DurationMetric StartMotionStateSetup = new();
        private static readonly DurationMetric StartMotionRenderingSubscription = new();

        private static long _measureBeforeFirstFrame;
        private static long _arrangeBeforeFirstFrame;
        private static long _forcedLayoutBeforeFirstFrame;
        private static long _lastMeasureStartOffsetTicks;
        private static long _lastArrangeStartOffsetTicks;
        private static long _lastForcedLayoutStartOffsetTicks;
        private static bool _lastMeasureBeforeFirstFrame;
        private static bool _lastArrangeBeforeFirstFrame;
        private static bool _lastForcedLayoutBeforeFirstFrame;

        private static int _maximumPanelItemCount;
        private static int _maximumRealizedChildCount;

        private static Process? _process;
        private static TimeSpan _processCpuAtStart;
        private static int _gc0AtStart;
        private static int _gc1AtStart;
        private static int _gc2AtStart;
        private static Thread? _watchdogThread;

        private sealed class DurationMetric
        {
            public long Count;
            public long TotalTicks;
            public long MaximumTicks;
            public long Over4Ms;
            public long Over8Ms;
            public long Over16Ms;
            public long Over33Ms;

            public void Reset()
            {
                Count = 0;
                TotalTicks = 0;
                MaximumTicks = 0;
                Over4Ms = 0;
                Over8Ms = 0;
                Over16Ms = 0;
                Over33Ms = 0;
            }

            public void Add(long ticks)
            {
                if (ticks < 0)
                    ticks = 0;

                Count++;
                TotalTicks += ticks;

                if (ticks > MaximumTicks)
                    MaximumTicks = ticks;

                if (ticks >= ToTicks(4.0))
                    Over4Ms++;
                if (ticks >= ToTicks(8.0))
                    Over8Ms++;
                if (ticks >= ToTicks(16.0))
                    Over16Ms++;
                if (ticks >= ToTicks(33.0))
                    Over33Ms++;
            }

            public string Format()
            {
                if (Count == 0)
                    return "вызовов=0";

                double averageMs =
                    ToMilliseconds(TotalTicks / Count);

                return
                    $"вызовов={Count}; среднее={averageMs:F2} мс; " +
                    $"максимум={ToMilliseconds(MaximumTicks):F2} мс; " +
                    $">4мс={Over4Ms}; >8мс={Over8Ms}; " +
                    $">16мс={Over16Ms}; >33мс={Over33Ms}";
            }
        }

        public static bool IsActive =>
            Volatile.Read(ref _active) != 0;

        public static long StartOperation() =>
            IsActive ? Stopwatch.GetTimestamp() : 0;

        public static void Begin(
            string direction,
            int itemCount,
            int realizedCount,
            int renderTier,
            string renderMode,
            bool artworkBatchRunning)
        {
            DwmTimingInfo dwmAtStart = default;
            bool hasDwmStartSnapshot =
                TryGetDwmTimingInfo(out dwmAtStart, out int dwmStartHResult);

            int sessionVersion;

            lock (Sync)
            {
                sessionVersion = ++_sessionVersion;
                _direction = direction;
                _uiThreadId = Environment.CurrentManagedThreadId;
                _itemCountAtStart = itemCount;
                _realizedCountAtStart = realizedCount;
                _renderTier = renderTier;
                _renderMode = renderMode;
                _artworkBatchRunningAtStart = artworkBatchRunning;
                _artworkBatchRunningAtCompletion = false;
                _hasCompletionSnapshot = false;

                _gcPauseAtStart = GC.GetTotalPauseDuration();
                _gcPauseAtCompletion = TimeSpan.Zero;
                _hasGcPauseCompletionSnapshot = false;

                _startedTicks = Stopwatch.GetTimestamp();
                _completedTicks = 0;
                _firstFrameTicks = 0;
                _lastFrameTicks = 0;
                _lastUiHeartbeatTicks = 0;

                _dwmAtStart = dwmAtStart;
                _hasDwmStartSnapshot = hasDwmStartSnapshot;
                _dwmStartHResult = dwmStartHResult;
                _dwmAtCompletion = default;
                _hasDwmCompletionSnapshot = false;
                _dwmCompletionHResult = 0;

                Array.Clear(
                    _frameIntervals,
                    0,
                    _frameIntervals.Length);
                Array.Clear(
                    _uiIntervals,
                    0,
                    _uiIntervals.Length);
                _frameIntervalCount = 0;
                Array.Clear(
                    _renderingTimeIntervals,
                    0,
                    _renderingTimeIntervals.Length);
                _renderingTimeIntervalCount = 0;
                _lastRenderingTimeTicks = 0;
                _hasLastRenderingTime = false;
                _renderingTimeDuplicateCount = 0;
                _renderingTimeBackwardsCount = 0;
                _uiIntervalCount = 0;
                _visualMotionFrameCount = 0;

                MotionPreparation.Reset();
                RenderCallback.Reset();
                PanelMeasure.Reset();
                PanelArrange.Reset();
                TitleMask.Reset();
                ArtworkRefresh.Reset();
                ArtworkBindingRefresh.Reset();
                ArtworkMotionSetup.Reset();
                ArtworkPreloadPlanning.Reset();
                ForcedLayoutUpdate.Reset();
                ArtworkBatch.Reset();
                _titleMaskCacheHits = 0;
                PlaybackMonitorTick.Reset();
                PlaybackTimelineUpdate.Reset();
                _playbackTimelineHiddenSkips = 0;
                _syncProgressReports = 0;
                _syncProgressUiUpdates = 0;

                OpenStopScrolling.Reset();
                OpenRequestArtworkRefresh.Reset();
                OpenHidePlaybackTimeline.Reset();
                OpenArtworkMotionSetup.Reset();
                OpenStartVinylMotion.Reset();
                StartMotionPanelLookup.Reset();
                StartMotionPanelPreparation.Reset();
                StartMotionStateSetup.Reset();
                StartMotionRenderingSubscription.Reset();

                _measureBeforeFirstFrame = 0;
                _arrangeBeforeFirstFrame = 0;
                _forcedLayoutBeforeFirstFrame = 0;
                _lastMeasureStartOffsetTicks = 0;
                _lastArrangeStartOffsetTicks = 0;
                _lastForcedLayoutStartOffsetTicks = 0;
                _lastMeasureBeforeFirstFrame = false;
                _lastArrangeBeforeFirstFrame = false;
                _lastForcedLayoutBeforeFirstFrame = false;

                _maximumPanelItemCount = itemCount;
                _maximumRealizedChildCount = realizedCount;

                _process = Process.GetCurrentProcess();
                _processCpuAtStart = _process.TotalProcessorTime;

                _gc0AtStart = GC.CollectionCount(0);
                _gc1AtStart = GC.CollectionCount(1);
                _gc2AtStart = GC.CollectionCount(2);

                Volatile.Write(ref _active, 1);
            }

            _watchdogThread = new Thread(
                () => WatchdogLoop(sessionVersion))
            {
                IsBackground = true,
                Name = "playerr vinyl motion profiler",
                Priority = ThreadPriority.AboveNormal
            };

            _watchdogThread.Start();
        }

        public static long FrameStarted(TimeSpan? renderingTime)
        {
            if (!IsActive)
                return 0;

            long now = Stopwatch.GetTimestamp();

            lock (Sync)
            {
                if (_active == 0)
                    return 0;

                if (_firstFrameTicks == 0)
                    _firstFrameTicks = now;

                if (_lastFrameTicks != 0)
                    AddSample(
                        _frameIntervals,
                        ref _frameIntervalCount,
                        now - _lastFrameTicks);

                _lastFrameTicks = now;

                if (renderingTime.HasValue)
                {
                    long renderingTicks = renderingTime.Value.Ticks;

                    if (_hasLastRenderingTime)
                    {
                        long renderingDelta = renderingTicks - _lastRenderingTimeTicks;

                        if (renderingDelta > 0)
                        {
                            long stopwatchTicks =
                                (long)Math.Round(
                                    (double)renderingDelta *
                                    Stopwatch.Frequency /
                                    TimeSpan.TicksPerSecond);

                            AddSample(
                                _renderingTimeIntervals,
                                ref _renderingTimeIntervalCount,
                                stopwatchTicks);
                        }
                        else if (renderingDelta == 0)
                        {
                            _renderingTimeDuplicateCount++;
                        }
                        else
                        {
                            _renderingTimeBackwardsCount++;
                        }
                    }

                    _lastRenderingTimeTicks = renderingTicks;
                    _hasLastRenderingTime = true;
                }
            }

            return now;
        }

        public static void RecordVisualMotionStart(
            double vinylX,
            double vinylAngle,
            double coverX)
        {
            if (!IsActive)
                return;

            long now = Stopwatch.GetTimestamp();

            lock (Sync)
            {
                if (_active == 0 ||
                    _visualMotionFrameCount >= _visualMotionFrames.Length)
                {
                    return;
                }

                _visualMotionFrames[_visualMotionFrameCount++] =
                    new VisualMotionFrame(
                        now,
                        vinylX,
                        vinylAngle,
                        coverX);
            }
        }

        public static void FrameFinished(
            long startedTicks,
            double vinylX,
            double vinylAngle,
            double coverX)
        {
            if (startedTicks == 0 || !IsActive)
                return;

            long finishedTicks = Stopwatch.GetTimestamp();

            lock (Sync)
            {
                if (_active == 0)
                    return;

                RenderCallback.Add(finishedTicks - startedTicks);

                if (_visualMotionFrameCount < _visualMotionFrames.Length)
                {
                    _visualMotionFrames[_visualMotionFrameCount++] =
                        new VisualMotionFrame(
                            finishedTicks,
                            vinylX,
                            vinylAngle,
                            coverX);
                }
            }
        }

        public static void RecordMotionPreparation(long startedTicks) =>
            RecordDuration(MotionPreparation, startedTicks);

        public static void RecordUiHeartbeat()
        {
            if (!IsActive)
                return;

            long now = Stopwatch.GetTimestamp();

            lock (Sync)
            {
                if (_active == 0)
                    return;

                if (_lastUiHeartbeatTicks != 0)
                {
                    AddSample(
                        _uiIntervals,
                        ref _uiIntervalCount,
                        now - _lastUiHeartbeatTicks);
                }

                _lastUiHeartbeatTicks = now;
            }
        }

        public static void RecordPanelMeasure(
            long startedTicks,
            int itemCount,
            int realizedChildCount)
        {
            if (startedTicks == 0)
                return;

            long elapsed = Stopwatch.GetTimestamp() - startedTicks;

            lock (Sync)
            {
                if (_active == 0)
                    return;

                PanelMeasure.Add(elapsed);

                _lastMeasureStartOffsetTicks =
                    Math.Max(0, startedTicks - _startedTicks);
                _lastMeasureBeforeFirstFrame =
                    _firstFrameTicks == 0 || startedTicks < _firstFrameTicks;
                if (_lastMeasureBeforeFirstFrame)
                    _measureBeforeFirstFrame++;

                if (itemCount > _maximumPanelItemCount)
                    _maximumPanelItemCount = itemCount;

                if (realizedChildCount > _maximumRealizedChildCount)
                    _maximumRealizedChildCount = realizedChildCount;
            }
        }

        public static void RecordPanelArrange(
            long startedTicks,
            int itemCount,
            int realizedChildCount)
        {
            if (startedTicks == 0)
                return;

            long elapsed = Stopwatch.GetTimestamp() - startedTicks;

            lock (Sync)
            {
                if (_active == 0)
                    return;

                PanelArrange.Add(elapsed);

                _lastArrangeStartOffsetTicks =
                    Math.Max(0, startedTicks - _startedTicks);
                _lastArrangeBeforeFirstFrame =
                    _firstFrameTicks == 0 || startedTicks < _firstFrameTicks;
                if (_lastArrangeBeforeFirstFrame)
                    _arrangeBeforeFirstFrame++;

                if (itemCount > _maximumPanelItemCount)
                    _maximumPanelItemCount = itemCount;

                if (realizedChildCount > _maximumRealizedChildCount)
                    _maximumRealizedChildCount = realizedChildCount;
            }
        }

        public static void RecordTitleMask(long startedTicks) =>
            RecordDuration(TitleMask, startedTicks);

        public static void RecordTitleMaskCacheHit()
        {
            if (!IsActive)
                return;

            lock (Sync)
            {
                if (_active != 0)
                    _titleMaskCacheHits++;
            }
        }

        public static void RecordArtworkRefresh(long startedTicks) =>
            RecordDuration(ArtworkRefresh, startedTicks);

        public static void RecordArtworkBindingRefresh(long startedTicks) =>
            RecordDuration(ArtworkBindingRefresh, startedTicks);

        public static void RecordArtworkMotionSetup(long startedTicks) =>
            RecordDuration(ArtworkMotionSetup, startedTicks);

        public static void RecordArtworkPreloadPlanning(long startedTicks) =>
            RecordDuration(ArtworkPreloadPlanning, startedTicks);

        public static void RecordForcedLayoutUpdate(long startedTicks)
        {
            if (startedTicks == 0 || !IsActive)
                return;

            long elapsed = Stopwatch.GetTimestamp() - startedTicks;

            lock (Sync)
            {
                if (_active == 0)
                    return;

                ForcedLayoutUpdate.Add(elapsed);
                _lastForcedLayoutStartOffsetTicks =
                    Math.Max(0, startedTicks - _startedTicks);
                _lastForcedLayoutBeforeFirstFrame =
                    _firstFrameTicks == 0 || startedTicks < _firstFrameTicks;
                if (_lastForcedLayoutBeforeFirstFrame)
                    _forcedLayoutBeforeFirstFrame++;
            }
        }

        public static void RecordOpenStopScrolling(long startedTicks) =>
            RecordDuration(OpenStopScrolling, startedTicks);

        public static void RecordOpenRequestArtworkRefresh(long startedTicks) =>
            RecordDuration(OpenRequestArtworkRefresh, startedTicks);

        public static void RecordOpenHidePlaybackTimeline(long startedTicks) =>
            RecordDuration(OpenHidePlaybackTimeline, startedTicks);

        public static void RecordOpenArtworkMotionSetup(long startedTicks) =>
            RecordDuration(OpenArtworkMotionSetup, startedTicks);

        public static void RecordOpenStartVinylMotion(long startedTicks) =>
            RecordDuration(OpenStartVinylMotion, startedTicks);

        public static void RecordStartMotionPanelLookup(long startedTicks) =>
            RecordDuration(StartMotionPanelLookup, startedTicks);

        public static void RecordStartMotionPanelPreparation(long startedTicks) =>
            RecordDuration(StartMotionPanelPreparation, startedTicks);

        public static void RecordStartMotionStateSetup(long startedTicks) =>
            RecordDuration(StartMotionStateSetup, startedTicks);

        public static void RecordStartMotionRenderingSubscription(long startedTicks) =>
            RecordDuration(StartMotionRenderingSubscription, startedTicks);

        public static void RecordArtworkBatch(long startedTicks) =>
            RecordDuration(ArtworkBatch, startedTicks);

        public static void RecordSyncProgressReport()
        {
            if (!IsActive)
                return;

            lock (Sync)
            {
                if (_active != 0)
                    _syncProgressReports++;
            }
        }

        public static void RecordSyncProgressUiUpdate()
        {
            if (!IsActive)
                return;

            lock (Sync)
            {
                if (_active != 0)
                    _syncProgressUiUpdates++;
            }
        }

        public static void RecordPlaybackMonitorTick(long startedTicks) =>
            RecordDuration(PlaybackMonitorTick, startedTicks);

        public static void RecordPlaybackTimelineUpdate(long startedTicks) =>
            RecordDuration(PlaybackTimelineUpdate, startedTicks);

        public static void RecordPlaybackTimelineHiddenSkip()
        {
            if (!IsActive)
                return;

            lock (Sync)
            {
                if (_active != 0)
                    _playbackTimelineHiddenSkips++;
            }
        }

        public static void MarkCompleted(bool artworkBatchRunning)
        {
            if (!IsActive)
                return;

            bool hasDwmSnapshot =
                TryGetDwmTimingInfo(
                    out DwmTimingInfo dwmAtCompletion,
                    out int dwmCompletionHResult);

            lock (Sync)
            {
                if (_active != 0 && _completedTicks == 0)
                {
                    _completedTicks = Stopwatch.GetTimestamp();
                    _gcPauseAtCompletion = GC.GetTotalPauseDuration();
                    _hasGcPauseCompletionSnapshot = true;
                    _artworkBatchRunningAtCompletion = artworkBatchRunning;
                    _hasCompletionSnapshot = true;
                    _dwmAtCompletion = dwmAtCompletion;
                    _hasDwmCompletionSnapshot = hasDwmSnapshot;
                    _dwmCompletionHResult = dwmCompletionHResult;
                }
            }
        }

        private static void RecordDuration(
            DurationMetric metric,
            long startedTicks)
        {
            if (startedTicks == 0 || !IsActive)
                return;

            long elapsed = Stopwatch.GetTimestamp() - startedTicks;

            lock (Sync)
            {
                if (_active != 0)
                    metric.Add(elapsed);
            }
        }

        private static void AddSample(
            long[] samples,
            ref int count,
            long value)
        {
            if (count >= samples.Length)
                return;

            samples[count++] = Math.Max(0, value);
        }

        private static long ToTicks(double milliseconds) =>
            (long)(Stopwatch.Frequency * milliseconds / 1000.0);

        private static double ToMilliseconds(long ticks) =>
            ticks * 1000.0 / Stopwatch.Frequency;

        private static void WatchdogLoop(int sessionVersion)
        {
            while (IsActive &&
                   Volatile.Read(ref _sessionVersion) == sessionVersion)
            {
                Thread.Sleep(100);

                if (!IsActive)
                    return;

                string? report = null;

                lock (Sync)
                {
                    if (_active == 0 ||
                        _sessionVersion != sessionVersion)
                    {
                        return;
                    }

                    long now = Stopwatch.GetTimestamp();

                    double sessionMs =
                        ToMilliseconds(now - _startedTicks);

                    double completedMs =
                        _completedTicks == 0
                            ? 0
                            : ToMilliseconds(now - _completedTicks);

                    double frameSilenceMs =
                        _lastFrameTicks == 0
                            ? sessionMs
                            : ToMilliseconds(now - _lastFrameTicks);

                    string reason = string.Empty;

                    if (_completedTicks != 0 &&
                        completedMs >= ReportAfterCompletionMilliseconds)
                    {
                        reason = "Движение завершилось; собран контрольный интервал после анимации.";
                    }
                    else if (_completedTicks == 0 &&
                             sessionMs >= 1000.0 &&
                             frameSilenceMs >= RenderSilenceReportMilliseconds)
                    {
                        reason = $"События кадров не поступают {frameSilenceMs:F0} мс; движение могло зависнуть.";
                    }
                    else if (sessionMs >= MaximumSessionMilliseconds)
                    {
                        reason = $"Превышено контрольное время {sessionMs:F0} мс.";
                    }

                    if (reason.Length > 0)
                    {
                        report = BuildReportLocked(now, reason);
                        Volatile.Write(ref _active, 0);
                    }
                }

                if (report != null)
                {
                    if (ShowAutomaticReportWindow)
                    {
                        try
                        {
                            NativeMessageBox(
                                IntPtr.Zero,
                                report,
                                "playerr — профилирование движения пластинки",
                                MessageBoxOk |
                                MessageBoxIconInformation |
                                MessageBoxSystemModal |
                                MessageBoxSetForeground);
                        }
                        catch
                        {
                            // Ошибка вывода отчёта не должна затрагивать приложение.
                        }
                    }

                    return;
                }
            }
        }

        private static string BuildReportLocked(
            long now,
            string reason)
        {
            double elapsedMs =
                ToMilliseconds(now - _startedTicks);

            double frameSilenceMs =
                _completedTicks != 0
                    ? 0
                    : _lastFrameTicks == 0
                        ? elapsedMs
                        : ToMilliseconds(now - _lastFrameTicks);

            double lastFrameOffsetMs =
                _lastFrameTicks == 0
                    ? 0
                    : ToMilliseconds(_lastFrameTicks - _startedTicks);

            double firstFrameOffsetMs =
                _firstFrameTicks == 0
                    ? -1
                    : ToMilliseconds(_firstFrameTicks - _startedTicks);

            TimeSpan gcPauseAtReport = GC.GetTotalPauseDuration();

            TimeSpan gcPauseDuringMotion =
                _hasGcPauseCompletionSnapshot
                    ? _gcPauseAtCompletion - _gcPauseAtStart
                    : gcPauseAtReport - _gcPauseAtStart;

            TimeSpan gcPauseAfterMotion =
                _hasGcPauseCompletionSnapshot
                    ? gcPauseAtReport - _gcPauseAtCompletion
                    : TimeSpan.Zero;

            DwmTimingInfo dwmAtEnd;
            bool hasDwmEndSnapshot;
            int dwmEndHResult;

            if (_hasDwmCompletionSnapshot)
            {
                dwmAtEnd = _dwmAtCompletion;
                hasDwmEndSnapshot = true;
                dwmEndHResult = _dwmCompletionHResult;
            }
            else
            {
                hasDwmEndSnapshot =
                    TryGetDwmTimingInfo(
                        out dwmAtEnd,
                        out dwmEndHResult);
            }

            double cpuPercent = 0;
            long workingSet = 0;

            try
            {
                if (_process != null)
                {
                    _process.Refresh();
                    workingSet = _process.WorkingSet64;

                    double wallSeconds = Math.Max(0.001, elapsedMs / 1000.0);
                    double cpuSeconds =
                        Math.Max(
                            0,
                            (_process.TotalProcessorTime - _processCpuAtStart).TotalSeconds);

                    cpuPercent =
                        cpuSeconds /
                        (wallSeconds * Math.Max(1, Environment.ProcessorCount)) *
                        100.0;
                }
            }
            catch
            {
                // Остальная часть отчёта остаётся доступной.
            }

            ThreadPool.GetAvailableThreads(
                out int availableWorkers,
                out int availableIo);

            var builder = new StringBuilder(5000);

            builder.AppendLine("Причина формирования: " + reason);
            builder.AppendLine("Движение: " + _direction);
            builder.AppendLine($"Длительность измерения: {elapsedMs:F0} мс");
            builder.AppendLine($"UI thread: {_uiThreadId}");
            builder.AppendLine(
                $"Элементов списка в начале: {_itemCountAtStart}; " +
                $"реализовано в начале: {_realizedCountAtStart}");
            builder.AppendLine(
                $"Максимум элементов панели: {_maximumPanelItemCount}; " +
                $"максимум реализованных строк: {_maximumRealizedChildCount}");
            builder.AppendLine(
                $"WPF Render Tier: {_renderTier >> 16} " +
                $"(Tier={_renderTier}); ProcessRenderMode={_renderMode}");
            builder.AppendLine();

            builder.AppendLine("ПОДГОТОВКА ДВИЖЕНИЯ ДО ПЕРВОГО КАДРА");
            builder.AppendLine(MotionPreparation.Format());
            builder.AppendLine();

            builder.AppendLine("ПОКАДРОВАЯ ГЕОМЕТРИЯ ДВИЖЕНИЯ (WPF)");
            builder.AppendLine(FormatVisualMotionReport());
            builder.AppendLine();

            builder.AppendLine("КАДРЫ COMPOSITIONTARGET.RENDERING");
            builder.AppendLine(
                $"Обработчик кадров: {RenderCallback.Format()}");
            builder.AppendLine(
                $"Интервалы между входами в обработчик (Stopwatch): {FormatIntervals(_frameIntervals, _frameIntervalCount)}");
            builder.AppendLine(
                $"Интервалы WPF RenderingTime (временная шкала анимации): {FormatIntervals(_renderingTimeIntervals, _renderingTimeIntervalCount)}; " +
                $"повторяющихся временных меток={_renderingTimeDuplicateCount}; " +
                $"обратных скачков времени={_renderingTimeBackwardsCount}");
            builder.AppendLine(
                firstFrameOffsetMs >= 0
                    ? $"Первый кадр после начала движения: {firstFrameOffsetMs:F1} мс."
                    : "Первый кадр не зарегистрирован.");
            builder.AppendLine(
                _completedTicks != 0
                    ? $"Последний кадр во время движения: +{lastFrameOffsetMs:F1} мс от старта."
                    : $"Пауза с последнего кадра: {frameSilenceMs:F1} мс.");
            builder.AppendLine(
                $"Предзагрузка обложек уже шла в начале: {(_artworkBatchRunningAtStart ? "да" : "нет")}");
            builder.AppendLine(
                _hasCompletionSnapshot
                    ? $"Предзагрузка обложек шла в момент завершения движения: {(_artworkBatchRunningAtCompletion ? "да" : "нет")}"
                    : "Состояние предзагрузки на завершении: движение не завершилось.");
            builder.AppendLine();
            builder.AppendLine("DESKTOP WINDOW MANAGER (ФАКТИЧЕСКАЯ КОМПОЗИЦИЯ)");
            builder.AppendLine(
                FormatDwmSnapshot(
                    hasDwmEndSnapshot,
                    dwmEndHResult,
                    dwmAtEnd));
            builder.AppendLine();

            builder.AppendLine("ОТЗЫВЧИВОСТЬ UI-ПОТОКА");
            builder.AppendLine(
                $"Пульс Dispatcher (таймер 33 мс, приоритет Input): {FormatIntervals(_uiIntervals, _uiIntervalCount)}");
            builder.AppendLine();

            builder.AppendLine("WPF LAYOUT И ТЕКСТОВЫЕ МАСКИ");
            builder.AppendLine("MeasureOverride: " + PanelMeasure.Format());
            builder.AppendLine("ArrangeOverride: " + PanelArrange.Format());
            builder.AppendLine("CreateTitleOpacityMask: " + TitleMask.Format());
            builder.AppendLine($"Повторно использовано масок из кеша: {_titleMaskCacheHits}");
            builder.AppendLine();

            builder.AppendLine("ОБЛОЖКИ И ВИЗУАЛЬНОЕ ОБНОВЛЕНИЕ");
            builder.AppendLine("VisibleArtworkRefreshTimer: " + ArtworkRefresh.Format());
            builder.AppendLine("RefreshVisibleArtworkBindings: " + ArtworkBindingRefresh.Format());
            builder.AppendLine("ApplyArtworkMotionRendering: " + ArtworkMotionSetup.Format());
            builder.AppendLine("StartVisibleArtworkPreloadIfNeeded: " + ArtworkPreloadPlanning.Format());
            builder.AppendLine("Принудительный TrackList.UpdateLayout: " + ForcedLayoutUpdate.Format());
            builder.AppendLine("Пакет фоновой загрузки обложек: " + ArtworkBatch.Format());
            builder.AppendLine();

            builder.AppendLine("ФОНОВАЯ СИНХРОНИЗАЦИЯ");
            builder.AppendLine($"Сообщений прогресса получено: {_syncProgressReports}");
            builder.AppendLine($"Обновлений интерфейса синхронизации: {_syncProgressUiUpdates}");
            builder.AppendLine();

            builder.AppendLine("ВОСПРОИЗВЕДЕНИЕ И ПОЛОСА ПРОГРЕССА");
            builder.AppendLine("PlaybackMonitorTimer_Tick: " + PlaybackMonitorTick.Format());
            builder.AppendLine("UpdatePlaybackTimeline: " + PlaybackTimelineUpdate.Format());
            builder.AppendLine(
                $"Обновления прогресса пропущены, пока полоса скрыта: {_playbackTimelineHiddenSkips}");
            builder.AppendLine();

            builder.AppendLine("ЭТАПЫ ПОДГОТОВКИ ОТКРЫТИЯ");
            builder.AppendLine("OpenVinyl → StopScrolling: " + OpenStopScrolling.Format());
            builder.AppendLine("OpenVinyl → RequestVisibleArtworkRefresh: " + OpenRequestArtworkRefresh.Format());
            builder.AppendLine("OpenVinyl → Hide playback timeline: " + OpenHidePlaybackTimeline.Format());
            builder.AppendLine("OpenVinyl → SetArtworkMotionRendering: " + OpenArtworkMotionSetup.Format());
            builder.AppendLine("OpenVinyl → StartVinylMotion: " + OpenStartVinylMotion.Format());
            builder.AppendLine("StartVinylMotion → поиск ArcTrackPanel: " + StartMotionPanelLookup.Format());
            builder.AppendLine("StartVinylMotion → подготовка смещения панели: " + StartMotionPanelPreparation.Format());
            builder.AppendLine("StartVinylMotion → расчёт параметров движения: " + StartMotionStateSetup.Format());
            builder.AppendLine("StartVinylMotion → подписка на Rendering: " + StartMotionRenderingSubscription.Format());
            builder.AppendLine();

            builder.AppendLine("LAYOUT ОТНОСИТЕЛЬНО ПЕРВОГО КАДРА");
            builder.AppendLine(
                $"MeasureOverride до первого кадра: {_measureBeforeFirstFrame}; " +
                $"последний запуск: +{ToMilliseconds(_lastMeasureStartOffsetTicks):F2} мс; " +
                $"до первого кадра: {(_lastMeasureBeforeFirstFrame ? "да" : "нет")}");
            builder.AppendLine(
                $"ArrangeOverride до первого кадра: {_arrangeBeforeFirstFrame}; " +
                $"последний запуск: +{ToMilliseconds(_lastArrangeStartOffsetTicks):F2} мс; " +
                $"до первого кадра: {(_lastArrangeBeforeFirstFrame ? "да" : "нет")}");
            builder.AppendLine(
                $"TrackList.UpdateLayout до первого кадра: {_forcedLayoutBeforeFirstFrame}; " +
                $"последний запуск: +{ToMilliseconds(_lastForcedLayoutStartOffsetTicks):F2} мс; " +
                $"до первого кадра: {(_lastForcedLayoutBeforeFirstFrame ? "да" : "нет")}");
            builder.AppendLine();

            builder.AppendLine("ПАУЗЫ СБОРЩИКА МУСОРА (GC)");
            if (_hasGcPauseCompletionSnapshot)
            {
                builder.AppendLine(
                    $"Во время движения: {gcPauseDuringMotion.TotalMilliseconds:F2} мс");
                builder.AppendLine(
                    $"После движения до отчёта: {gcPauseAfterMotion.TotalMilliseconds:F2} мс");
            }
            else
            {
                builder.AppendLine(
                    $"От начала диагностики до отчёта (движение не завершилось): {gcPauseDuringMotion.TotalMilliseconds:F2} мс");
            }
            builder.AppendLine(
                "Источник: разница снимков GC.GetTotalPauseDuration(), накопительного времени пауз GC с начала процесса.");
            builder.AppendLine();

            builder.AppendLine("РЕСУРСЫ ПРОЦЕССА");
            builder.AppendLine($"CPU процесса: {cpuPercent:F1}% от общей мощности логических процессоров");
            builder.AppendLine($"Память процесса: {workingSet / 1024 / 1024} МБ");
            builder.AppendLine(
                $"GC за интервал: Gen0={GC.CollectionCount(0) - _gc0AtStart}; " +
                $"Gen1={GC.CollectionCount(1) - _gc1AtStart}; " +
                $"Gen2={GC.CollectionCount(2) - _gc2AtStart}");
            builder.AppendLine(
                $"Свободные потоки ThreadPool: worker={availableWorkers}; I/O={availableIo}");
            builder.AppendLine();

            builder.AppendLine("КАК ЧИТАТЬ РЕЗУЛЬТАТ");
            builder.AppendLine(
                "Большие интервалы Input-пульса означают, что Dispatcher долго не обрабатывал задачи приоритета ввода.");
            builder.AppendLine(
                "Если WPF-события кадров регулярны, но DWM показывает пропуски или поздние кадры, проблема находится ниже уровня обработчика WPF.");
            builder.AppendLine(
                "DWM-счётчики относятся к композиции Windows и могут учитывать активность других окон рабочего стола.");
            builder.AppendLine(
                "Большие Measure/Arrange/маски укажут на стоимость layout панели.");
            builder.AppendLine(
                "Большие значения блока обложек укажут на синхронную работу кеша/предзагрузки.");
            builder.AppendLine();
            builder.AppendLine(
                "Скопировать весь отчёт: нажми Ctrl+C и вставь текст в ответ.");

            return builder.ToString();
        }

        private static string FormatVisualMotionReport()
        {
            int count = _visualMotionFrameCount;

            if (count < 2)
                return "Недостаточно кадров для анализа геометрии движения.";

            long motionStartTicks = _visualMotionFrames[0].Ticks;
            long lastSampleTicks = _visualMotionFrames[count - 1].Ticks;

            long startWindowEndTicks =
                motionStartTicks + ToTicks(120.0);

            long finishWindowStartTicks =
                Math.Max(
                    motionStartTicks,
                    lastSampleTicks - ToTicks(120.0));

            var builder = new StringBuilder(1200);

            builder.AppendLine(
                $"Записано кадровых состояний: {count}; " +
                $"первый отсчёт: +{ToMilliseconds(motionStartTicks - _startedTicks):F2} мс; " +
                $"последний отсчёт: +{ToMilliseconds(lastSampleTicks - _startedTicks):F2} мс; " +
                $"движение завершено: {(_completedTicks != 0 ? "да" : "нет")}.");

            builder.AppendLine(
                "Источник: координаты и угол WPF Transform после каждого обработчика " +
                "CompositionTarget.Rendering; единицы — WPF DIP. Это не захват " +
                "физических пикселей монитора.");

            builder.AppendLine(
                "Начальные 120 мс: " +
                FormatVisualMotionWindow(
                    motionStartTicks,
                    startWindowEndTicks));

            builder.AppendLine(
                "Последние 120 мс: " +
                FormatVisualMotionWindow(
                    finishWindowStartTicks,
                    lastSampleTicks));

            VisualMotionFrame first = _visualMotionFrames[0];
            VisualMotionFrame last = _visualMotionFrames[count - 1];

            builder.Append(
                $"Общее изменение: Vinyl X {first.VinylX:F2} → {last.VinylX:F2}; " +
                $"угол {first.VinylAngle:F3}° → {last.VinylAngle:F3}°; " +
                $"обложка X {first.CoverX:F2} → {last.CoverX:F2}.");

            return builder.ToString().TrimEnd();
        }


        private static string FormatVisualMotionWindow(
            long fromTicks,
            long toTicks)
        {
            if (toTicks <= fromTicks)
                return "временной интервал недоступен";

            int count = _visualMotionFrameCount;
            if (count < 2)
                return "недостаточно отсчётов";

            int firstIndex = 0;
            while (firstIndex < count &&
                   _visualMotionFrames[firstIndex].Ticks < fromTicks)
            {
                firstIndex++;
            }

            if (firstIndex > 0)
                firstIndex--;

            int lastIndex = count - 1;
            while (lastIndex >= firstIndex &&
                   _visualMotionFrames[lastIndex].Ticks > toTicks)
            {
                lastIndex--;
            }

            if (lastIndex <= firstIndex)
                return "недостаточно отсчётов в окне";

            double totalDistance = 0;
            double totalElapsedSeconds = 0;
            double firstSpeed = 0;
            double lastSpeed = 0;
            double maximumStepX = 0;
            double maximumStepAngle = 0;
            double maximumStepCover = 0;
            int intervalCount = 0;

            for (int i = firstIndex + 1; i <= lastIndex; i++)
            {
                VisualMotionFrame previous = _visualMotionFrames[i - 1];
                VisualMotionFrame current = _visualMotionFrames[i];

                if (current.Ticks < fromTicks ||
                    current.Ticks > toTicks)
                {
                    continue;
                }

                long elapsedTicks = current.Ticks - previous.Ticks;
                if (elapsedTicks <= 0)
                    continue;

                double elapsedSeconds =
                    (double)elapsedTicks / Stopwatch.Frequency;

                double stepX =
                    Math.Abs(current.VinylX - previous.VinylX);
                double stepAngle =
                    Math.Abs(current.VinylAngle - previous.VinylAngle);
                double stepCover =
                    Math.Abs(current.CoverX - previous.CoverX);

                double speed = stepX / elapsedSeconds;

                if (intervalCount == 0)
                    firstSpeed = speed;

                lastSpeed = speed;
                totalDistance += stepX;
                totalElapsedSeconds += elapsedSeconds;

                if (stepX > maximumStepX)
                    maximumStepX = stepX;
                if (stepAngle > maximumStepAngle)
                    maximumStepAngle = stepAngle;
                if (stepCover > maximumStepCover)
                    maximumStepCover = stepCover;

                intervalCount++;
            }

            if (intervalCount == 0 || totalElapsedSeconds <= 0)
                return "нет пригодных интервалов";

            double averageSpeed =
                totalDistance / totalElapsedSeconds;

            return
                $"интервалов={intervalCount}; " +
                $"средняя скорость={averageSpeed:F1} WPF-ед./с; " +
                $"первая={firstSpeed:F1}; последняя={lastSpeed:F1} WPF-ед./с; " +
                $"макс. ΔX/кадр={maximumStepX:F2} WPF-ед.; " +
                $"макс. Δугла/кадр={maximumStepAngle:F4}°; " +
                $"макс. Δобложки/кадр={maximumStepCover:F2} WPF-ед.";
        }


        private static bool TryGetDwmTimingInfo(
            out DwmTimingInfo timingInfo,
            out int hResult)
        {
            timingInfo = new DwmTimingInfo
            {
                Size = (uint)Marshal.SizeOf<DwmTimingInfo>()
            };

            try
            {
                hResult = DwmGetCompositionTimingInfo(
                    IntPtr.Zero,
                    ref timingInfo);

                return hResult >= 0;
            }
            catch (Exception exception)
            {
                hResult = exception.HResult;
                return false;
            }
        }

        private static string FormatDwmSnapshot(
            bool hasEndSnapshot,
            int endHResult,
            DwmTimingInfo end)
        {
            if (!_hasDwmStartSnapshot)
            {
                return
                    $"DWM API недоступен в начале измерения; HRESULT=0x{_dwmStartHResult:X8}.";
            }

            if (!hasEndSnapshot)
            {
                return
                    $"DWM API недоступен в конце измерения; HRESULT=0x{endHResult:X8}.";
            }

            double refreshHz =
                _dwmAtStart.RefreshRate.Denominator == 0
                    ? 0
                    : (double)_dwmAtStart.RefreshRate.Numerator /
                      _dwmAtStart.RefreshRate.Denominator;

            double composeHz =
                end.ComposeRate.Denominator == 0
                    ? 0
                    : (double)end.ComposeRate.Numerator /
                      end.ComposeRate.Denominator;

            return
                $"Частота монитора: {refreshHz:F2} Гц; " +
                $"частота композиции DWM в конце: {composeHz:F2} Гц; " +
                $"обновлений экрана за движение: {GetDelta(end.RefreshCount, _dwmAtStart.RefreshCount)}; " +
                $"DWM frame ID Δ: displayed={GetDelta(end.FrameDisplayed, _dwmAtStart.FrameDisplayed)}, " +
                $"complete={GetDelta(end.FrameComplete, _dwmAtStart.FrameComplete)}, " +
                $"refresh-displayed={GetDelta(end.RefreshFrameDisplayed, _dwmAtStart.RefreshFrameDisplayed)}; " +
                $"счётчики интервала: показано={end.FramesDisplayed}, " +
                $"завершено={end.FramesComplete}, отброшено={end.FramesDropped}, " +
                $"пропущено={end.FramesMissed}, поздно={end.FramesLate}; " +
                $"ожидает подтверждения сейчас: {end.FramesOutstanding}.";


        }

        private static ulong GetDelta(ulong current, ulong previous)
        {
            return current >= previous
                ? current - previous
                : current;
        }

        [DllImport(
            "dwmapi.dll",
            EntryPoint = "DwmGetCompositionTimingInfo",
            ExactSpelling = true,
            PreserveSig = true)]
        private static extern int DwmGetCompositionTimingInfo(
            IntPtr hwnd,
            ref DwmTimingInfo timingInfo);

        private static string FormatIntervals(long[] samples, int count)
        {
            if (count == 0)
                return "измерений нет";

            var sorted = new long[count];
            Array.Copy(samples, sorted, count);
            Array.Sort(sorted);

            double p50 = ToMilliseconds(sorted[(int)Math.Floor((count - 1) * 0.50)]);
            double p95 = ToMilliseconds(sorted[(int)Math.Floor((count - 1) * 0.95)]);
            double p99 = ToMilliseconds(sorted[(int)Math.Floor((count - 1) * 0.99)]);
            double max = ToMilliseconds(sorted[count - 1]);

            long above20 = 0;
            long above33 = 0;
            long above50 = 0;
            long above100 = 0;

            for (int i = 0; i < count; i++)
            {
                if (samples[i] > ToTicks(20.0)) above20++;
                if (samples[i] > ToTicks(33.0)) above33++;
                if (samples[i] > ToTicks(50.0)) above50++;
                if (samples[i] > ToTicks(100.0)) above100++;
            }

            return
                $"n={count}; p50={p50:F2} мс; p95={p95:F2} мс; " +
                $"p99={p99:F2} мс; max={max:F2} мс; " +
                $">20мс={above20}; >33мс={above33}; " +
                $">50мс={above50}; >100мс={above100}";
        }

        [DllImport(
            "user32.dll",
            EntryPoint = "MessageBoxW",
            CharSet = CharSet.Unicode,
            ExactSpelling = true)]
        private static extern int NativeMessageBox(
            IntPtr hWnd,
            string text,
            string caption,
            uint type);
    }
}
