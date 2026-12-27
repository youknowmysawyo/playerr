using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using NAudio.Wave;
using playerr.Audio;
using playerr.Library;
using Windows.Foundation;

namespace playerr.WinUI;

public sealed partial class MainWindow
{
    private readonly AudioPlaybackService _audioPlaybackService = new();

    private readonly System.Collections.Generic.List<Guid> _playbackQueue = new();

    private DispatcherQueueTimer? _playbackMonitorTimer;

    private int _playbackQueueIndex = -1;
    private Guid? _currentTrackId;
    private bool _isSeekingPlayback;
    private bool _isUpdatingPlaybackSlider;

    private const double PreviousTrackRestartThresholdSeconds = 2.0;
    private const double PlaybackZoneHeight = 90.0;
    private const double PlaybackTimelineRevealDistance = 22.0;
    private const double VolumeRevealZoneWidth = 260.0;
    private const double VolumeRevealZoneHeight = 84.0;

    private void InitializePlaybackControls()
    {
        double savedVolume = LoadSavedVolume();
        _audioPlaybackService.SetVolume((float)savedVolume);

        VolumeSlider.Value = savedVolume;

        _playbackMonitorTimer =
            DispatcherQueue.GetForCurrentThread().CreateTimer();

        _playbackMonitorTimer.Interval =
            TimeSpan.FromMilliseconds(100);

        _playbackMonitorTimer.IsRepeating = true;
        _playbackMonitorTimer.Tick += PlaybackMonitorTimer_Tick;
        _playbackMonitorTimer.Start();
    }

    private void ResetPlaybackQueue()
    {
        _playbackQueue.Clear();

        foreach (LibraryItemData item in Tracks)
        {
            if (item.TrackId.HasValue)
                _playbackQueue.Add(item.TrackId.Value);
        }

        _playbackQueueIndex = -1;
    }

