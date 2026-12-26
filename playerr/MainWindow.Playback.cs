using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using playerr.Audio;
using playerr.Library;

namespace playerr
{
    public partial class MainWindow
    {
        private readonly AudioPlaybackService _audioPlaybackService = new();
        private readonly List<Guid> _playbackQueue = new();

        private DispatcherTimer? _playbackMonitorTimer;
        private int _playbackQueueIndex = -1;
        private int _playbackRequestVersion;
        private bool _playbackEndTransitionPending;
        private bool _isUpdatingVolumeSlider;
        private bool _isVolumeSliderDragging;
        private bool _isSeekingPlaybackTimeline;
        private bool _isPlaybackTimelineHovered;
        private bool _isPlaybackTimelineVisible;
        private bool _isVolumePanelVisible;
        private int _volumePanelAnimationVersion;
        private int _playbackTimelineAnimationVersion;

        private DispatcherTimer? _volumeSmoothingTimer;
        private double _displayedVolume = 1.0;
        private double _volumeSmoothingStartValue = 1.0;
        private double _volumeSmoothingTargetValue = 1.0;
        private DateTime _volumeSmoothingStartTime;

        private string? _currentPlaybackArtistId;
        private string _currentPlaybackArtistName = string.Empty;
        private string? _currentArtworkContentHash;
        private bool _currentArtworkIsThumbnail;
        private string _currentPlaybackArtistCreditsSignature = string.Empty;
        private string _currentPlaybackArtistDisplayText = string.Empty;
        private bool _artistNavigationPending;
        private int _artworkRequestVersion;

        private const double VolumeRevealZoneWidth = 260.0;
        private const double VolumeRevealZoneHeight = 84.0;
        private const double VolumeRevealRightMargin = 24.0;
        private const double VolumeRevealBottomMargin = 26.0;
        private const double VolumeSmoothingDurationMilliseconds = 75.0;
        private const double PlaybackTimelineRevealDistance = 22.0;
        private const double PlaybackTimelineAnimationMilliseconds = 220.0;
        private const double PreviousTrackRestartThresholdSeconds = 2.0;
        private const double PausedCoverScale = 0.975;


        // ------------------------------------------------------------
        // ИНИЦИАЛИЗАЦИЯ И ЗАВЕРШЕНИЕ
        // ------------------------------------------------------------

        private void InitializePlayback()
        {
            _playbackMonitorTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };

            _playbackMonitorTimer.Tick += PlaybackMonitorTimer_Tick;

            _volumeSmoothingTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _volumeSmoothingTimer.Tick += VolumeSmoothingTimer_Tick;

            double savedVolume = LoadSavedVolume();

            _audioPlaybackService.SetVolume((float)savedVolume);

            _displayedVolume = savedVolume;
            _volumeSmoothingStartValue = savedVolume;
            _volumeSmoothingTargetValue = savedVolume;

            _isUpdatingVolumeSlider = true;
            VolumeSlider.Value = savedVolume;
            _isUpdatingVolumeSlider = false;

            UpdatePlaybackTimeline();
            InitializeVisibleArtworkPreloading();
        }


        private static string GetVolumeSettingsPath()
        {
            string localAppData =
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData);

            if (string.IsNullOrWhiteSpace(localAppData))
                throw new InvalidOperationException(
                    "Не удалось определить папку пользовательских настроек.");

