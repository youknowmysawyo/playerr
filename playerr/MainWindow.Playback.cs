using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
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
        private bool _isSeekingPlaybackTimeline;
        private bool _isPlaybackTimelineHovered;
        private bool _isVolumePanelVisible;

        private const double VolumeRevealZoneWidth = 260.0;
        private const double VolumeRevealZoneHeight = 84.0;
        private const double VolumeRevealRightMargin = 24.0;
        private const double VolumeRevealBottomMargin = 26.0;
        private const double VolumePanelAnimationMilliseconds = 170.0;
        private const double PlaybackTimelineAnimationMilliseconds = 140.0;
        private const double PreviousTrackRestartThresholdSeconds = 2.0;
        private const double PausedCoverScale = 0.975;


        // ------------------------------------------------------------
        // ИНИЦИАЛИЗАЦИЯ И ЗАВЕРШЕНИЕ
        // ------------------------------------------------------------

        private void InitializePlayback()
        {
            _playbackMonitorTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(50)
            };

            _playbackMonitorTimer.Tick += PlaybackMonitorTimer_Tick;

            _isUpdatingVolumeSlider = true;
            VolumeSlider.Value = _audioPlaybackService.Volume;
            _isUpdatingVolumeSlider = false;

            UpdatePlaybackTimeline();
        }


        private void DisposePlayback()
        {
            _playbackMonitorTimer?.Stop();

            // Результат ещё выполняющейся загрузки больше не должен
            // запускать звук после закрытия окна.
            _playbackRequestVersion++;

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

                _playbackEndTransitionPending = false;
                _playbackMonitorTimer?.Start();
                UpdatePlaybackTimeline();

                return true;
            }
            catch (Exception exception)
            {
                if (requestVersion == _playbackRequestVersion)
                {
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

            _audioPlaybackService.SetVolume((float)e.NewValue);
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

            _isVolumePanelVisible = visible;
            VolumeGlassPanel.IsHitTestVisible = visible;

            var animation = new DoubleAnimation(
                VolumeGlassPanel.Opacity,
                visible ? 1.0 : 0.0,
                TimeSpan.FromMilliseconds(VolumePanelAnimationMilliseconds))
            {
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
                }
            };

            VolumeGlassPanel.BeginAnimation(
                UIElement.OpacityProperty,
                animation,
                HandoffBehavior.SnapshotAndReplace);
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
        }


        private void SetPlaybackTimelineVisible(bool visible)
        {
            if (PlaybackTimelineHitArea == null)
                return;

            PlaybackTimelineHitArea.IsHitTestVisible = visible;

            if (!visible)
            {
                _isPlaybackTimelineHovered = false;
                AnimatePlaybackTimelineThickness(2.0);
            }
            else
            {
                _isPlaybackTimelineHovered = PlaybackTimelineHitArea.IsMouseOver;
                AnimatePlaybackTimelineThickness(
                    _isPlaybackTimelineHovered ? 4.0 : 2.0);
            }

            if (!visible && _isSeekingPlaybackTimeline)
            {
                _isSeekingPlaybackTimeline = false;
                if (PlaybackTimelineHitArea.IsMouseCaptured)
                    PlaybackTimelineHitArea.ReleaseMouseCapture();
            }

            var animation = new DoubleAnimation(
                PlaybackTimelineHitArea.Opacity,
                visible ? 1.0 : 0.0,
                TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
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
            if (PlaybackTimelineTrack == null ||
                PlaybackTimelineProgress == null)
            {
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