    private async void TrackItemButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is not Button button ||
            button.DataContext is not LibraryItemData item ||
            !item.IsActive)
        {
            return;
        }

        if (item.TrackId.HasValue &&
            _currentTrackId == item.TrackId &&
            _audioPlaybackService.HasCurrentTrack)
        {
            await TogglePlaybackPauseAsync();
            return;
        }

        await PlayTrackAsync(item);
        CloseVinyl();
    }

    private async Task PlayQueueIndexAsync(int index)
    {
        if (index < 0 || index >= _playbackQueue.Count)
            return;

        Guid trackId = _playbackQueue[index];

        LibraryItemData? item =
            Tracks.FirstOrDefault(candidate => candidate.TrackId == trackId);

        if (item == null)
            return;

        await PlayTrackAsync(item);
    }

    private async Task PlayTrackAsync(LibraryItemData item)
    {
        if (!item.TrackId.HasValue)
            return;

        try
        {
            Guid trackId = item.TrackId.Value;

            TrackRecord? track =
                await Task.Run(() =>
                {
                    string databasePath =
                        LibraryDatabase.GetDefaultDatabasePath();

                    var database = new LibraryDatabase(databasePath);
                    var repository = new TrackRepository(database);

                    return repository.GetTrackById(trackId);
                });

            if (track == null ||
                !track.IsAvailable ||
                string.IsNullOrWhiteSpace(track.FilePath) ||
                !File.Exists(track.FilePath))
            {
                LibraryStatus = "Файл этой композиции недоступен.";
                return;
            }

            await _audioPlaybackService.PlayAsync(track.FilePath);

            _currentTrackId = trackId;
            _playbackQueueIndex = _playbackQueue.IndexOf(trackId);

            CurrentTrackTitle =
                string.IsNullOrWhiteSpace(item.Title)
                    ? track.Title
                    : item.Title;

            CurrentTrackArtist =
                string.IsNullOrWhiteSpace(item.Subtitle)
                    ? string.Join(", ", track.ArtistNames)
                    : item.Subtitle;

            _ = ApplyMainArtworkAsync(item);
            LibraryStatus = "Воспроизводится";
        }
        catch (Exception exception)
        {
            LibraryStatus =
                $"Не удалось запустить композицию: {exception.Message}";
        }
    }

    private async void PlayPauseButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (!_audioPlaybackService.HasCurrentTrack)
        {
            if (Tracks.Count > 0)
                await PlayQueueIndexAsync(0);

            return;
        }

        await TogglePlaybackPauseAsync();
    }

    private async Task TogglePlaybackPauseAsync()
    {
        if (!_audioPlaybackService.HasCurrentTrack)
            return;

        if (_audioPlaybackService.State == PlaybackState.Playing)
        {
            await _audioPlaybackService.PauseAsync();
            LibraryStatus = "Пауза";
        }
        else
        {
            await _audioPlaybackService.ResumeAsync();
            LibraryStatus = "Воспроизводится";
        }
    }

    private async void PreviousButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (!_audioPlaybackService.HasCurrentTrack)
            return;

        if (_audioPlaybackService.Position >
            TimeSpan.FromSeconds(PreviousTrackRestartThresholdSeconds))
        {
            _audioPlaybackService.RestartCurrentTrack();
            return;
        }

        if (_playbackQueueIndex > 0)
            await PlayQueueIndexAsync(_playbackQueueIndex - 1);
        else
            _audioPlaybackService.RestartCurrentTrack();
    }

    private async void NextButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_playbackQueueIndex + 1 < _playbackQueue.Count)
            await PlayQueueIndexAsync(_playbackQueueIndex + 1);
    }

    private void DisposePlayback()
    {
        _playbackMonitorTimer?.Stop();

        if (VolumeSlider != null)
            SaveVolumeSetting(VolumeSlider.Value);

        _ = _audioPlaybackService.DisposeAsync();
    }

    private void PlaybackMonitorTimer_Tick(
        DispatcherQueueTimer sender,
        object args)
    {
        UpdatePlaybackTimeline();

        if (!_audioPlaybackService.HasCurrentTrack)
            return;

        TimeSpan position = _audioPlaybackService.Position;
        TimeSpan duration = _audioPlaybackService.Duration;

        if (duration > TimeSpan.Zero &&
            !_isSeekingPlayback &&
            PlaybackTimelineTrack.ActualWidth > 0)
        {
            double progress = Math.Clamp(
                position.TotalSeconds / duration.TotalSeconds,
                0.0,
                1.0);

            PlaybackTimelineProgress.Width =
                PlaybackTimelineTrack.ActualWidth * progress;
        }
    }

    private void UpdatePlaybackTimeline()
    {
        if (!_audioPlaybackService.HasCurrentTrack ||
            _isSeekingPlayback ||
            PlaybackTimelineTrack.ActualWidth <= 0)
        {
            return;
        }

        TimeSpan duration = _audioPlaybackService.Duration;

        if (duration <= TimeSpan.Zero)
        {
            PlaybackTimelineProgress.Width = 0;
            return;
        }

        double progress = Math.Clamp(
            _audioPlaybackService.Position.TotalSeconds /
            duration.TotalSeconds,
            0.0,
            1.0);

        PlaybackTimelineProgress.Width =
            PlaybackTimelineTrack.ActualWidth * progress;
    }

    private void RootGrid_PointerPressed(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (e.Handled ||
            RootGrid.ActualWidth <= 0 ||
            RootGrid.ActualHeight <= 0)
        {
            return;
        }

        Point position = e.GetCurrentPoint(RootGrid).Position;

        if (position.Y < RootGrid.ActualHeight - PlaybackZoneHeight)
            return;

        // Ползунок громкости и линия времени получают события сами.
        if (position.X >= RootGrid.ActualWidth - VolumeRevealZoneWidth &&
            position.Y >= RootGrid.ActualHeight - VolumeRevealZoneHeight &&
            VolumeGlassPanel.IsHitTestVisible)
        {
            return;
        }

        double zone = RootGrid.ActualWidth / 3.0;
        e.Handled = true;

        if (position.X < zone)
            PreviousButton_Click(this, new RoutedEventArgs());
        else if (position.X < zone * 2.0)
            PlayPauseButton_Click(this, new RoutedEventArgs());
        else
            NextButton_Click(this, new RoutedEventArgs());
    }

    private void PlaybackTimelineHitArea_PointerPressed(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (!_audioPlaybackService.HasCurrentTrack)
            return;

        _isSeekingPlayback = true;
        PlaybackTimelineHitArea.CapturePointer(e.Pointer);
        SeekPlaybackFromPointer(e);
        e.Handled = true;
    }

    private void PlaybackTimelineHitArea_PointerMoved(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (_isSeekingPlayback)
            SeekPlaybackFromPointer(e);
    }

    private void PlaybackTimelineHitArea_PointerReleased(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (!_isSeekingPlayback)
            return;

        SeekPlaybackFromPointer(e);
        _isSeekingPlayback = false;
        PlaybackTimelineHitArea.ReleasePointerCapture(e.Pointer);
    }

    private void SeekPlaybackFromPointer(PointerRoutedEventArgs e)
    {
        if (!_audioPlaybackService.HasCurrentTrack ||
            PlaybackTimelineTrack.ActualWidth <= 0)
        {
            return;
        }

        Point position =
            e.GetCurrentPoint(PlaybackTimelineTrack).Position;

        double ratio = Math.Clamp(
            position.X / PlaybackTimelineTrack.ActualWidth,
            0.0,
            1.0);

        TimeSpan duration = _audioPlaybackService.Duration;

        if (duration > TimeSpan.Zero)
        {
            _audioPlaybackService.Seek(
                TimeSpan.FromTicks((long)(duration.Ticks * ratio)));
            UpdatePlaybackTimeline();
        }
    }

    private void VolumeSlider_ValueChanged(
        object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingPlaybackSlider)
            return;

        _audioPlaybackService.SetVolume(
            (float)Math.Clamp(e.NewValue, 0.0, 1.0));
    }

    private void UpdateVolumeAndTimelineReveal(Point position)
    {
        double width = RootGrid.ActualWidth;
        double height = RootGrid.ActualHeight;

        if (width <= 0 || height <= 0)
            return;

        bool showVolume =
            position.X >= width - VolumeRevealZoneWidth &&
            position.Y >= height - VolumeRevealZoneHeight &&
            !_isVinylOpen &&
            !_isVinylClosing &&
            !_isVinylAnimating;

        VolumeGlassPanel.Opacity = showVolume ? 1.0 : 0.0;
        VolumeGlassPanel.IsHitTestVisible = showVolume;

        bool showTimeline =
            position.Y >= height - PlaybackTimelineRevealDistance &&
            !_isVinylOpen &&
            !_isVinylClosing &&
            !_isVinylAnimating;

        PlaybackTimelineHitArea.Opacity = showTimeline ? 1.0 : 0.0;
        PlaybackTimelineHitArea.IsHitTestVisible = showTimeline;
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
            // Отсутствующая или повреждённая настройка не блокирует запуск.
        }

        return 1.0;
    }

    private static void SaveVolumeSetting(double volume)
    {
        try
        {
            string path = GetVolumeSettingsPath();
            string? directory = Path.GetDirectoryName(path);

            if (string.IsNullOrWhiteSpace(directory))
                return;

            Directory.CreateDirectory(directory);

            File.WriteAllText(
                path,
                Math.Clamp(volume, 0.0, 1.0).ToString(
                    "R",
                    CultureInfo.InvariantCulture));
        }
        catch
        {
            // Ошибка сохранения громкости не должна мешать воспроизведению.
        }
    }
}
