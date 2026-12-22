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

        private const double PreviousTrackRestartThresholdSeconds = 2.0;
        private const double PausedCoverScale = 0.975;


        // ------------------------------------------------------------
        // ИНИЦИАЛИЗАЦИЯ И ЗАВЕРШЕНИЕ
        // ------------------------------------------------------------

        private void InitializePlayback()
        {
            _playbackMonitorTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };

            _playbackMonitorTimer.Tick += PlaybackMonitorTimer_Tick;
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
            if (IsDescendantOf(source, VinylPanel))
                return;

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

                await _audioPlaybackService.PlayAsync(
                    track.FilePath,
                    onFadeOutStarted: () => AnimateCoverPausedState(
                        true,
                        AudioPlaybackService.TrackSwitchFadeOutDurationMilliseconds),
                    onFadeInStarted: () => AnimateCoverPausedState(
                        false,
                        AudioPlaybackService.TrackFadeInDurationMilliseconds));

                if (requestVersion != _playbackRequestVersion)
                    return false;

                _playbackEndTransitionPending = false;
                _playbackMonitorTimer?.Start();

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
                }
                catch
                {
                    // Завершение приложения или устройства вывода
                    // не должно приводить к необработанному исключению таймера.
                }

                _playbackEndTransitionPending = false;
                AnimateCoverPausedState(false);
            }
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
