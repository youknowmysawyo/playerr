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

    }

    private void ScrollTextRenderTestShape_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is not Rectangle rectangle)
            return;

        DependencyObject? parent =
            VisualTreeHelper.GetParent(rectangle);

        if (parent == null)
            return;

        int childCount = VisualTreeHelper.GetChildrenCount(parent);

        for (int i = 0; i < childCount; i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is TextBlock textBlock &&
                IsScrollTestTextBlock(textBlock))
            {
                ApplyScrollTextRenderTestPair(textBlock);
                return;
            }
        }
    }

    private void ScrollTextRenderTestText_SizeChanged(
        object sender,
        SizeChangedEventArgs e)
    {
        if (sender is TextBlock textBlock)
            ApplyScrollTextRenderTestPair(textBlock);
    }

    private void ApplyScrollTextRenderTestMode(DependencyObject root)
    {
        if (root is TextBlock textBlock &&
            IsScrollTestTextBlock(textBlock))
        {
            ApplyScrollTextRenderTestPair(textBlock);
        }

        int childCount = VisualTreeHelper.GetChildrenCount(root);

        for (int i = 0; i < childCount; i++)
        {
            ApplyScrollTextRenderTestMode(
                VisualTreeHelper.GetChild(root, i));
        }
    }

    private static bool IsScrollTestTextBlock(TextBlock textBlock)
    {
        string? tag = textBlock.Tag as string;

        return string.Equals(
                   tag,
                   "TrackTitle",
                   StringComparison.Ordinal) ||
               string.Equals(
                   tag,
                   "TrackSubtitle",
                   StringComparison.Ordinal);
    }

    private void ApplyScrollTextRenderTestPair(TextBlock textBlock)
    {
        DependencyObject? parent =
            VisualTreeHelper.GetParent(textBlock);

        if (parent == null)
            return;

        Rectangle? shape = null;
        int childCount = VisualTreeHelper.GetChildrenCount(parent);

        for (int i = 0; i < childCount; i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is Rectangle candidate &&
                string.Equals(
                    candidate.Tag as string,
                    "ScrollTextRenderTestShape",
                    StringComparison.Ordinal))
            {
                shape = candidate;
                break;
            }
        }

        if (shape == null)
            return;

        double width = textBlock.ActualWidth;
        double height = textBlock.ActualHeight;

        if (!double.IsFinite(width) || width <= 0.0)
        {
            width = double.IsFinite(textBlock.Width)
                ? textBlock.Width
                : textBlock.MaxWidth;
        }

        if (!double.IsFinite(height) || height <= 0.0)
            height = textBlock.FontSize * 1.5;

        if (double.IsFinite(width) && width > 0.0)
            shape.Width = width;

        if (double.IsFinite(height) && height > 0.0)
            shape.Height = height;

        // Hide the live TextBlock itself. The test must compare live glyph
        // rendering against a solid geometry, not merely cover text with
        // another element while DirectWrite continues rasterizing underneath.
        textBlock.Visibility = _scrollTextRenderTestMode
            ? Visibility.Collapsed
            : Visibility.Visible;

        shape.Visibility = _scrollTextRenderTestMode
            ? Visibility.Visible
            : Visibility.Collapsed;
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
