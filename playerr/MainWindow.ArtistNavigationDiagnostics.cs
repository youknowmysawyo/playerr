using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using playerr.Library;

namespace playerr
{
    public partial class MainWindow
    {
        private DispatcherTimer? _artistNavigationDiagnosticHeartbeatTimer;

        private void BeginArtistNavigationDiagnostics(ArtistCredit credit)
        {
            ArtistNavigationDiagnostics.Begin(
                credit.Name,
                Environment.CurrentManagedThreadId,
                GetArtistNavigationAudioProbe(),
                GetArtistNavigationAudioProbe);

            if (_artistNavigationDiagnosticHeartbeatTimer == null)
            {
                _artistNavigationDiagnosticHeartbeatTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(100)
                };

                _artistNavigationDiagnosticHeartbeatTimer.Tick +=
                    ArtistNavigationDiagnosticHeartbeatTimer_Tick;
            }

            _artistNavigationDiagnosticHeartbeatTimer.Start();

            ArtistNavigationDiagnostics.MarkUi(
                "Нажатие ссылки артиста",
                GetArtistNavigationUiSnapshot());
        }

        private void ArtistNavigationDiagnosticHeartbeatTimer_Tick(
            object? sender,
            EventArgs e)
        {
            if (!ArtistNavigationDiagnostics.IsActive)
            {
                _artistNavigationDiagnosticHeartbeatTimer?.Stop();
                return;
            }

            ArtistNavigationDiagnostics.MarkUi(
                "Пульс UI",
                GetArtistNavigationUiSnapshot());
        }

        private string GetArtistNavigationUiSnapshot()
        {
            string fileName = Path.GetFileName(
                _audioPlaybackService.CurrentFilePath ?? string.Empty);

            TimeSpan position = _audioPlaybackService.Position;
            TimeSpan duration = _audioPlaybackService.Duration;

            return
                $"UI thread={Environment.CurrentManagedThreadId}; " +
                $"audio={_audioPlaybackService.State}; " +
                $"hasTrack={_audioPlaybackService.HasCurrentTrack}; " +
                $"file={fileName}; " +
                $"position={position.TotalSeconds:F2}/{duration.TotalSeconds:F2}s; " +
                $"queue={_playbackQueueIndex + 1}/{_playbackQueue.Count}; " +
                $"requestVersion={_playbackRequestVersion}; " +
                $"endPending={_playbackEndTransitionPending}; " +
                $"monitorTimer={_playbackMonitorTimer?.IsEnabled == true}; " +
                $"vinylOpen={_isVinylOpen}; vinylAnimating={_isVinylAnimating}; " +
                $"searchMode={_isSearchMode}; " +
                $"tracks={_tracks.Count}; albums={_albums.Count}; " +
                $"displayedItems={TrackList.Items.Count}";
        }

