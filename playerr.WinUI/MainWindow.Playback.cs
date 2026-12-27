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

            LibraryStatus = "Воспроизводится";
            UpdatePlaybackButtonGlyph();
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

        UpdatePlaybackButtonGlyph();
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
        if (!_audioPlaybackService.HasCurrentTrack)
        {
            UpdatePlaybackButtonGlyph();
            return;
        }

        TimeSpan position = _audioPlaybackService.Position;
        TimeSpan duration = _audioPlaybackService.Duration;

        if (duration > TimeSpan.Zero)
        {
            _isUpdatingPlaybackSlider = true;

            PlaybackPositionSlider.Maximum =
                Math.Max(0.1, duration.TotalSeconds);

            if (!_isSeekingPlayback)
            {
                PlaybackPositionSlider.Value =
                    Math.Clamp(
                        position.TotalSeconds,
                        0,
                        PlaybackPositionSlider.Maximum);
            }

            _isUpdatingPlaybackSlider = false;
        }

        ElapsedTimeText.Text = FormatPlaybackTime(position);
        DurationTimeText.Text = FormatPlaybackTime(duration);

        UpdatePlaybackButtonGlyph();
    }

    private static string FormatPlaybackTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero || !double.IsFinite(value.TotalSeconds))
            return "0:00";

        return value.TotalHours >= 1
            ? value.ToString(@"h:mm:ss", CultureInfo.InvariantCulture)
            : value.ToString(@"m:ss", CultureInfo.InvariantCulture);
    }

    private void UpdatePlaybackButtonGlyph()
    {
        PlayPauseButton.Content =
            _audioPlaybackService.HasCurrentTrack &&
            _audioPlaybackService.State == PlaybackState.Playing
                ? "Ⅱ"
                : "▶";
    }

    private void PlaybackPositionSlider_PointerPressed(
        object sender,
        PointerRoutedEventArgs e)
    {
        _isSeekingPlayback =
            _audioPlaybackService.HasCurrentTrack;
    }

    private void PlaybackPositionSlider_PointerReleased(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (!_isSeekingPlayback)
            return;

        _isSeekingPlayback = false;

        if (_audioPlaybackService.HasCurrentTrack)
        {
            _audioPlaybackService.Seek(
                TimeSpan.FromSeconds(
                    PlaybackPositionSlider.Value));
        }
    }

    private void VolumeSlider_ValueChanged(
        object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingPlaybackSlider)
            return;

        double value = Math.Clamp(e.NewValue, 0.0, 1.0);
        _audioPlaybackService.SetVolume((float)value);
        SaveVolumeSetting(value);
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

    private void MainWindow_Closed(
        object sender,
        WindowEventArgs args)
    {
        _playbackMonitorTimer?.Stop();

        SaveVolumeSetting(VolumeSlider.Value);

        _ = _audioPlaybackService.DisposeAsync();
    }
}