            return Path.Combine(
                localAppData,
                "playerr",
                "playback-volume.txt");
        }


        private static double LoadSavedVolume()
        {
            try
            {
                string path = GetVolumeSettingsPath();
                if (!File.Exists(path))
                    return 1.0;

                string savedValue = File.ReadAllText(path);

                if (double.TryParse(
                        savedValue,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out double volume) &&
                    double.IsFinite(volume))
                {
                    return Math.Clamp(volume, 0.0, 1.0);
                }
            }
            catch
            {
                // Недоступная настройка не должна препятствовать запуску плеера.
            }

            return 1.0;
        }


        private void SaveVolumeSetting()
        {
            try
            {
                double volume = VolumeSlider != null
                    ? VolumeSlider.Value
                    : _displayedVolume;

                volume = Math.Clamp(volume, 0.0, 1.0);

                string path = GetVolumeSettingsPath();
                string? directory = Path.GetDirectoryName(path);
                if (string.IsNullOrWhiteSpace(directory))
                    return;

                Directory.CreateDirectory(directory);
                File.WriteAllText(
                    path,
                    volume.ToString("R", CultureInfo.InvariantCulture));
            }
            catch
            {
                // Ошибка записи настройки громкости не должна мешать закрытию.
            }
        }


        private void DisposePlayback()
        {
            SaveVolumeSetting();
            StopVisibleArtworkPreloading();

            _playbackMonitorTimer?.Stop();
            _volumeSmoothingTimer?.Stop();

            // Результаты незавершённых запросов не должны менять
            // состояние окна после его закрытия.
            _playbackRequestVersion++;
            _artworkRequestVersion++;

            _ = _audioPlaybackService.DisposeAsync();
        }


        // ------------------------------------------------------------
        // ГРАНИЦА СКРЫТОЙ ПОЛОСЫ УПРАВЛЕНИЯ
        // ------------------------------------------------------------

        private double GetPlaybackZoneTop()
        {
            if (CoverAndArtistPanel == null ||
                ActualHeight <= 0 ||
                CoverAndArtistPanel.ActualHeight <= 0)
            {
                return ActualHeight;
            }

            try
            {
                Point bottomPoint =
                    CoverAndArtistPanel
                        .TransformToAncestor(this)
                        .Transform(
                            new Point(
                                0,
                                CoverAndArtistPanel.ActualHeight));

                return Math.Clamp(
                    bottomPoint.Y,
                    0,
                    ActualHeight);
            }
            catch (InvalidOperationException)
            {
                // Пока визуальное дерево не готово, не перехватываем клики.
                return ActualHeight;
            }
        }


        private async void MainRootGrid_PreviewMouseLeftButtonDown(
            object sender,
            MouseButtonEventArgs e)
        {
            if (e.Handled ||
                ActualWidth <= 0 ||
                ActualHeight <= 0)
            {
                return;
            }

            DependencyObject? source =
                e.OriginalSource as DependencyObject;

            // Открытая пластинка и её список остаются выше скрытых зон:
            // там по-прежнему можно выбирать композиции и прокручивать список.
            if (IsDescendantOf(source, VinylPanel) ||
                IsDescendantOf(source, VolumeGlassPanel) ||
                IsDescendantOf(source, VinylMotionSpeedPanel) ||
                IsDescendantOf(source, PlaybackTimelineHitArea))
            {
                return;
            }

            Point position = e.GetPosition(this);

            // Всё, что находится выше нижней границы обложки и имени
            // исполнителя, остаётся зоной появления винила и фоном.
            if (position.Y < GetPlaybackZoneTop())
                return;

            // Нижняя полоса целиком принадлежит управлению музыкой.
            // Это также не позволяет фоновому клику начать перетаскивание окна.
            e.Handled = true;

            double zoneWidth = ActualWidth / 3.0;

            if (position.X < zoneWidth)
            {
                await HandlePreviousZoneAsync();
            }
            else if (position.X < zoneWidth * 2.0)
            {
                await TogglePlaybackPauseAsync();
            }
            else
            {
                await HandleNextZoneAsync();
            }
        }


        private static bool IsDescendantOf(
            DependencyObject? element,
            DependencyObject ancestor)
        {
            DependencyObject? current = element;

            while (current != null)
            {
                if (ReferenceEquals(current, ancestor))
                    return true;

                DependencyObject? parent = null;

                if (current is Visual ||
                    current is System.Windows.Media.Media3D.Visual3D)
                {
                    parent = VisualTreeHelper.GetParent(current);
                }

                parent ??= LogicalTreeHelper.GetParent(current);
                current = parent;
            }

            return false;
        }


        // ------------------------------------------------------------
        // ЗАПУСК КОМПОЗИЦИИ И ПОСТРОЕНИЕ ТЕКУЩЕЙ ОЧЕРЕДИ
        // ------------------------------------------------------------

        private async Task StartPlaybackFromClickedItemAsync(
            LibraryItem item)
        {
            if (!item.TrackId.HasValue)
                return;

            Guid trackId = item.TrackId.Value;

            // Повторный выбор уже воспроизводимой композиции
            // управляет паузой, а не запускает её с начала.
            if (!_playbackEndTransitionPending &&
                _audioPlaybackService.HasCurrentTrack &&
                _audioPlaybackService.State !=
                    NAudio.Wave.PlaybackState.Stopped &&
                _playbackQueueIndex >= 0 &&
                _playbackQueueIndex < _playbackQueue.Count &&
                _playbackQueue[_playbackQueueIndex] == trackId)
            {
                await TogglePlaybackPauseAsync();
                return;
            }

            List<Guid> queue =
                GetPlaybackItemsForCurrentContext()
                    .Where(candidate =>
                        candidate.IsActive &&
                        !candidate.IsAlbumEntry &&
                        candidate.TrackId.HasValue)
                    .Select(candidate => candidate.TrackId!.Value)
                    .ToList();

            int selectedIndex = queue.IndexOf(trackId);

            if (selectedIndex < 0)
            {
                queue.Add(trackId);
                selectedIndex = queue.Count - 1;
            }

            _playbackQueue.Clear();
            _playbackQueue.AddRange(queue);

            await PlayQueueItemAsync(
                selectedIndex,
                showError: true);
        }


        private IEnumerable<LibraryItem> GetPlaybackItemsForCurrentContext()
        {
            if (_isSearchMode)
            {
                return _searchShowsAlbums
                    ? Array.Empty<LibraryItem>()
                    : _searchTrackResults;
            }

            if (_isAlbumTracksMode)
                return _currentAlbumTracks;

            if (_isAlbumsMode)
                return Array.Empty<LibraryItem>();

            return _tracks;
        }


        private async Task<bool> PlayQueueItemAsync(
            int queueIndex,
            bool showError)
        {
            if (queueIndex < 0 ||
                queueIndex >= _playbackQueue.Count)
            {
                return false;
            }

            Guid trackId = _playbackQueue[queueIndex];
            int previousQueueIndex = _playbackQueueIndex;
            int requestVersion = ++_playbackRequestVersion;

            bool artworkPreviewApplied = false;
            int artworkPreviewRequestVersion = 0;
            ImageSource? previousArtworkSource = null;
            Visibility previousArtworkVisibility = Visibility.Collapsed;
            double previousArtworkOpacity = 1.0;
            Visibility previousPlaceholderVisibility = Visibility.Visible;
            string? previousArtworkContentHash = null;
            bool previousArtworkIsThumbnail = false;

            // Выбираемый трек уже находится в открытом списке.
            // Берём заранее загруженную картинку прямо в момент нажатия,
            // до обращения к базе и до начала ухода пластинки.
            if (TryGetVisibleTrackArtwork(
                trackId,
                out TrackArtworkLoadResult cachedArtwork))
            {
                bool artworkIsAlreadyDisplayed =
                    cachedArtwork.IsSameAsCurrent ||
                    (cachedArtwork.HasEmbeddedArtwork &&
                     !string.IsNullOrWhiteSpace(cachedArtwork.ContentHash) &&
                     string.Equals(
                         cachedArtwork.ContentHash,
                         _currentArtworkContentHash,
                         StringComparison.OrdinalIgnoreCase));

                // Даже без миниатюрного предпросмотра отменяем незавершённую
                // загрузку обложки предыдущего трека.
                if (!artworkIsAlreadyDisplayed)
                {
                    artworkPreviewRequestVersion =
                        ++_artworkRequestVersion;

                    // Главная обложка не должна показывать уменьшенную миниатюру
                    // из списка. Предпросмотр разрешён только в полном разрешении.
                    if (!cachedArtwork.IsThumbnail)
                    {
                        previousArtworkSource = AlbumCoverImage.Source;
                        previousArtworkVisibility = AlbumCoverImage.Visibility;
                        previousArtworkOpacity = AlbumCoverImage.Opacity;
                        previousPlaceholderVisibility =
                            AlbumCoverPlaceholder.Visibility;
                        previousArtworkContentHash = _currentArtworkContentHash;
                        previousArtworkIsThumbnail = _currentArtworkIsThumbnail;

                        PresentTrackArtworkWhenSafe(
                            cachedArtwork,
                            artworkPreviewRequestVersion);

                        artworkPreviewApplied = true;
                    }
                }
            }

            _playbackQueueIndex = queueIndex;
            _playbackEndTransitionPending = true;

            try
            {
                string databasePath =
                    LibraryDatabase.GetDefaultDatabasePath();

                TrackRecord? track = await Task.Run(() =>
                {
                    var database = new LibraryDatabase(databasePath);
                    var repository = new TrackRepository(database);

                    return repository.GetTrackById(trackId);
                });

                if (requestVersion != _playbackRequestVersion)
                    return false;

                if (track == null)
                {
                    throw new InvalidDataException(
                        "Композиция отсутствует в музыкальной библиотеке.");
                }

                if (!track.IsAvailable ||
                    string.IsNullOrWhiteSpace(track.FilePath) ||
                    !File.Exists(track.FilePath))
                {
                    throw new FileNotFoundException(
                        "Файл композиции сейчас недоступен.",
                        track.FilePath);
                }

                await _audioPlaybackService.PlayAsync(track.FilePath);

                if (requestVersion != _playbackRequestVersion)
                    return false;

                UpdateNowPlayingDisplay(track, requestVersion);

                _playbackEndTransitionPending = false;
                _playbackMonitorTimer?.Start();
                UpdatePlaybackTimeline();

                return true;
            }
            catch (Exception exception)
            {
                if (requestVersion == _playbackRequestVersion)
                {
                    // Если запуск композиции не удался, возвращаем прежнюю
                    // главную обложку. Успешный запуск оставляет preview на месте.
                    if (artworkPreviewApplied &&
                        artworkPreviewRequestVersion == _artworkRequestVersion)
                    {
                        AlbumCoverImage.BeginAnimation(
                            UIElement.OpacityProperty,
                            null);

                        AlbumCoverImage.Source = previousArtworkSource;
                        AlbumCoverImage.Visibility = previousArtworkVisibility;
                        AlbumCoverImage.Opacity = previousArtworkOpacity;
                        AlbumCoverPlaceholder.Visibility =
                            previousPlaceholderVisibility;
                        _currentArtworkContentHash = previousArtworkContentHash;
                        _currentArtworkIsThumbnail = previousArtworkIsThumbnail;
                    }

                    _playbackEndTransitionPending = false;

                    if (_audioPlaybackService.HasCurrentTrack)
                    {
                        // Ошибка загрузки следующего файла не должна
                        // лишать уже звучащую композицию контроля.
                        _playbackQueueIndex = previousQueueIndex;
                        _playbackMonitorTimer?.Start();
                    }
                    else
                    {
                        _playbackMonitorTimer?.Stop();
                    }

                    if (showError)
                    {
                        MessageBox.Show(
                            this,
                            "Не удалось воспроизвести композицию.\n\n" +
                            exception.Message,
                            "Ошибка воспроизведения",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                    }
                }

                return false;
            }
        }


        // ------------------------------------------------------------
        // ТЕКУЩАЯ КОМПОЗИЦИЯ НА ГЛАВНОЙ СТРАНИЦЕ
        // ------------------------------------------------------------

        private void UpdateNowPlayingDisplay(
            TrackRecord track,
            int requestVersion)
        {
            LibraryItem? item = _tracks.FirstOrDefault(candidate =>
                candidate.TrackId == track.TrackId);

            string title =
                !string.IsNullOrWhiteSpace(item?.Title)
                    ? item.Title
                    : track.Title;

            string artistName =
                !string.IsNullOrWhiteSpace(item?.Subtitle)
                    ? item.Subtitle
                    : string.Join(
                        ", ",
                        track.ArtistNames.Where(
                            name => !string.IsNullOrWhiteSpace(name)));

            if (string.IsNullOrWhiteSpace(title))
                title = "Unknown track";

            if (string.IsNullOrWhiteSpace(artistName))
                artistName = "Unknown artist";

            SetNowPlayingText(
                CurrentTrackTitleText,
                title);

            SetNowPlayingArtistText(
                CurrentTrackArtistText,
                artistName,
                item?.ArtistCredits ?? Array.Empty<ArtistCredit>());

            string? artistId =
                item?.ArtistId ??
                item?.ArtistIds.FirstOrDefault();

            _currentPlaybackArtistId =
                string.IsNullOrWhiteSpace(artistId)
                    ? null
                    : artistId;

            _currentPlaybackArtistName = artistName;

            string? albumId =
                item?.AlbumIds.FirstOrDefault() ??
                item?.AlbumId;

            _coverAlbumId =
                string.IsNullOrWhiteSpace(albumId)
                    ? string.Empty
                    : albumId;

            if (!_isSearchMode)
                CenterButtonText.Text = GetCenterButtonLabel();

            // Обложка текущего трека берётся из кеша видимых строк,
            // а если её там нет — загружается обычным фоновым способом.
            int artworkRequestVersion =
                ++_artworkRequestVersion;

            _ = UpdateCurrentTrackArtworkAsync(
                track.FilePath,
                track.TrackId,
                artworkRequestVersion);
        }


        private async void OpenArtistFromCredit(ArtistCredit credit)
        {
            ArtistNavigationDiagnostics.MarkUi(
                "OpenArtistFromCredit: начало",
                $"artist={credit.Name}; artistId={credit.ArtistId}; " +
                GetArtistNavigationUiSnapshot());

            try
            {
                _closeTimer.Stop();

                if (!_isSwitchingList)
                    CancelPendingVinylClose();

                await OpenArtistAsync(
                    credit.ArtistId!,
                    credit.Name,
                    showAlbums: false);
            }
            catch (Exception exception)
            {
                ArtistNavigationDiagnostics.MarkUi(
                    "ИСКЛЮЧЕНИЕ при открытии артиста",
                    exception.ToString());

                MessageBox.Show(
                    this,
                    "Не удалось открыть список композиций исполнителя.\n\n" +
                    exception.Message,
                    "Переход к исполнителю",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                _artistNavigationPending = false;

                ArtistNavigationDiagnostics.Complete(
                    GetArtistNavigationUiSnapshot());
            }
        }


        private void SetNowPlayingArtistText(
            TextBlock textBlock,
            string fallbackText,
            IReadOnlyList<ArtistCredit> artistCredits)
        {
            string signature = string.Join(
                "\u001F",
                artistCredits.Select(credit =>
                    credit.Name + "\u001E" + (credit.ArtistId ?? string.Empty)));

            if (string.Equals(
                    fallbackText,
                    _currentPlaybackArtistDisplayText,
                    StringComparison.Ordinal) &&
                string.Equals(
                    signature,
                    _currentPlaybackArtistCreditsSignature,
                    StringComparison.Ordinal))
            {
                return;
            }

            textBlock.BeginAnimation(
                UIElement.OpacityProperty,
                null);

            textBlock.Inlines.Clear();

            if (artistCredits.Count == 0)
            {
                textBlock.Inlines.Add(new Run(fallbackText));
            }
            else
            {
                for (int i = 0; i < artistCredits.Count; i++)
                {
                    ArtistCredit credit = artistCredits[i];

                    if (i > 0)
                        textBlock.Inlines.Add(new Run(", "));

                    if (!Guid.TryParse(credit.ArtistId, out _))
                    {
                        textBlock.Inlines.Add(new Run(credit.Name));
                        continue;
                    }

                    var artistLink =
                        new Hyperlink(new Run(credit.Name))
                        {
                            Foreground = textBlock.Foreground,
                            TextDecorations = null
                        };

                    ArtistCredit capturedCredit = credit;

                    artistLink.Click += (sender, args) =>
                    {
                        args.Handled = true;

                        // Не меняем ItemsSource внутри текущего routed Click:
                        // переход запускается после завершения обработки ввода.
                        if (_artistNavigationPending)
                            return;

                        _artistNavigationPending = true;

                        BeginArtistNavigationDiagnostics(capturedCredit);

                        Dispatcher.BeginInvoke(
                            DispatcherPriority.Background,
                            new Action(() =>
                                OpenArtistFromCredit(capturedCredit)));
                    };

                    textBlock.Inlines.Add(artistLink);
                }
            }

            _currentPlaybackArtistCreditsSignature = signature;
            _currentPlaybackArtistDisplayText = fallbackText;

            textBlock.Opacity = 0;

            var fade = new DoubleAnimation(
                0,
                1,
                TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            textBlock.BeginAnimation(
                UIElement.OpacityProperty,
                fade,
                HandoffBehavior.SnapshotAndReplace);
        }


        private static void SetNowPlayingText(
            TextBlock textBlock,
            string value)
        {
            if (string.Equals(
                textBlock.Text,
                value,
                StringComparison.Ordinal))
            {
                return;
            }

            textBlock.BeginAnimation(
                UIElement.OpacityProperty,
                null);

            textBlock.Text = value;
            textBlock.Opacity = 0;

            var fade = new DoubleAnimation(
                0,
                1,
                TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            textBlock.BeginAnimation(
                UIElement.OpacityProperty,
                fade,
                HandoffBehavior.SnapshotAndReplace);
        }


        private void ShowArtworkPlaceholder()
        {
            _currentArtworkContentHash = null;
            _currentArtworkIsThumbnail = false;

            AlbumCoverImage.BeginAnimation(
                UIElement.OpacityProperty,
                null);

            AlbumCoverImage.Source = null;
            AlbumCoverImage.Visibility = Visibility.Collapsed;
            AlbumCoverImage.Opacity = 1;
            AlbumCoverPlaceholder.Visibility = Visibility.Visible;
        }


        private async Task<TrackArtworkLoadResult> LoadTrackArtworkAsync(
            string filePath,
            string? currentContentHash)
        {
            try
            {
                // Запасной путь для трека, которого пока нет в кеше видимых строк.
                return await Task.Run(() =>
                    TrackArtworkLoader.Load(
                        filePath,
                        currentContentHash));
            }
            catch
            {
                return new TrackArtworkLoadResult(
                    contentHash: null,
                    image: null,
                    isSameAsCurrent: false,
                    hasEmbeddedArtwork: false);
            }
        }


        private async Task UpdateCurrentTrackArtworkAsync(
            string filePath,
            Guid trackId,
            int requestVersion)
        {
            TrackArtworkLoadResult result;
            bool needsFullResolution = false;

            if (TryGetVisibleTrackArtwork(
                trackId,
                out TrackArtworkLoadResult cachedResult))
            {
                result = cachedResult;
                needsFullResolution = result.IsThumbnail;
            }
            else if (TryGetPendingVisibleTrackArtwork(
                trackId,
                out Task<TrackArtworkLoadResult> pendingTask))
            {
                try
                {
                    result = await pendingTask;
                    needsFullResolution = result.IsThumbnail;
                }
                catch
                {
                    result = new TrackArtworkLoadResult(
                        contentHash: null,
                        image: null,
                        isSameAsCurrent: false,
                        hasEmbeddedArtwork: false);
                }
            }
            else
            {
                result = await LoadTrackArtworkAsync(
                    filePath,
                    _currentArtworkContentHash);
            }

            // Если результат взят из кеша миниатюр списка, сначала
            // загружаем главную обложку в полном разрешении. Миниатюру
            // на большой обложке не показываем даже временно.
            bool currentCoverAlreadyHasFullResolution =
                !string.IsNullOrWhiteSpace(result.ContentHash) &&
                string.Equals(
                    result.ContentHash,
                    _currentArtworkContentHash,
                    StringComparison.OrdinalIgnoreCase) &&
                !_currentArtworkIsThumbnail;

            if (needsFullResolution &&
                !currentCoverAlreadyHasFullResolution)
            {
                TrackArtworkLoadResult fullResolutionResult =
                    await LoadTrackArtworkAsync(
                        filePath,
                        currentContentHash: null);

                // Показываем только результат полной загрузки.
                // Если она не удалась, ApplyTrackArtworkResult покажет
                // штатную заглушку, но низкокачественная миниатюра
                // не будет выведена на главную обложку.
                PresentTrackArtworkWhenSafe(
                    fullResolutionResult,
                    requestVersion,
                    allowSameContentHashReplacement: true);
                return;
            }

            PresentTrackArtworkWhenSafe(
                result,
                requestVersion);
        }


        private void PresentTrackArtworkWhenSafe(
            TrackArtworkLoadResult result,
            int requestVersion,
            bool allowSameContentHashReplacement = false)
        {
            // При быстром переключении старый запрос не имеет права
            // перезаписывать изображение уже запущенной композиции.
            if (requestVersion != _artworkRequestVersion)
                return;

            // Большая обложка главного экрана всегда использует полное
            // разрешение; миниатюры допустимы только внутри списка.
            if (result.IsThumbnail)
                return;

            bool hasSameContent =
                result.HasEmbeddedArtwork &&
                !string.IsNullOrWhiteSpace(result.ContentHash) &&
                string.Equals(
                    result.ContentHash,
                    _currentArtworkContentHash,
                    StringComparison.OrdinalIgnoreCase);

            // Одинаковую обложку не заменяем повторно. Единственное исключение —
            // повышение качества уже показанной миниатюры до полного разрешения.
            if (result.IsSameAsCurrent ||
                (hasSameContent &&
                 (!allowSameContentHashReplacement ||
                  !_currentArtworkIsThumbnail)))
            {
                return;
            }

            // При обновлении миниатюры тем же изображением не делаем fade:
            // это одна и та же обложка, поэтому визуального мигания быть не должно.
            bool animate = !hasSameContent &&
                           !_isVinylOpen &&
                           !_isVinylClosing &&
                           !_isVinylAnimating;

            ApplyTrackArtworkResult(
                result,
                requestVersion,
                animate);
        }


        private void ApplyTrackArtworkResult(
            TrackArtworkLoadResult result,
            int requestVersion,
            bool animate)
        {
            if (requestVersion != _artworkRequestVersion)
                return;

            if (!result.HasEmbeddedArtwork ||
                result.Image == null)
            {
                ShowArtworkPlaceholder();
                return;
            }

            _currentArtworkContentHash = result.ContentHash;
            _currentArtworkIsThumbnail = result.IsThumbnail;

            AlbumCoverImage.BeginAnimation(
                UIElement.OpacityProperty,
                null);

            AlbumCoverImage.Source = result.Image;
            AlbumCoverPlaceholder.Visibility = Visibility.Collapsed;
            AlbumCoverImage.Visibility = Visibility.Visible;

            if (!animate)
            {
                AlbumCoverImage.Opacity = 1;
                return;
            }

            AlbumCoverImage.Opacity = 0;

            var fade = new DoubleAnimation(
                0,
                1,
                TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            AlbumCoverImage.BeginAnimation(
                UIElement.OpacityProperty,
                fade,
                HandoffBehavior.SnapshotAndReplace);
        }


        // ------------------------------------------------------------
        // ТРИ СКРЫТЫЕ ЗОНЫ УПРАВЛЕНИЯ
        // ------------------------------------------------------------

        private async Task TogglePlaybackPauseAsync()
        {
            if (_playbackEndTransitionPending ||
                !_audioPlaybackService.HasCurrentTrack)
            {
                return;
            }

            bool wasPlaying =
                _audioPlaybackService.State ==
                NAudio.Wave.PlaybackState.Playing;

            if (wasPlaying)
            {
                await _audioPlaybackService.PauseAsync(
                    () => AnimateCoverPausedState(
                        true,
                        AudioPlaybackService.PauseFadeDurationMilliseconds));
            }
            else
            {
                await _audioPlaybackService.ResumeAsync(
                    () => AnimateCoverPausedState(
                        false,
                        AudioPlaybackService.ResumeFadeDurationMilliseconds));
            }

            UpdatePlaybackTimeline();
        }


        private async Task HandlePreviousZoneAsync()
        {
            if (_playbackEndTransitionPending ||
                !_audioPlaybackService.HasCurrentTrack)
            {
                return;
            }

            // После двух секунд левая зона возвращает текущую композицию
            // в начало. В первые две секунды она переключает назад.
            if (_audioPlaybackService.Position >
                TimeSpan.FromSeconds(
                    PreviousTrackRestartThresholdSeconds))
            {
                _audioPlaybackService.RestartCurrentTrack();
                return;
            }

            if (_playbackQueueIndex > 0)
            {
                await PlayQueueItemAsync(
                    _playbackQueueIndex - 1,
                    showError: true);
            }
            else
            {
                _audioPlaybackService.RestartCurrentTrack();
            }
        }


        private async Task HandleNextZoneAsync()
        {
            if (_playbackEndTransitionPending ||
                !_audioPlaybackService.HasCurrentTrack)
            {
                return;
            }

            await PlayQueueItemAsync(
                _playbackQueueIndex + 1,
                showError: true);
        }


        // ------------------------------------------------------------
        // АВТОМАТИЧЕСКИЙ ПЕРЕХОД ПО ОКОНЧАНИИ КОМПОЗИЦИИ
        // ------------------------------------------------------------

        private async void PlaybackMonitorTimer_Tick(
            object? sender,
            EventArgs e)
        {
            long diagnosticStart =
                VinylMotionDiagnostics.StartOperation();

            try
            {
                await PlaybackMonitorTimer_TickCoreAsync(sender, e);
            }
            finally
            {
                VinylMotionDiagnostics.RecordPlaybackMonitorTick(
                    diagnosticStart);
            }
        }


        private async Task PlaybackMonitorTimer_TickCoreAsync(
            object? sender,
            EventArgs e)
        {
            UpdatePlaybackTimeline();

            if (_playbackEndTransitionPending)
                return;

            if (!_audioPlaybackService.HasCurrentTrack)
            {
                _playbackMonitorTimer?.Stop();
                return;
            }

            if (_audioPlaybackService.State !=
                NAudio.Wave.PlaybackState.Stopped)
            {
                return;
            }

            TimeSpan duration = _audioPlaybackService.Duration;
            TimeSpan position = _audioPlaybackService.Position;

            if (duration <= TimeSpan.Zero ||
                position < duration - TimeSpan.FromMilliseconds(250))
            {
                return;
            }

            int nextQueueIndex = _playbackQueueIndex + 1;
            bool nextItemExists =
                nextQueueIndex >= 0 &&
                nextQueueIndex < _playbackQueue.Count;

            int expectedRequestVersion =
                _playbackRequestVersion +
                (nextItemExists ? 1 : 0);

            _playbackEndTransitionPending = true;

            bool nextStarted = await PlayQueueItemAsync(
                nextQueueIndex,
                showError: false);

            // Пользователь мог выбрать другую композицию, пока база
            // разрешала TrackId в путь. В таком случае не останавливаем
            // уже запрошенное им воспроизведение.
            if (!nextStarted &&
                _playbackRequestVersion == expectedRequestVersion)
            {
                _playbackMonitorTimer?.Stop();

                try
                {
                    await _audioPlaybackService.StopAsync();
                    UpdatePlaybackTimeline();
                }
                catch
                {
                    // Завершение приложения или устройства вывода
                    // не должно приводить к необработанному исключению таймера.
                }

                _playbackEndTransitionPending = false;
            }
        }


        // ------------------------------------------------------------
        // ГРОМКОСТЬ И ПОЛОСА ПРОГРЕССА
        // ------------------------------------------------------------

        private void VolumeSlider_ValueChanged(
            object sender,
            RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingVolumeSlider)
                return;

            if (_volumeSmoothingTimer == null)
            {
                _displayedVolume = e.NewValue;
                _audioPlaybackService.SetVolume((float)e.NewValue);
                return;
            }

            _volumeSmoothingStartValue = _displayedVolume;
            _volumeSmoothingTargetValue = e.NewValue;
            _volumeSmoothingStartTime = DateTime.UtcNow;

            _volumeSmoothingTimer.Stop();
            _volumeSmoothingTimer.Start();
        }


        private void VolumeSmoothingTimer_Tick(
            object? sender,
            EventArgs e)
        {
            double elapsed =
                (DateTime.UtcNow - _volumeSmoothingStartTime).TotalMilliseconds;

            double progress = Math.Clamp(
                elapsed / VolumeSmoothingDurationMilliseconds,
                0.0,
                1.0);

            // Мягкое приближение к выбранному уровню, без ощущения
            // задержки ползунка относительно курсора.
            double easedProgress =
                1.0 - Math.Pow(1.0 - progress, 3.0);

            _displayedVolume =
                _volumeSmoothingStartValue +
                (_volumeSmoothingTargetValue - _volumeSmoothingStartValue) *
                easedProgress;

            _audioPlaybackService.SetVolume((float)_displayedVolume);

            if (progress >= 1.0)
            {
                _displayedVolume = _volumeSmoothingTargetValue;
                _audioPlaybackService.SetVolume((float)_displayedVolume);
                _volumeSmoothingTimer?.Stop();
            }
        }


        private void VolumeSlider_PreviewMouseLeftButtonDown(
            object sender,
            MouseButtonEventArgs e)
        {
            _isVolumeSliderDragging = true;
            VolumeSlider.CaptureMouse();
            UpdateVolumeSliderFromPointer(e);
            e.Handled = true;
        }


        private void VolumeSlider_PreviewMouseMove(
            object sender,
            MouseEventArgs e)
        {
            if (_isVolumeSliderDragging &&
                e.LeftButton == MouseButtonState.Pressed)
            {
                UpdateVolumeSliderFromPointer(e);
                e.Handled = true;
            }
        }


        private void VolumeSlider_PreviewMouseLeftButtonUp(
            object sender,
            MouseButtonEventArgs e)
        {
            if (!_isVolumeSliderDragging)
                return;

            UpdateVolumeSliderFromPointer(e);
            _isVolumeSliderDragging = false;

            if (VolumeSlider.IsMouseCaptured)
                VolumeSlider.ReleaseMouseCapture();

            UpdateVolumePanelReveal(Mouse.GetPosition(this));
            e.Handled = true;
        }


        private void UpdateVolumeSliderFromPointer(MouseEventArgs e)
        {
            Track? track =
                VolumeSlider.Template.FindName(
                    "PART_Track",
                    VolumeSlider) as Track;

            if (track == null || track.ActualWidth <= 0)
                return;

            Point position = e.GetPosition(track);
            double thumbWidth = track.Thumb?.ActualWidth ?? 10.0;
            double availableWidth = track.ActualWidth - thumbWidth;

            if (availableWidth <= 0)
                return;

            double ratio = Math.Clamp(
                (position.X - thumbWidth / 2.0) / availableWidth,
                0.0,
                1.0);

            if (VolumeSlider.IsDirectionReversed)
                ratio = 1.0 - ratio;

            VolumeSlider.Value =
                VolumeSlider.Minimum +
                (VolumeSlider.Maximum - VolumeSlider.Minimum) * ratio;
        }


        private void UpdateVolumePanelReveal(Point position)
        {
            bool insideRevealZone =
                position.X >= ActualWidth - VolumeRevealRightMargin - VolumeRevealZoneWidth &&
                position.X <= ActualWidth - VolumeRevealRightMargin &&
                position.Y >= ActualHeight - VolumeRevealBottomMargin - VolumeRevealZoneHeight &&
                position.Y <= ActualHeight - VolumeRevealBottomMargin;

            if (insideRevealZone)
            {
                SetVolumePanelVisible(true);
            }
            else if (!VolumeSlider.IsMouseCaptureWithin)
            {
                SetVolumePanelVisible(false);
            }
        }


        private void SetVolumePanelVisible(bool visible)
        {
            if (VolumeGlassPanel == null ||
                _isVolumePanelVisible == visible)
            {
                return;
            }

            if (!visible && VolumeSlider.IsMouseCaptureWithin)
                return;

            _isVolumePanelVisible = visible;
            int animationVersion = ++_volumePanelAnimationVersion;

            if (visible)
            {
                // Те же fade, scale, easing и длительность,
                // что используются для иконок справа сверху.
                VolumeGlassPanel.IsHitTestVisible = true;
                AnimateTopIconIn(
                    VolumeGlassPanel,
                    VolumePanelScaleTransform);
            }
            else
            {
                AnimateTopIconOut(
                    VolumeGlassPanel,
                    VolumePanelScaleTransform,
                    () =>
                    {
                        if (animationVersion == _volumePanelAnimationVersion &&
                            !_isVolumePanelVisible)
                        {
                            VolumeGlassPanel.IsHitTestVisible = false;
                        }
                    });
            }
        }


        private void PlaybackTimelineHitArea_MouseEnter(
            object sender,
            MouseEventArgs e)
        {
            _isPlaybackTimelineHovered = true;
            AnimatePlaybackTimelineThickness(4.0);
        }


        private void PlaybackTimelineHitArea_MouseLeave(
            object sender,
            MouseEventArgs e)
        {
            if (_isSeekingPlaybackTimeline)
                return;

            _isPlaybackTimelineHovered = false;
            AnimatePlaybackTimelineThickness(2.0);
        }


        private void AnimatePlaybackTimelineThickness(double height)
        {
            var animation = new DoubleAnimation(
                PlaybackTimelineTrack.Height,
                height,
                TimeSpan.FromMilliseconds(PlaybackTimelineAnimationMilliseconds))
            {
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            PlaybackTimelineTrack.BeginAnimation(
                FrameworkElement.HeightProperty,
                animation,
                HandoffBehavior.SnapshotAndReplace);

            var brightness = new DoubleAnimation(
                PlaybackTimelineTrack.Opacity,
                height >= 4.0 ? 1.0 : 0.68,
                TimeSpan.FromMilliseconds(PlaybackTimelineAnimationMilliseconds))
            {
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            PlaybackTimelineTrack.BeginAnimation(
                UIElement.OpacityProperty,
                brightness,
                HandoffBehavior.SnapshotAndReplace);
        }


        private void UpdatePlaybackTimelineReveal(Point position)
        {
            bool pointerNearBottom =
                ActualHeight > 0 &&
                position.Y >= ActualHeight - PlaybackTimelineRevealDistance;

            bool canReveal =
                pointerNearBottom &&
                !_isVinylOpen &&
                !_isVinylClosing &&
                !_isVinylAnimating;

            SetPlaybackTimelineVisible(canReveal);
        }


        private void SetPlaybackTimelineVisible(
            bool visible,
            bool force = false)
        {
            if (PlaybackTimelineHitArea == null)
                return;

            bool shouldBeVisible =
                visible &&
                !_isVinylOpen &&
                !_isVinylClosing &&
                !_isVinylAnimating;

            if (!shouldBeVisible &&
                _isSeekingPlaybackTimeline &&
                !force)
            {
                return;
            }

            if (_isPlaybackTimelineVisible == shouldBeVisible)
                return;

            _isPlaybackTimelineVisible = shouldBeVisible;
            int animationVersion = ++_playbackTimelineAnimationVersion;

            if (shouldBeVisible)
            {
                // Пока линия скрыта, её ширина не пересчитывается на каждом
                // тике воспроизведения. Перед показом обновляем актуальный прогресс.
                UpdatePlaybackTimeline();

                PlaybackTimelineHitArea.IsHitTestVisible = true;
                _isPlaybackTimelineHovered =
                    PlaybackTimelineHitArea.IsMouseOver;

                AnimatePlaybackTimelineThickness(
                    _isPlaybackTimelineHovered ? 4.0 : 2.0);
            }
            else
            {
                _isPlaybackTimelineHovered = false;
                AnimatePlaybackTimelineThickness(2.0);

                if (_isSeekingPlaybackTimeline)
                {
                    _isSeekingPlaybackTimeline = false;

                    if (PlaybackTimelineHitArea.IsMouseCaptured)
                        PlaybackTimelineHitArea.ReleaseMouseCapture();
                }

                // Прозрачная линия больше не должна перехватывать клики,
                // даже пока завершается её короткое затухание.
                PlaybackTimelineHitArea.IsHitTestVisible = false;
            }

            var animation = new DoubleAnimation(
                PlaybackTimelineHitArea.Opacity,
                shouldBeVisible ? 1.0 : 0.0,
                TimeSpan.FromMilliseconds(PlaybackTimelineAnimationMilliseconds))
            {
                EasingFunction = new CubicEase
                {
                    EasingMode = shouldBeVisible
                        ? EasingMode.EaseOut
                        : EasingMode.EaseIn
                }
            };

            if (!shouldBeVisible)
                animation.Completed += (_, _) =>
                {
                    if (animationVersion == _playbackTimelineAnimationVersion &&
                        !_isPlaybackTimelineVisible)
                    {
                        PlaybackTimelineHitArea.Opacity = 0.0;
                    }
                };

            PlaybackTimelineHitArea.BeginAnimation(
                UIElement.OpacityProperty,
                animation,
                HandoffBehavior.SnapshotAndReplace);
        }


        private void PlaybackTimelineTrack_SizeChanged(
            object sender,
            SizeChangedEventArgs e)
        {
            UpdatePlaybackTimeline();
        }


        private void UpdatePlaybackTimeline()
        {
            long diagnosticStart =
                VinylMotionDiagnostics.StartOperation();

            try
            {
                UpdatePlaybackTimelineCore();
            }
            finally
            {
                VinylMotionDiagnostics.RecordPlaybackTimelineUpdate(
                    diagnosticStart);
            }
        }


        private void UpdatePlaybackTimelineCore()
        {
            if (PlaybackTimelineTrack == null ||
                PlaybackTimelineProgress == null)
            {
                return;
            }

            if (!_isPlaybackTimelineVisible &&
                !_isSeekingPlaybackTimeline)
            {
                VinylMotionDiagnostics.RecordPlaybackTimelineHiddenSkip();
                return;
            }

            double progress = 0.0;

            if (_audioPlaybackService.HasCurrentTrack)
            {
                TimeSpan duration = _audioPlaybackService.Duration;

                if (duration > TimeSpan.Zero)
                {
                    progress = Math.Clamp(
                        _audioPlaybackService.Position.TotalSeconds /
                        duration.TotalSeconds,
                        0.0,
                        1.0);
                }
            }

            PlaybackTimelineProgress.Width =
                PlaybackTimelineTrack.ActualWidth * progress;
        }


        private void PlaybackTimelineHitArea_MouseLeftButtonDown(
            object sender,
            MouseButtonEventArgs e)
        {
            e.Handled = true;

            _isSeekingPlaybackTimeline = true;
            PlaybackTimelineHitArea.CaptureMouse();
            SeekPlaybackFromPointer(e);
        }


        private void PlaybackTimelineHitArea_MouseMove(
            object sender,
            MouseEventArgs e)
        {
            if (_isSeekingPlaybackTimeline &&
                e.LeftButton == MouseButtonState.Pressed)
            {
                SeekPlaybackFromPointer(e);
            }
        }


        private void PlaybackTimelineHitArea_MouseLeftButtonUp(
            object sender,
            MouseButtonEventArgs e)
        {
            if (!_isSeekingPlaybackTimeline)
                return;

            SeekPlaybackFromPointer(e);
            _isSeekingPlaybackTimeline = false;

            if (PlaybackTimelineHitArea.IsMouseCaptured)
                PlaybackTimelineHitArea.ReleaseMouseCapture();

            UpdatePlaybackTimelineReveal(Mouse.GetPosition(this));
            _isPlaybackTimelineHovered = PlaybackTimelineHitArea.IsMouseOver;
            AnimatePlaybackTimelineThickness(
                _isPlaybackTimelineHovered ? 4.0 : 2.0);

            e.Handled = true;
        }


        private void SeekPlaybackFromPointer(MouseEventArgs e)
        {
            if (!_audioPlaybackService.HasCurrentTrack ||
                PlaybackTimelineTrack.ActualWidth <= 0)
            {
                return;
            }

            TimeSpan duration = _audioPlaybackService.Duration;
            if (duration <= TimeSpan.Zero)
                return;

            Point position = e.GetPosition(PlaybackTimelineTrack);
            double ratio = Math.Clamp(
                position.X / PlaybackTimelineTrack.ActualWidth,
                0.0,
                1.0);

            long targetTicks = (long)(duration.Ticks * ratio);
            _audioPlaybackService.Seek(TimeSpan.FromTicks(targetTicks));
            UpdatePlaybackTimeline();
        }


        // ------------------------------------------------------------
        // ВИЗУАЛЬНОЕ СОСТОЯНИЕ ОБЛОЖКИ ПРИ ПАУЗЕ
        // ------------------------------------------------------------

        private void AnimateCoverPausedState(
            bool paused,
            int durationMilliseconds)
        {
            if (CoverScaleTransform == null)
                return;

            double targetScale = paused
                ? PausedCoverScale
                : 1.0;

            double currentScaleX =
                CoverScaleTransform.ScaleX;

            double currentScaleY =
                CoverScaleTransform.ScaleY;

            var easing = new CubicEase
            {
                EasingMode = EasingMode.EaseInOut
            };

            var scaleX = new DoubleAnimation(
                currentScaleX,
                targetScale,
                TimeSpan.FromMilliseconds(durationMilliseconds))
            {
                EasingFunction = easing
            };

            var scaleY = new DoubleAnimation(
                currentScaleY,
                targetScale,
                TimeSpan.FromMilliseconds(durationMilliseconds))
            {
                EasingFunction = easing
            };

            CoverScaleTransform.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                scaleX,
                HandoffBehavior.SnapshotAndReplace);

            CoverScaleTransform.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                scaleY,
                HandoffBehavior.SnapshotAndReplace);
        }
    }
}