        private string GetArtistNavigationAudioProbe()
        {
            string fileName = Path.GetFileName(
                _audioPlaybackService.CurrentFilePath ?? string.Empty);

            return
                $"state={_audioPlaybackService.State}; " +
                $"hasTrack={_audioPlaybackService.HasCurrentTrack}; " +
                $"file={fileName}";
        }
    }

    internal static class ArtistNavigationDiagnostics
    {
        private const double UiStallReportMilliseconds = 2800.0;
        private const double CompletedReportDelayMilliseconds = 3500.0;
        private const double MaximumSessionMilliseconds = 25000.0;
        private const int MaximumEventCount = 100;
        private static readonly bool ShowAutomaticReportWindow = false;

        private const uint MessageBoxOk = 0x00000000;
        private const uint MessageBoxIconWarning = 0x00000030;
        private const uint MessageBoxSystemModal = 0x00001000;
        private const uint MessageBoxSetForeground = 0x00010000;

        private static readonly object Sync = new();
        private static readonly List<string> Events = new();

        private static int _active;
        private static long _startedTicks;
        private static long _lastUiHeartbeatTicks;
        private static long _lastUiSnapshotTicks;
        private static long _completedTicks;
        private static int _uiThreadId;
        private static string _artistName = string.Empty;
        private static string _lastUiSnapshot = "Нет снимка UI.";
        private static string _lastAudioSnapshot = string.Empty;
        private static Func<string>? _audioProbe;
        private static Thread? _watchdogThread;
        private static double _maximumUiGapMilliseconds;
        private static Process? _process;
        private static TimeSpan _processCpuAtStart;
        private static int _gc0AtStart;
        private static int _gc1AtStart;
        private static int _gc2AtStart;

        public static bool IsActive =>
            Volatile.Read(ref _active) != 0;

        public static long Timestamp() =>
            Stopwatch.GetTimestamp();

        public static void Begin(
            string artistName,
            int uiThreadId,
            string initialAudioSnapshot,
            Func<string> audioProbe)
        {
            lock (Sync)
            {
                Events.Clear();

                _artistName = artistName;
                _uiThreadId = uiThreadId;
                _startedTicks = Stopwatch.GetTimestamp();
                _lastUiHeartbeatTicks = _startedTicks;
                _lastUiSnapshotTicks = _startedTicks;
                _completedTicks = 0;
                _maximumUiGapMilliseconds = 0;
                _lastUiSnapshot = "Диагностический снимок ещё не получен.";
                _lastAudioSnapshot = initialAudioSnapshot;
                _audioProbe = audioProbe;

                _process = Process.GetCurrentProcess();
                _processCpuAtStart = _process.TotalProcessorTime;

                _gc0AtStart = GC.CollectionCount(0);
                _gc1AtStart = GC.CollectionCount(1);
                _gc2AtStart = GC.CollectionCount(2);

                AddEventLocked(
                    "СТАРТ",
                    $"Артист={_artistName}; UI thread={_uiThreadId}; " +
                    $"начальное аудио: {initialAudioSnapshot}");

                Volatile.Write(ref _active, 1);
            }

            _watchdogThread = new Thread(WatchdogLoop)
            {
                IsBackground = true,
                Name = "playerr artist navigation watchdog",
                Priority = ThreadPriority.AboveNormal
            };

            _watchdogThread.Start();
        }

        public static void MarkUi(string stage, string details)
        {
            if (!IsActive)
                return;

            long now = Stopwatch.GetTimestamp();

            lock (Sync)
            {
                if (_active == 0)
                    return;

                UpdateUiHeartbeatLocked(now, details);

                if (!string.Equals(stage, "Пульс UI", StringComparison.Ordinal))
                    AddEventLocked(stage, details);
            }
        }

        public static void MarkUiDuration(
            string stage,
            long startedTicks,
            string details)
        {
            double elapsed = Stopwatch.GetElapsedTime(startedTicks).TotalMilliseconds;

            MarkUi(
                stage,
                $"длительность={elapsed:F1} мс; {details}");
        }

        public static void Mark(string stage, string details = "")
        {
            if (!IsActive)
                return;

            lock (Sync)
            {
                if (_active != 0)
                    AddEventLocked(stage, details);
            }
        }

        public static void RecordAudioOperation(
            string operation,
            string details = "",
            bool includeStackTrace = false)
        {
            if (!IsActive)
                return;

            string stack = string.Empty;

            if (includeStackTrace)
            {
                try
                {
                    stack = new StackTrace(1, true).ToString();
                    if (stack.Length > 1800)
                        stack = stack.Substring(0, 1800);
                }
                catch (Exception exception)
                {
                    stack = $"Не удалось получить стек вызовов: {exception.Message}";
                }
            }

            string combined = string.IsNullOrWhiteSpace(stack)
                ? details
                : $"{details}{Environment.NewLine}Стек вызовов:{Environment.NewLine}{stack}";

            lock (Sync)
            {
                if (_active != 0)
                    AddEventLocked($"АУДИО-КОМАНДА: {operation}", combined);
            }
        }

        public static void Complete(string finalUiSnapshot)
        {
            MarkUi("Завершение обработчика перехода", finalUiSnapshot);

            lock (Sync)
            {
                if (_active != 0)
                    _completedTicks = Stopwatch.GetTimestamp();
            }
        }

        private static void UpdateUiHeartbeatLocked(
            long now,
            string snapshot)
        {
            double gapMilliseconds =
                Stopwatch.GetElapsedTime(_lastUiHeartbeatTicks, now).TotalMilliseconds;

            if (gapMilliseconds > _maximumUiGapMilliseconds)
                _maximumUiGapMilliseconds = gapMilliseconds;

            if (gapMilliseconds > 220.0)
            {
                AddEventLocked(
                    "ЗАДЕРЖКА UI",
                    $"между heartbeat прошло {gapMilliseconds:F0} мс");
            }

            _lastUiHeartbeatTicks = now;
            _lastUiSnapshot = snapshot;

            if (now - _lastUiSnapshotTicks >= Stopwatch.Frequency / 2)
            {
                AddEventLocked("СНИМОК UI", snapshot);
                _lastUiSnapshotTicks = now;
            }
        }

        private static void WatchdogLoop()
        {
            while (IsActive)
            {
                Thread.Sleep(100);

                if (!IsActive)
                    return;

                string audioSnapshot = TryGetAudioSnapshot();

                string? report = null;
                string reportReason = string.Empty;

                lock (Sync)
                {
                    if (_active == 0)
                        return;

                    if (!string.Equals(
                            audioSnapshot,
                            _lastAudioSnapshot,
                            StringComparison.Ordinal))
                    {
                        _lastAudioSnapshot = audioSnapshot;
                        AddEventLocked("ИЗМЕНЕНИЕ СОСТОЯНИЯ АУДИО", audioSnapshot);
                    }

                    long now = Stopwatch.GetTimestamp();

                    double uiSilenceMilliseconds =
                        Stopwatch.GetElapsedTime(_lastUiHeartbeatTicks, now).TotalMilliseconds;

                    double sessionMilliseconds =
                        Stopwatch.GetElapsedTime(_startedTicks, now).TotalMilliseconds;

                    double completionMilliseconds =
                        _completedTicks == 0
                            ? 0
                            : Stopwatch.GetElapsedTime(_completedTicks, now).TotalMilliseconds;

                    if (uiSilenceMilliseconds >= UiStallReportMilliseconds)
                    {
                        reportReason =
                            $"Пульс UI отсутствует {uiSilenceMilliseconds:F0} мс.";
                    }
                    else if (_completedTicks != 0 &&
                             completionMilliseconds >= CompletedReportDelayMilliseconds)
                    {
                        reportReason =
                            "Обработчик перехода завершился; собран контрольный интервал после перехода.";
                    }
                    else if (sessionMilliseconds >= MaximumSessionMilliseconds)
                    {
                        reportReason =
                            $"Превышено контрольное время {sessionMilliseconds:F0} мс.";
                    }

                    if (!string.IsNullOrEmpty(reportReason))
                    {
                        AddEventLocked("ФОРМИРОВАНИЕ ОТЧЁТА", reportReason);
                        report = BuildReportLocked(now, reportReason);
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
                                "playerr — диагностика перехода к артисту",
                                MessageBoxOk |
                                MessageBoxIconWarning |
                                MessageBoxSystemModal |
                                MessageBoxSetForeground);
                        }
                        catch
                        {
                            // Watchdog не должен завершать поток приложения
                            // из-за ошибки показа диагностического окна.
                        }
                    }

                    return;
                }
            }
        }

        private static string TryGetAudioSnapshot()
        {
            Func<string>? probe;

            lock (Sync)
                probe = _audioProbe;

            if (probe == null)
                return "Аудиопроба недоступна.";

            try
            {
                return probe();
            }
            catch (Exception exception)
            {
                return $"Ошибка аудиопробы: {exception.GetType().Name}: {exception.Message}";
            }
        }

        private static string BuildReportLocked(
            long now,
            string reason)
        {
            double elapsedMilliseconds =
                Stopwatch.GetElapsedTime(_startedTicks, now).TotalMilliseconds;

            double uiSilenceMilliseconds =
                Stopwatch.GetElapsedTime(_lastUiHeartbeatTicks, now).TotalMilliseconds;

            double cpuPercent = 0;

            try
            {
                if (_process != null)
                {
                    _process.Refresh();

                    double wallSeconds =
                        Math.Max(0.001, elapsedMilliseconds / 1000.0);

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
                // Отчёт остаётся полезным и без показателя CPU.
            }

            ThreadPool.GetAvailableThreads(
                out int availableWorkerThreads,
                out int availableIoThreads);

            var builder = new StringBuilder();

            builder.AppendLine("Причина показа: " + reason);
            builder.AppendLine("Артист: " + _artistName);
            builder.AppendLine($"Длительность записи: {elapsedMilliseconds:F0} мс");
            builder.AppendLine($"Поток UI: {_uiThreadId}");
            builder.AppendLine(
                $"Последний heartbeat UI: {uiSilenceMilliseconds:F0} мс назад");
            builder.AppendLine(
                $"Максимальный интервал между heartbeat: {_maximumUiGapMilliseconds:F0} мс");
            builder.AppendLine("Последний снимок UI: " + _lastUiSnapshot);
            builder.AppendLine("Последняя проба аудио: " + _lastAudioSnapshot);
            builder.AppendLine(
                $"CPU процесса в среднем за интервал: {cpuPercent:F1}%");
            builder.AppendLine(
                $"Память процесса: {(_process?.WorkingSet64 ?? 0) / 1024 / 1024} МБ");
            builder.AppendLine(
                $"GC за интервал: Gen0={GC.CollectionCount(0) - _gc0AtStart}, " +
                $"Gen1={GC.CollectionCount(1) - _gc1AtStart}, " +
                $"Gen2={GC.CollectionCount(2) - _gc2AtStart}");
            builder.AppendLine(
                $"Свободные потоки ThreadPool: worker={availableWorkerThreads}, " +
                $"I/O={availableIoThreads}");
            builder.AppendLine();
            builder.AppendLine("СОБЫТИЯ (относительное время, мс):");

            foreach (string entry in Events)
                builder.AppendLine(entry);

            builder.AppendLine();
            builder.AppendLine(
                "Скопировать весь текст окна: нажми Ctrl+C. " +
                "Вставь скопированный текст в ответ.");

            return builder.ToString();
        }

        private static void AddEventLocked(
            string name,
            string details)
        {
            double elapsedMilliseconds =
                _startedTicks == 0
                    ? 0
                    : Stopwatch.GetElapsedTime(_startedTicks).TotalMilliseconds;

            string line =
                $"+{elapsedMilliseconds,8:F0} мс [T{Environment.CurrentManagedThreadId}] {name}";

            if (!string.IsNullOrWhiteSpace(details))
                line += ": " + details;

            Events.Add(line);

            if (Events.Count > MaximumEventCount)
                Events.RemoveAt(0);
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
