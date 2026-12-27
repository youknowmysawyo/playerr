using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Windowing;
using playerr.Library;
using playerr.WinUI.Layouts;
using Windows.Foundation;

namespace playerr.WinUI;

public sealed partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly ArcTrackLayout _arcTrackLayout = new();

    private IReadOnlyList<LibraryItemData> _tracks =
        Array.Empty<LibraryItemData>();

    private string _libraryStatus = "Подготовка библиотеки...";
    private string _currentTrackTitle = "Going Shopping";
    private string _currentTrackArtist = "The Strokes";
    private bool _libraryLoadStarted;

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<LibraryItemData> Tracks
    {
        get => _tracks;
        private set
        {
            _tracks = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TrackCountText));
        }
    }

    public string TrackCountText =>
        $"Композиции: {Tracks.Count:N0}";

    public string LibraryStatus
    {
        get => _libraryStatus;
        private set
        {
            _libraryStatus = value;
            OnPropertyChanged();
        }
    }

    public string CurrentTrackTitle
    {
        get => _currentTrackTitle;
        private set
        {
            _currentTrackTitle = value;
            OnPropertyChanged();
        }
    }

    public string CurrentTrackArtist
    {
        get => _currentTrackArtist;
        private set
        {
            _currentTrackArtist = value;
            OnPropertyChanged();
        }
    }

    public MainWindow()
    {
        InitializeComponent();

        OverlappedPresenter presenter = OverlappedPresenter.Create();
        presenter.IsResizable = true;
        presenter.SetBorderAndTitleBar(
            hasBorder: false,
            hasTitleBar: false);

        AppWindow.SetPresenter(presenter);
        presenter.Maximize();

        RootGrid.DataContext = this;
        TrackRepeater.Layout = _arcTrackLayout;

        InitializeVinylInteraction();
        InitializePlaybackControls();

        Closed += MainWindow_Closed;
    }

    private async void RootGrid_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        ApplyCompositionClips();
        InitializeCompositionMotion();

        if (_libraryLoadStarted)
            return;

        _libraryLoadStarted = true;
        LibraryStatus = "Загружаем музыкальную библиотеку...";

        try
        {
            IReadOnlyList<LibraryItemData> tracks =
                await Task.Run(
                    () => new LibraryTrackCatalogReader().LoadTracks());

            Tracks = tracks;

            LibraryStatus = tracks.Count == 0
                ? "В рабочей базе пока нет композиций."
                : "Музыкальная библиотека загружена.";

            ResetPlaybackQueue();
            _arcTrackLayout.VerticalOffset = 0;

            LibraryItemData? initialArtworkItem =
                Tracks.FirstOrDefault(item =>
                    string.Equals(
                        item.Title,
                        "Going Shopping",
                        StringComparison.OrdinalIgnoreCase) &&
                    item.Subtitle.Contains(
                        "The Strokes",
                        StringComparison.OrdinalIgnoreCase))
                ?? Tracks.FirstOrDefault();

            if (initialArtworkItem != null)
                _ = ApplyMainArtworkAsync(initialArtworkItem);
        }
        catch (FileNotFoundException exception)
        {
            LibraryStatus =
                "Рабочая база библиотеки не найдена: " +
                exception.FileName;
        }
        catch (Exception exception)
        {
            LibraryStatus =
                $"Не удалось загрузить библиотеку: {exception.Message}";
        }
    }

    private void RootGrid_PointerMoved(
        object sender,
        PointerRoutedEventArgs e)
    {
        Point position = e.GetCurrentPoint(RootGrid).Position;
        _lastPointerPosition = position;

        UpdateVolumeAndTimelineReveal(position);
        UpdateVinylPointerState(position);
    }

    private void RootGrid_PointerExited(
        object sender,
        PointerRoutedEventArgs e)
    {
        VolumeGlassPanel.Opacity = 0.0;
        VolumeGlassPanel.IsHitTestVisible = false;

        PlaybackTimelineHitArea.Opacity = 0.0;
        PlaybackTimelineHitArea.IsHitTestVisible = false;

        HandleRootPointerExited();
    }

    private void LibraryButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleVinyl();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _closeRequestedAfterScroll = false;
        StopVinylInteraction();
        DisposePlayback();
    }

    private void OnPropertyChanged(
        [CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(
            this,
            new PropertyChangedEventArgs(propertyName));
    }
}
