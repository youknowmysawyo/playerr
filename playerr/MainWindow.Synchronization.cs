using playerr.Library;
using playerr.Controls;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Input;
using System.Windows.Threading;

namespace playerr
{
    public partial class MainWindow
    {
        private readonly string _librarySourceDirectory =
            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile),
                "Music",
                "меня спасает только музыка v2");

        private LibraryDatabase? _syncDatabase;
        private LibrarySynchronizer? _librarySynchronizer;
        private LibraryFileSystemWatcher? _libraryFileWatcher;
        private CancellationTokenSource? _syncCancellation;

        private DispatcherTimer? _syncPopupCloseTimer;
        private DispatcherTimer? _libraryReloadTimer;
        private DispatcherTimer? _syncWatcherRetryTimer;
        private DispatcherTimer? _syncToastTimer;
        private int _syncToastAnimationVersion;
        private int _syncPopupAnimationVersion;

        private bool _librarySyncServicesStarted;
        private bool _librarySyncShuttingDown;
        private bool _librarySyncRunning;
        private bool _librarySyncPending;
        private bool _pendingLibraryReload;
        private bool _pendingReloadKeepsArtworkCache;

        private bool _syncIconVisible;
        private int _syncIconAnimationVersion;
        private bool _syncPopupVisible;

        private readonly LatestSynchronizationProgress
            _latestSynchronizationProgress = new();

        private DispatcherTimer? _syncProgressRefreshTimer;


        private sealed class LatestSynchronizationProgress
            : IProgress<LibrarySynchronizationProgress>
        {
            private readonly object _sync = new();
            private LibrarySynchronizationProgress? _latest;

            public void Report(LibrarySynchronizationProgress value)
            {
                lock (_sync)
                    _latest = value;

                VinylMotionDiagnostics.RecordSyncProgressReport();
            }

            public bool TryTakeLatest(
                out LibrarySynchronizationProgress? value)
            {
                lock (_sync)
                {
                    value = _latest;
                    _latest = null;
                }

                return value != null;
            }

            public void Clear()
            {
                lock (_sync)
                    _latest = null;
            }
        }


        // ------------------------------------------------------------
        // ЗАПУСК И ОСТАНОВКА СИНХРОНИЗАЦИИ
        // ------------------------------------------------------------

        private void StartLibrarySynchronization()
        {
            if (_librarySyncServicesStarted ||
                _librarySyncShuttingDown)
            {
                return;
            }

            SyncRootPathText.Text =
                _librarySourceDirectory;

            string databasePath =
                LibraryDatabase.GetDefaultDatabasePath();

            // Не создаём пустую базу автоматически: если рабочая SQLite
            // отсутствует, штатная загрузка уже сообщила об этом.
            // Синхронизация не должна случайно начинать новую библиотеку.
            if (!File.Exists(databasePath))
            {
                SyncStateBadge.Text = "Нет базы";
                SyncStateBadge.Foreground =
                    new SolidColorBrush(
                        Color.FromRgb(240, 190, 130));

                SyncStatusText.Text =
                    "Рабочая база музыкальной библиотеки не найдена. " +
                    "Автоматическое создание пустой базы отключено.";

                SyncNowButton.IsEnabled = false;
                SyncWatcherStatusText.Text =
                    "Сначала необходимо восстановить рабочую базу.";

                return;
            }

            _librarySyncServicesStarted = true;

            _syncDatabase =
                new LibraryDatabase(databasePath);

            _librarySynchronizer =
                new LibrarySynchronizer(_syncDatabase);

            LoadLastSuccessfulSynchronizationTime();

            _libraryFileWatcher =
                new LibraryFileSystemWatcher();

            _libraryFileWatcher.ChangeDetected +=
                LibraryFileWatcher_ChangeDetected;

            EnsureLibraryFileWatcherIsRunning();

            _syncWatcherRetryTimer =
                new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(15)
                };

            _syncWatcherRetryTimer.Tick +=
                SyncWatcherRetryTimer_Tick;

            _syncWatcherRetryTimer.Start();

            // Первая полная проверка начинается после загрузки интерфейса.
            // Уже сохранённая SQLite-библиотека к этому моменту показана.
            _ = RunLibrarySynchronizationAsync(
                "Проверка музыкальной папки при запуске.");
        }


        private void StopLibrarySynchronization()
        {
            _librarySyncShuttingDown = true;

            _syncPopupCloseTimer?.Stop();
            _libraryReloadTimer?.Stop();
            _syncWatcherRetryTimer?.Stop();
            _syncToastTimer?.Stop();
            _syncProgressRefreshTimer?.Stop();
            _latestSynchronizationProgress.Clear();
            _syncToastAnimationVersion++;

            if (_libraryFileWatcher != null)
            {
                _libraryFileWatcher.ChangeDetected -=
                    LibraryFileWatcher_ChangeDetected;

                _libraryFileWatcher.Dispose();
                _libraryFileWatcher = null;
            }

            _syncCancellation?.Cancel();

            _syncPopupAnimationVersion++;
            _syncPopupVisible = false;

            if (SyncPopup != null)
                SyncPopup.IsOpen = false;
        }


        private void EnsureLibraryFileWatcherIsRunning()
        {
            if (_libraryFileWatcher == null ||
                _librarySyncShuttingDown)
            {
                return;
            }

            if (_libraryFileWatcher.IsRunning)
            {
                SyncWatcherStatusText.Text =
                    "Автоматическое наблюдение включено";

                SyncWatcherStatusText.Foreground =
                    new SolidColorBrush(
                        Color.FromRgb(141, 201, 168));

                return;
            }

            try
            {
                _libraryFileWatcher.Start(
                    _librarySourceDirectory);

                SyncWatcherStatusText.Text =
                    "Автоматическое наблюдение включено";

                SyncWatcherStatusText.Foreground =
                    new SolidColorBrush(
                        Color.FromRgb(141, 201, 168));
            }
            catch (Exception exception)
            {
                SyncWatcherStatusText.Text =
                    "Наблюдение недоступно: " +
                    exception.Message;

                SyncWatcherStatusText.Foreground =
                    new SolidColorBrush(
                        Color.FromRgb(240, 190, 130));
            }
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ПОСЛЕДНЕЙ УСПЕШНОЙ ПРОВЕРКИ
        // ------------------------------------------------------------

        private void LoadLastSuccessfulSynchronizationTime()
        {
            if (_syncDatabase == null)
                return;

            try
            {
                _syncDatabase.Initialize();

                DateTimeOffset? lastSuccess =
                    new LibraryMetadataRepository(_syncDatabase)
                        .GetLastSuccessfulSyncUtc();

                SetLastSuccessfulSynchronizationTime(
                    lastSuccess);
            }
            catch (Exception exception)
            {
                SyncLastSuccessText.Text =
                    "Не удалось прочитать время последней проверки: " +
                    exception.Message;
            }
        }


        private void SetLastSuccessfulSynchronizationTime(
            DateTimeOffset? lastSuccess)
        {
            SyncLastSuccessText.Text =
                lastSuccess.HasValue
                    ? "Последняя успешная проверка: " +
                      lastSuccess.Value
                          .ToLocalTime()
                          .ToString("dd.MM.yyyy HH:mm")
                    : "Последняя успешная проверка: ещё не выполнялась";
        }


        private void SyncWatcherRetryTimer_Tick(
            object? sender,
            EventArgs e)
        {
            if (_librarySyncShuttingDown ||
                _libraryFileWatcher == null)
            {
                return;
            }

            if (!Directory.Exists(_librarySourceDirectory))
            {
                if (_libraryFileWatcher.IsRunning)
                    _libraryFileWatcher.Stop();

                SyncWatcherStatusText.Text =
                    "Музыкальная папка временно недоступна. " +
                    "Повторная проверка будет выполнена автоматически.";

                SyncWatcherStatusText.Foreground =
                    new SolidColorBrush(
                        Color.FromRgb(240, 190, 130));

                return;
            }

            if (_libraryFileWatcher.IsRunning)
                return;

            EnsureLibraryFileWatcherIsRunning();

            // Пока наблюдатель был недоступен, уведомления могли потеряться.
            // Как только он снова запустился, выполняем полную сверку.
            if (_libraryFileWatcher.IsRunning)
            {
                _ = RunLibrarySynchronizationAsync(
                    "Музыкальная папка снова доступна. Выполняется полная проверка.");
            }
        }


        // ------------------------------------------------------------
        // ЗАПРОСЫ НА СИНХРОНИЗАЦИЮ
        // ------------------------------------------------------------

        private async Task RunLibrarySynchronizationAsync(string reason)
        {
            if (_librarySyncShuttingDown)
                return;

            if (_librarySyncRunning)
            {
                _librarySyncPending = true;
                return;
            }

            if (_librarySynchronizer == null)
            {
                SyncStatusText.Text =
                    "Система синхронизации не инициализирована.";

                return;
            }

            _librarySyncRunning = true;

            try
            {
                string currentReason = reason;

                do
                {
                    _librarySyncPending = false;

                    await RunSingleLibrarySynchronizationAsync(
                        currentReason);

                    currentReason =
                        "Повторная проверка изменений, обнаруженных во время " +
                        "предыдущей синхронизации.";
                }
                while (_librarySyncPending &&
                       !_librarySyncShuttingDown);
            }
            finally
            {
                _librarySyncRunning = false;
            }
        }


        private async Task RunSingleLibrarySynchronizationAsync(
            string reason)
        {
            if (_librarySynchronizer == null ||
                _librarySyncShuttingDown)
            {
                return;
            }

            EnsureLibraryFileWatcherIsRunning();

            using var cancellationSource =
                new CancellationTokenSource();

            _syncCancellation =
                cancellationSource;

            try
            {
                SyncStateBadge.Text = "Проверка";
                SyncStateBadge.Foreground =
                    new SolidColorBrush(
                        Color.FromRgb(240, 190, 130));

                SyncStatusText.Text = reason;

                SyncErrorText.Text = string.Empty;
                SyncErrorScrollViewer.Visibility = Visibility.Collapsed;

                SyncResultPanel.Visibility = Visibility.Collapsed;

                SyncProgressBar.Visibility = Visibility.Visible;
                SyncProgressBar.Value = 0;

                SyncProgressText.Visibility = Visibility.Visible;
                SyncProgressText.Text = "Подготовка";

                // Во время синхронизации строка текущего файла всегда
                // занимает фиксированное место, даже между этапами сканирования.
                SyncCurrentFileText.Visibility = Visibility.Visible;
                SyncCurrentFileText.Text = string.Empty;

                SyncNowButton.IsEnabled = false;

                _latestSynchronizationProgress.Clear();

                _syncProgressRefreshTimer ??=
                    new DispatcherTimer(DispatcherPriority.Background)
                    {
                        Interval = TimeSpan.FromMilliseconds(100)
                    };

                _syncProgressRefreshTimer.Tick -=
                    SyncProgressRefreshTimer_Tick;
                _syncProgressRefreshTimer.Tick +=
                    SyncProgressRefreshTimer_Tick;
                _syncProgressRefreshTimer.Start();

                IProgress<LibrarySynchronizationProgress> progress =
                    _latestSynchronizationProgress;

                LibrarySynchronizationResult result;

                try
                {
                    result =
                        await _librarySynchronizer.SynchronizeAsync(
                            _librarySourceDirectory,
                            recursive: true,
                            cancellationToken: cancellationSource.Token,
                            progress: progress);
                }
                catch (Exception exception)
                {
                    result =
                        LibrarySynchronizationResult.Failure(
                            exception.Message);
                }

                _syncProgressRefreshTimer?.Stop();

                if (_latestSynchronizationProgress.TryTakeLatest(
                    out LibrarySynchronizationProgress? finalProgress) &&
                    finalProgress != null)
                {
                    UpdateLibrarySynchronizationProgress(finalProgress);
                    VinylMotionDiagnostics.RecordSyncProgressUiUpdate();
                }

                _latestSynchronizationProgress.Clear();

                if (_librarySyncShuttingDown)
                    return;

                SyncNowButton.IsEnabled = true;

                SyncProgressBar.Visibility = Visibility.Collapsed;
                SyncCurrentFileText.Visibility = Visibility.Collapsed;

                if (result.WasCancelled)
                {
                    SyncStateBadge.Text = "Отменено";
                    SyncStateBadge.Foreground =
                        new SolidColorBrush(
                            Color.FromRgb(240, 190, 130));

                    SyncStatusText.Text =
                        "Проверка отменена. Рабочая библиотека не изменена.";

                    SyncProgressText.Visibility = Visibility.Collapsed;
                    return;
                }

                if (!result.Succeeded)
                {
                    SyncStateBadge.Text = "Ошибка";
                    SyncStateBadge.Foreground =
                        new SolidColorBrush(
                            Color.FromRgb(240, 166, 166));

                    SyncStatusText.Text =
                        "Синхронизация не выполнена. База осталась без изменений.";

                    SyncErrorText.Text =
                        result.ErrorMessage ??
                        "Причина ошибки не указана.";

                    SyncErrorScrollViewer.Visibility = Visibility.Visible;
                    SyncProgressText.Visibility = Visibility.Collapsed;

                    return;
                }

                SyncStateBadge.Text =
                    result.HasChanges
                        ? "Обновлено"
                        : "Актуальна";

                SyncStateBadge.Foreground =
                    new SolidColorBrush(
                        Color.FromRgb(141, 201, 168));

                SyncStatusText.Text =
                    result.HasChanges
                        ? "Музыкальная библиотека обновлена"
                        : "Медиатека актуальна";

                SyncLastSuccessText.Text =
                    "Последняя успешная проверка: " +
                    result.CompletedUtc
                        .ToLocalTime()
                        .ToString("dd.MM.yyyy HH:mm");

                SyncProgressText.Visibility = Visibility.Collapsed;

                SyncAddedText.Text =
                    result.AddedTrackCount.ToString();

                SyncUpdatedText.Text =
                    result.UpdatedTrackCount.ToString();

                SyncRemovedText.Text =
                    result.RemovedTrackCount.ToString();

                SyncUnchangedText.Text =
                    result.UnchangedTrackCount.ToString();

                SyncResultPanel.Visibility = Visibility.Visible;

                if (result.HasChanges)
                {
                    ShowLibrarySynchronizationToast(result);

                    // Если композиции только добавлялись, существующие файлы не
                    // менялись — их обложки в памяти остаются актуальными.
                    bool keepsCache =
                        result.UpdatedTrackCount == 0 &&
                        result.RemovedTrackCount == 0;

                    _pendingReloadKeepsArtworkCache = _pendingLibraryReload
                        ? _pendingReloadKeepsArtworkCache && keepsCache
                        : keepsCache;

                    _pendingLibraryReload = true;
                    ScheduleLibraryReload();
                }
            }
            finally
            {
                _syncProgressRefreshTimer?.Stop();
                _latestSynchronizationProgress.Clear();

                if (ReferenceEquals(
                    _syncCancellation,
                    cancellationSource))
                {
                    _syncCancellation = null;
                }
            }
        }


        private void SyncProgressRefreshTimer_Tick(
            object? sender,
            EventArgs e)
        {
            if (_librarySyncShuttingDown ||
                !_latestSynchronizationProgress.TryTakeLatest(
                    out LibrarySynchronizationProgress? progress) ||
                progress == null)
            {
                return;
            }

            UpdateLibrarySynchronizationProgress(progress);
            VinylMotionDiagnostics.RecordSyncProgressUiUpdate();
        }


        private void UpdateLibrarySynchronizationProgress(
            LibrarySynchronizationProgress progress)
        {
            if (_librarySyncShuttingDown)
                return;

            SyncStatusText.Text =
                progress.Stage;

            if (progress.TotalFiles > 0)
            {
                SyncProgressBar.Visibility = Visibility.Visible;
                SyncProgressBar.Value =
                    progress.Percentage;

                SyncProgressText.Visibility = Visibility.Visible;
                SyncProgressText.Text =
                    progress.CompletedFiles.ToString() +
                    " из " +
                    progress.TotalFiles.ToString() +
                    " файлов (" +
                    Math.Round(progress.Percentage).ToString() +
                    "%)";
            }
            else
            {
                // Не схлопываем строку индикатора на этапах без счётчика:
                // высота окна остаётся неизменной на протяжении синхронизации.
                SyncProgressBar.Visibility = Visibility.Hidden;
                SyncProgressText.Visibility = Visibility.Visible;
                SyncProgressText.Text = progress.Stage;
            }

            if (!string.IsNullOrWhiteSpace(progress.CurrentFilePath))
            {
                SyncCurrentFileText.Text =
                    Path.GetFileName(progress.CurrentFilePath);

                SyncCurrentFileText.ToolTip =
                    progress.CurrentFilePath;

                SyncCurrentFileText.Visibility =
                    Visibility.Visible;
            }
            else
            {
                // Оставляем фиксированную двухстрочную область на месте,
                // чтобы окно не меняло высоту между файлами и этапами.
                SyncCurrentFileText.Text = string.Empty;
                SyncCurrentFileText.Visibility =
                    Visibility.Visible;
            }
        }


        private void SyncNowButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            _ = RunLibrarySynchronizationAsync(
                "Ручная проверка музыкальной папки.");
        }


        // ------------------------------------------------------------
        // АВТОМАТИЧЕСКОЕ НАБЛЮДЕНИЕ ЗА ПАПКОЙ
        // ------------------------------------------------------------

        private void LibraryFileWatcher_ChangeDetected(
            object? sender,
            LibraryFileSystemChangeEventArgs e)
        {
            if (_librarySyncShuttingDown)
                return;

            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    if (_librarySyncShuttingDown)
                        return;

                    if (_librarySyncRunning)
                    {
                        _librarySyncPending = true;

                        SyncStatusText.Text =
                            "Обнаружены новые изменения. После текущей " +
                            "проверки будет выполнена ещё одна полная сверка.";

                        return;
                    }

                    _ = RunLibrarySynchronizationAsync(
                        e.Reason);
                }));
        }


        // ------------------------------------------------------------
        // КОРОТКОЕ УВЕДОМЛЕНИЕ ОБ УСПЕШНОМ ОБНОВЛЕНИИ
        // ------------------------------------------------------------

        private void ShowLibrarySynchronizationToast(
            LibrarySynchronizationResult result)
        {
            string message =
                "Медиатека обновлена";

            var details = new System.Collections.Generic.List<string>();

            if (result.AddedTrackCount > 0)
                details.Add("+" + result.AddedTrackCount + " добавлено");

            if (result.UpdatedTrackCount > 0)
                details.Add(result.UpdatedTrackCount + " обновлено");

            if (result.RemovedTrackCount > 0)
                details.Add(result.RemovedTrackCount + " удалено");

            if (details.Count > 0)
                message += " · " + string.Join(" · ", details);

            SyncToastText.Text = message;

            int animationVersion =
                ++_syncToastAnimationVersion;

            _syncToastTimer ??=
                new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(3)
                };

            _syncToastTimer.Tick -=
                SyncToastTimer_Tick;

            _syncToastTimer.Tick +=
                SyncToastTimer_Tick;

            _syncToastTimer.Stop();

            SyncToastPanel.BeginAnimation(
                UIElement.OpacityProperty,
                null);

            SyncToastPanel.Visibility =
                Visibility.Visible;

            var fadeIn = new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(190),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            fadeIn.Completed += (_, _) =>
            {
                if (animationVersion == _syncToastAnimationVersion)
                    SyncToastPanel.Opacity = 1.0;
            };

            SyncToastPanel.BeginAnimation(
                UIElement.OpacityProperty,
                fadeIn);

            _syncToastTimer.Start();
        }


        private void SyncToastTimer_Tick(
            object? sender,
            EventArgs e)
        {
            _syncToastTimer?.Stop();

            int animationVersion =
                _syncToastAnimationVersion;

            var fadeOut = new DoubleAnimation
            {
                From = SyncToastPanel.Opacity,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(240),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
                }
            };

            fadeOut.Completed += (_, _) =>
            {
                if (animationVersion == _syncToastAnimationVersion)
                {
                    SyncToastPanel.Visibility =
                        Visibility.Collapsed;
                }
            };

            SyncToastPanel.BeginAnimation(
                UIElement.OpacityProperty,
                fadeOut);
        }


        // ------------------------------------------------------------
        // ОТЛОЖЕННОЕ ОБНОВЛЕНИЕ ИНТЕРФЕЙСА ПОСЛЕ СИНХРОНИЗАЦИИ
        // ------------------------------------------------------------

        private void ScheduleLibraryReload()
        {
            _libraryReloadTimer ??=
                new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(500)
                };

            _libraryReloadTimer.Tick -=
                LibraryReloadTimer_Tick;

            _libraryReloadTimer.Tick +=
                LibraryReloadTimer_Tick;

            if (!_libraryReloadTimer.IsEnabled)
                _libraryReloadTimer.Start();
        }


        private void LibraryReloadTimer_Tick(
            object? sender,
            EventArgs e)
        {
            if (!_pendingLibraryReload ||
                _librarySyncShuttingDown)
            {
                _libraryReloadTimer?.Stop();
                return;
            }

            // Не обновляем ObservableCollection во время анимаций,
            // поиска, прокрутки, переключения режимов или открытого винила.
            if (_isVinylOpen ||
                _isVinylAnimating ||
                _isSwitchingList ||
                _isSearchMode ||
                _isAlbumTracksMode ||
                _searchBarPinned ||
                _searchUpdateWorkerRunning ||
                _isBrakingForListSwitch ||
                _renderingScrollActive ||
                Math.Abs(_scrollVelocity) > 0.1 ||
                _isSnapping ||
                _isWaitingToSwitchAfterScroll ||
                _hasArtistReturnContext ||
                _transitionCarryOverList)
            {
                return;
            }

            _libraryReloadTimer?.Stop();
            _pendingLibraryReload = false;

            bool keepArtworkCache = _pendingReloadKeepsArtworkCache;
            _pendingReloadKeepsArtworkCache = false;

            try
            {
                // Сохраняем текущую позицию и после обновления возвращаемся
                // к ней, ограничивая значение новым размером списка.
                SaveCurrentListPosition();

                double previousOffset =
                    GetCurrentStoredOffset();

                bool showAlbums =
                    _isAlbumsMode;

                // При обновлении/удалении файлов обложки могли измениться —
                // сбрасываем кеш, как раньше. При чистом добавлении сохраняем.
                if (!keepArtworkCache)
                    ClearVisibleArtworkMemoryCache();

                LoadRealLibraryData();
                BuildAlbumTrackCatalog();

                TrackList.ItemsSource =
                    showAlbums
                        ? _albums
                        : _tracks;

                if (keepArtworkCache)
                    ReattachVisibleArtworkToCurrentItems();

                ArcTrackPanel? refreshedPanel =
                    FindVisualChild<ArcTrackPanel>(TrackList);

                if (refreshedPanel != null)
                {
                    double restoredOffset =
                        ClampListOffset(
                            previousOffset,
                            GetCurrentActiveItemCount(),
                            refreshedPanel);

                    refreshedPanel.VerticalOffset =
                        restoredOffset;

                    StoreCurrentListOffset(
                        restoredOffset);
                }

                RequestVisibleArtworkRefresh();
            }
            catch (Exception exception)
            {
                MessageBox.Show(
                    this,
                    "База синхронизирована, но интерфейс не удалось " +
                    "обновить автоматически. Новые данные будут " +
                    "загружены при следующем открытии плеера.\n\n" +
                    exception.Message,
                    "Обновление библиотеки",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }


        // ------------------------------------------------------------
        // ПОКАЗ ИКОНКИ ПАПКИ В ВЕРТИКАЛЬНОМ МЕНЮ
        // ------------------------------------------------------------

        private void ShowSyncIconButton()
        {
            if (_syncIconVisible)
                return;

            _syncIconVisible = true;
            int animationVersion =
                ++_syncIconAnimationVersion;

            SyncIconButton.Visibility =
                Visibility.Visible;

            SyncIconButton.IsHitTestVisible = true;

            // Та же анимация, что у кнопок информации и меню.
            AnimateTopIconIn(
                SyncIconButton,
                SyncIconScaleTransform,
                () =>
                {
                    if (animationVersion == _syncIconAnimationVersion &&
                        _syncIconVisible)
                    {
                        SyncIconButton.Opacity = 1.0;
                    }
                });
        }


        private void HideSyncIconButton(
            Action? completed = null)
        {
            if (_syncPopupVisible)
            {
                completed?.Invoke();
                return;
            }

            if (!_syncIconVisible &&
                SyncIconButton.Visibility == Visibility.Collapsed)
            {
                completed?.Invoke();
                return;
            }

            _syncIconVisible = false;
            int animationVersion =
                ++_syncIconAnimationVersion;

            AnimateTopIconOut(
                SyncIconButton,
                SyncIconScaleTransform,
                () =>
                {
                    if (animationVersion == _syncIconAnimationVersion &&
                        !_syncIconVisible)
                    {
                        SyncIconButton.Visibility =
                            Visibility.Collapsed;

                        SyncIconButton.IsHitTestVisible = false;
                        completed?.Invoke();
                    }
                });
        }


        // ------------------------------------------------------------
        // ОТКРЫТИЕ ОКНА СИНХРОНИЗАЦИИ ПРИ НАВЕДЕНИИ НА ПАПКУ
        // ------------------------------------------------------------

        private void SyncIconButton_MouseEnter(
            object sender,
            System.Windows.Input.MouseEventArgs e)
        {
            ShowSyncPopup();
        }


        private void SyncIconButton_MouseLeave(
            object sender,
            System.Windows.Input.MouseEventArgs e)
        {
            ScheduleSyncPopupClose();
        }


        private void SyncPopupPanel_MouseEnter(
            object sender,
            System.Windows.Input.MouseEventArgs e)
        {
            ShowSyncPopup();
        }


        private void SyncPopupPanel_MouseLeave(
            object sender,
            System.Windows.Input.MouseEventArgs e)
        {
            ScheduleSyncPopupClose();
        }


        private void ShowSyncPopup()
        {
            if (_librarySyncShuttingDown)
                return;

            KeepWindowMenuSubmenuOpen();
            _syncPopupCloseTimer?.Stop();

            if (!_syncIconVisible)
                ShowSyncIconButton();

            if (_syncPopupVisible && SyncPopup.IsOpen)
                return;

            _syncPopupVisible = true;
            int animationVersion =
                ++_syncPopupAnimationVersion;

            SyncPopup.IsOpen = true;

            AnimateTopIconIn(
                SyncPopupPanel,
                SyncPopupScaleTransform,
                () =>
                {
                    if (animationVersion == _syncPopupAnimationVersion &&
                        _syncPopupVisible)
                    {
                        SyncPopupPanel.Opacity = 1.0;
                    }
                });
        }


        private static void AnimateSyncPopupOut(
            FrameworkElement element,
            ScaleTransform scale,
            Action? completed = null)
        {
            // Сохраняем прежнюю анимацию самого окна синхронизации:
            // её скорость и характер пользователь уже одобрил.
            var fade = new DoubleAnimation
            {
                From = element.Opacity,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
                }
            };

            var scaleX = new DoubleAnimation
            {
                From = scale.ScaleX,
                To = 0.94,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
                }
            };

            var scaleY = new DoubleAnimation
            {
                From = scale.ScaleY,
                To = 0.94,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
                }
            };

            if (completed != null)
                scaleY.Completed += (_, _) => completed();

            element.BeginAnimation(UIElement.OpacityProperty, fade);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
        }


        private void HideSyncPopup()
        {
            if (!_syncPopupVisible ||
                _librarySyncShuttingDown)
            {
                return;
            }

            _syncPopupVisible = false;
            int animationVersion =
                ++_syncPopupAnimationVersion;

            AnimateSyncPopupOut(
                SyncPopupPanel,
                SyncPopupScaleTransform,
                () =>
                {
                    if (animationVersion == _syncPopupAnimationVersion &&
                        !_syncPopupVisible)
                    {
                        SyncPopup.IsOpen = false;

                        Point pointerPosition =
                            Mouse.GetPosition(this);

                        if (IsPointerOverWindowMenuBranch(pointerPosition))
                            return;

                        if (IsPointerInsideWindowMenuRevealZone(pointerPosition))
                            HideWindowMenuSubmenu();
                        else
                            HideWindowMenuCompletely();
                    }
                });
        }


        private void ScheduleSyncPopupClose()
        {
            if (_librarySyncShuttingDown)
                return;

            _syncPopupCloseTimer ??=
                new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(80)
                };

            _syncPopupCloseTimer.Tick -=
                SyncPopupCloseTimer_Tick;

            _syncPopupCloseTimer.Tick +=
                SyncPopupCloseTimer_Tick;

            _syncPopupCloseTimer.Stop();
            _syncPopupCloseTimer.Start();
        }


        private void SyncPopupCloseTimer_Tick(
            object? sender,
            EventArgs e)
        {
            _syncPopupCloseTimer?.Stop();

            if (SyncIconButton.IsMouseOver ||
                SyncPopupPanel.IsMouseOver)
            {
                return;
            }

            HideSyncPopup();
        }
    }
}
