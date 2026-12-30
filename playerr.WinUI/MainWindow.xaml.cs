using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Windowing;
using playerr.Library;
using playerr.WinUI.Layouts;
using Windows.Foundation;
using Windows.System;

namespace playerr.WinUI;

public sealed partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly ArcTrackLayout _arcTrackLayout = new();
    private readonly ScrollDiagnostics _scrollDiagnostics = new();

    private IReadOnlyList<LibraryItemData> _tracks =
        Array.Empty<LibraryItemData>();

    private string _libraryStatus = "Подготовка библиотеки...";
    private string _currentTrackTitle = "Going Shopping";
    private string _currentTrackArtist = "The Strokes";
    private bool _libraryLoadStarted;
    private bool _scrollTextRenderTestMode;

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

        var diagnosticsAccelerator = new KeyboardAccelerator
        {
            Key = VirtualKey.F12,
            Modifiers =
                VirtualKeyModifiers.Control |
                VirtualKeyModifiers.Shift
        };

        diagnosticsAccelerator.Invoked +=
            ScrollDiagnostics_Invoked;

        RootGrid.KeyboardAccelerators.Add(
            diagnosticsAccelerator);

        var textRenderTestAccelerator = new KeyboardAccelerator
        {
            Key = VirtualKey.F11,
            Modifiers =
                VirtualKeyModifiers.Control |
                VirtualKeyModifiers.Shift
        };

        textRenderTestAccelerator.Invoked +=
            ScrollTextRenderTest_Invoked;

        RootGrid.KeyboardAccelerators.Add(
            textRenderTestAccelerator);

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

    private void ScrollTextRenderTest_Invoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _scrollTextRenderTestMode = !_scrollTextRenderTestMode;

        ApplyScrollTextRenderTestMode(TrackRepeater);

        LibraryStatus = _scrollTextRenderTestMode
            ? "Тест: текст заменён прямоугольниками (Ctrl+Shift+F11 — вернуть текст)."
            : "Тест отрисовки текста отключён.";
    }

    private void ScrollTextRenderTestShape_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is Rectangle rectangle)
        {
            rectangle.Visibility = _scrollTextRenderTestMode
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void ApplyScrollTextRenderTestMode(DependencyObject root)
    {
        int childCount = VisualTreeHelper.GetChildrenCount(root);

        for (int i = 0; i < childCount; i++)
        {
            DependencyObject child =
                VisualTreeHelper.GetChild(root, i);

            if (child is Rectangle rectangle &&
                string.Equals(
                    rectangle.Tag as string,
                    "ScrollTextRenderTestShape",
                    StringComparison.Ordinal))
            {
                rectangle.Visibility = _scrollTextRenderTestMode
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            ApplyScrollTextRenderTestMode(child);
        }
    }

    private async void ScrollDiagnostics_Invoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;

        try
        {
            if (!_scrollDiagnostics.IsCapturing)
            {
                _scrollDiagnostics.Start(
                    _arcTrackLayout,
                    RootGrid,
                    TrackRepeater,
                    Tracks.Count,
                    RenderingTimerResolutionRequested,
                    LastTimeBeginPeriodResult,
                    LastTimeEndPeriodResult);

                _scrollDiagnostics.RecordConfiguration(
                    "SCROLL_PHYSICS",
                    $"friction={ScrollFriction}; maxSpeed={ScrollMaxSpeed}; impulse={ScrollImpulse}; springStrength={SpringStrength}; springDamping={SpringDamping}; maxOverscroll={MaxOverscroll}; snapIdleDelay={SnapIdleDelay}; snapStartSpeed={SnapStartSpeed}; snapStrength={SnapStrength}; snapDamping={SnapDamping}; trackSpacing={_arcTrackLayout.TrackSpacing}; pathRadius={_arcTrackLayout.TrackPathRadiusValue}; maxOffset={_arcTrackLayout.GetMaximumOffset(Tracks.Count)}; trackCount={Tracks.Count}");

                await ShowScrollDiagnosticsDialog(
                    "Сбор начат",
                    "Диагностика записывает интервалы кадров, работу UI-потока, layout, Composition Translation, геометрию строк, изображения, память и системные параметры.\n\nТеперь открой пластинку и воспроизведи проблему с прокруткой. Для остановки и сохранения нажми Ctrl+Shift+F12 ещё раз.");
                return;
            }

            string reportPath =
                await _scrollDiagnostics.StopAndSaveAsync(
                    RenderingTimerResolutionRequested,
                    LastTimeBeginPeriodResult,
                    LastTimeEndPeriodResult);

            try
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = "notepad.exe",
                        Arguments = $"\"{reportPath}\"",
                        UseShellExecute = true
                    });
            }
            catch
            {
                // Файл уже сохранён; его путь будет показан в диалоге.
            }

            await ShowScrollDiagnosticsDialog(
                "Диагностика сохранена",
                "Файл открыт в Блокноте. Прикрепи его сюда:\n\n" +
                reportPath);
        }
        catch (Exception exception)
        {
            await ShowScrollDiagnosticsDialog(
                "Ошибка диагностики",
                exception.ToString());
        }
    }

    private async Task ShowScrollDiagnosticsDialog(
        string title,
        string message)
    {
        if (RootGrid.XamlRoot == null)
            return;

        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "Понятно",
            XamlRoot = RootGrid.XamlRoot
        };

        await dialog.ShowAsync();
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _closeRequestedAfterScroll = false;
        StopVinylInteraction();
        _scrollDiagnostics.Dispose();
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
