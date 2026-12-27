using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using playerr.Library;

namespace playerr.WinUI;

public sealed partial class MainWindow : Window, INotifyPropertyChanged
{
    private IReadOnlyList<LibraryItemData> _tracks =
        Array.Empty<LibraryItemData>();

    private string _libraryStatus = "Подготовка библиотеки...";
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

    public MainWindow()
    {
        InitializeComponent();

        RootGrid.DataContext = this;
        RootGrid.Loaded += RootGrid_Loaded;
    }

    private async void RootGrid_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (_libraryLoadStarted)
            return;

        _libraryLoadStarted = true;
        LibraryStatus = "Загружаем музыкальную библиотеку...";

        try
        {
            // SQLite и построение моделей выполняются вне UI-потока.
            IReadOnlyList<LibraryItemData> tracks =
                await Task.Run(
                    () => new LibraryTrackCatalogReader().LoadTracks());

            Tracks = tracks;

            LibraryStatus = tracks.Count == 0
                ? "В рабочей базе пока нет композиций."
                : "Музыкальная библиотека загружена.";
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

    private void OnPropertyChanged(
        [CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(
            this,
            new PropertyChangedEventArgs(propertyName));
    }
}
