using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace playerr
{
    /// <summary>
    /// Одноразовый замер первых кадров прокрутки после простоя.
    /// Не создаёт таймеров, потоков, файлов или постоянных подписок.
    /// </summary>
    internal static class ScrollStartupDiagnostics
    {
        private const double MinimumIdleMilliseconds = 1500.0;
        private const int FrameSampleLimit = 12;

        private sealed class DurationMetric
        {
            public int Count;
            public long TotalTicks;
            public long MaximumTicks;

            public void Reset()
            {
                Count = 0;
                TotalTicks = 0;
                MaximumTicks = 0;
            }

            public void Add(long ticks)
            {
                if (ticks < 0)
                    ticks = 0;

                Count++;
                TotalTicks += ticks;

                if (ticks > MaximumTicks)
                    MaximumTicks = ticks;
            }

            public string Format()
            {
                if (Count == 0)
                    return "вызовов=0";

                double average =
                    TotalTicks * 1000.0 /
                    Stopwatch.Frequency /
                    Count;

                double maximum =
                    MaximumTicks * 1000.0 /
                    Stopwatch.Frequency;

                return
                    $"вызовов={Count}; среднее={average.ToString("F2", CultureInfo.InvariantCulture)} мс; " +
                    $"максимум={maximum.ToString("F2", CultureInfo.InvariantCulture)} мс";
            }
        }

        private static readonly long[] FrameIntervals =
            new long[FrameSampleLimit - 1];

        private static readonly long[] RenderingTimeIntervals =
            new long[FrameSampleLimit - 1];

        private static readonly DurationMetric ArtworkSetup = new();
        private static readonly DurationMetric PanelMeasure = new();
        private static readonly DurationMetric PanelArrange = new();
        private static readonly DurationMetric TitleMask = new();

        private static bool _hasBeenArmed;
        private static bool _active;
        private static bool _reportTaken;
        private static bool _hasLastRenderingTime;

        private static long _startedTicks;
        private static long _firstFrameTicks;
        private static long _lastFrameTicks;
        private static long _lastRenderingTimeTicks;
        private static TimeSpan _gcPauseAtStart;
        private static TimeSpan _gcPauseAtSampleEnd;

        private static double _idleMilliseconds;
        private static int _itemCount;
        private static int _realizedCount;
        private static int _frameCount;
        private static int _frameIntervalCount;
        private static int _renderingTimeIntervalCount;
        private static int _renderingTimeDuplicates;
        private static int _renderingTimeBackwards;

        private static int _artworkRowsScanned;
        private static int _artworkImagesFound;

        private static bool _preloadWorkerAtStart;
        private static bool _refreshTimerAtStart;
        private static bool _preloadWorkerDuringSample;
        private static bool _refreshTimerDuringSample;

        public static long GetTimestamp() =>
            Stopwatch.GetTimestamp();

        public static long StartOperation() =>
            _active ? Stopwatch.GetTimestamp() : 0;

        public static void TryBeginAfterIdle(
            long lastStopTicks,
            int itemCount,
            int realizedCount,
            bool preloadWorkerRunning,
            bool refreshTimerEnabled)
        {
            if (_hasBeenArmed ||
                _active ||
                lastStopTicks <= 0)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();

            double idleMilliseconds =
                (now - lastStopTicks) *
                1000.0 /
                Stopwatch.Frequency;

            if (idleMilliseconds < MinimumIdleMilliseconds)
                return;

            _hasBeenArmed = true;
            _active = true;

            _startedTicks = now;
            _firstFrameTicks = 0;
            _lastFrameTicks = 0;
            _lastRenderingTimeTicks = 0;
            _hasLastRenderingTime = false;

            _idleMilliseconds = idleMilliseconds;
            _itemCount = itemCount;
            _realizedCount = realizedCount;

            _frameCount = 0;
            _frameIntervalCount = 0;
            _renderingTimeIntervalCount = 0;
            _renderingTimeDuplicates = 0;
            _renderingTimeBackwards = 0;

            _artworkRowsScanned = 0;
            _artworkImagesFound = 0;

            _preloadWorkerAtStart = preloadWorkerRunning;
            _refreshTimerAtStart = refreshTimerEnabled;
            _preloadWorkerDuringSample = preloadWorkerRunning;
            _refreshTimerDuringSample = refreshTimerEnabled;

            ArtworkSetup.Reset();
            PanelMeasure.Reset();
            PanelArrange.Reset();
            TitleMask.Reset();

            Array.Clear(FrameIntervals, 0, FrameIntervals.Length);
            Array.Clear(RenderingTimeIntervals, 0, RenderingTimeIntervals.Length);

            _gcPauseAtStart = GC.GetTotalPauseDuration();
            _gcPauseAtSampleEnd = TimeSpan.Zero;
        }

        public static void RecordArtworkSetup(long startedTicks) =>
            RecordDuration(ArtworkSetup, startedTicks);

        public static void RecordPanelMeasure(long startedTicks) =>
            RecordDuration(PanelMeasure, startedTicks);

        public static void RecordPanelArrange(long startedTicks) =>
            RecordDuration(PanelArrange, startedTicks);

        public static void RecordTitleMask(long startedTicks) =>
            RecordDuration(TitleMask, startedTicks);

        public static void RecordArtworkRowScanned()
        {
            if (_active)
                _artworkRowsScanned++;
        }

        public static void RecordArtworkImageFound()
        {
            if (_active)
                _artworkImagesFound++;
        }

        public static void RecordFrame(
            TimeSpan? renderingTime,
            bool preloadWorkerRunning,
            bool refreshTimerEnabled)
        {
            if (!_active)
                return;

            long now = Stopwatch.GetTimestamp();

            if (_frameCount == 0)
            {
                _firstFrameTicks = now;
            }
            else if (_frameIntervalCount < FrameIntervals.Length)
            {
                FrameIntervals[_frameIntervalCount++] =
                    now - _lastFrameTicks;
            }

            _lastFrameTicks = now;

            if (renderingTime.HasValue)
            {
                long renderingTicks = renderingTime.Value.Ticks;

                if (_hasLastRenderingTime)
                {
                    long delta = renderingTicks - _lastRenderingTimeTicks;

                    if (delta > 0 &&
                        _renderingTimeIntervalCount < RenderingTimeIntervals.Length)
                    {
                        RenderingTimeIntervals[_renderingTimeIntervalCount++] = delta;
                    }
                    else if (delta == 0)
                    {
                        _renderingTimeDuplicates++;
                    }
                    else
                    {
                        _renderingTimeBackwards++;
                    }
                }

                _lastRenderingTimeTicks = renderingTicks;
                _hasLastRenderingTime = true;
            }

            _preloadWorkerDuringSample |= preloadWorkerRunning;
            _refreshTimerDuringSample |= refreshTimerEnabled;

            _frameCount++;

            if (_frameCount >= FrameSampleLimit)
            {
                _gcPauseAtSampleEnd = GC.GetTotalPauseDuration();
                _active = false;
            }
        }

        public static string? FinishAndGetReport()
        {
            _active = false;

            if (!_hasBeenArmed ||
                _reportTaken ||
                _frameCount == 0)
            {
                return null;
            }

            _reportTaken = true;

            long firstFrameDelayTicks =
                _firstFrameTicks == 0
                    ? 0
                    : _firstFrameTicks - _startedTicks;

            TimeSpan gcPauseEnd =
                _frameCount >= FrameSampleLimit
                    ? _gcPauseAtSampleEnd
                    : GC.GetTotalPauseDuration();

            TimeSpan gcPause =
                gcPauseEnd - _gcPauseAtStart;

            var builder = new StringBuilder(2400);

            builder.AppendLine("Сценарий: прокрутка после простоя.");
            builder.AppendLine(
                $"Пауза до нового движения: {_idleMilliseconds.ToString("F0", CultureInfo.InvariantCulture)} мс.");
            builder.AppendLine(
                $"Элементов списка: {_itemCount}; реализованных строк в начале: {_realizedCount}.");
            builder.AppendLine(
                $"Записано первых событий Rendering: {_frameCount} из {FrameSampleLimit}.");

            builder.AppendLine();
            builder.AppendLine("СТАРТ ДО ПЕРВОГО КАДРА");
            builder.AppendLine(
                $"От начала обработки колеса до первого CompositionTarget.Rendering: " +
                $"{FormatMilliseconds(firstFrameDelayTicks)} мс.");
            builder.AppendLine(
                $"SetArtworkMotionRendering(true): {ArtworkSetup.Format()}");
            builder.AppendLine(
                $"Проверено строк настройки качества: {_artworkRowsScanned}; найдено изображений: {_artworkImagesFound}.");

            builder.AppendLine();
            builder.AppendLine("ПЕРВЫЕ КАДРЫ");
            builder.AppendLine(
                "Интервалы CompositionTarget.Rendering (Stopwatch): " +
                FormatIntervals(FrameIntervals, _frameIntervalCount));
            builder.AppendLine(
                "Интервалы RenderingTime WPF: " +
                FormatIntervals(RenderingTimeIntervals, _renderingTimeIntervalCount) +
                $"; повторов={_renderingTimeDuplicates}; обратных скачков={_renderingTimeBackwards}.");

            builder.AppendLine();
            builder.AppendLine("РАЗМЕТКА В ПЕРВЫХ КАДРАХ");
            builder.AppendLine("ArcTrackPanel.MeasureOverride: " + PanelMeasure.Format());
            builder.AppendLine("ArcTrackPanel.ArrangeOverride: " + PanelArrange.Format());
            builder.AppendLine("Создание масок названий: " + TitleMask.Format());

            builder.AppendLine();
            builder.AppendLine("ФОНОВАЯ ЗАГРУЗКА ОБЛОЖЕК");
            builder.AppendLine(
                $"Worker активен при начале: {YesNo(_preloadWorkerAtStart)}; " +
                $"в первых кадрах: {YesNo(_preloadWorkerDuringSample)}.");
            builder.AppendLine(
                $"Таймер обновления активен при начале: {YesNo(_refreshTimerAtStart)}; " +
                $"в первых кадрах: {YesNo(_refreshTimerDuringSample)}.");

            builder.AppendLine();
            builder.AppendLine(
                "Паузы GC за измеренный интервал: " +
                gcPause.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture) +
                " мс.");

            builder.AppendLine();
            builder.AppendLine(
                "Отчёт собран только для первых кадров. После выборки измерение отключено. " +
                "Скопировать окно целиком: Ctrl+C.");

            return builder.ToString();
        }

        private static void RecordDuration(
            DurationMetric metric,
            long startedTicks)
        {
            if (startedTicks == 0)
                return;

            metric.Add(Stopwatch.GetTimestamp() - startedTicks);
        }

        private static string FormatMilliseconds(long ticks)
        {
            return (ticks * 1000.0 / Stopwatch.Frequency)
                .ToString("F2", CultureInfo.InvariantCulture);
        }

        private static string FormatIntervals(long[] samples, int count)
        {
            if (count == 0)
                return "измерений нет";

            var builder = new StringBuilder(count * 10);

            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                    builder.Append(" / ");

                double milliseconds =
                    samples[i] * 1000.0 / Stopwatch.Frequency;

                builder.Append(
                    milliseconds.ToString("F2", CultureInfo.InvariantCulture));
            }

            return builder.ToString();
        }

        private static string YesNo(bool value) =>
            value ? "да" : "нет";
    }
}
