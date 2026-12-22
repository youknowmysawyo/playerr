
using playerr.Controls;
using playerr.Library;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace playerr
{
    public partial class MainWindow : Window
    {
        private readonly System.Windows.Threading.DispatcherTimer _closeTimer;
        private readonly System.Windows.Threading.DispatcherTimer _searchDebounceTimer;
        private bool _inputManagerHooked = false;

        private sealed class SearchOriginSnapshot
        {
            public List<LibraryItem> Items { get; set; } = new();
            public bool AlbumsMode { get; set; }
            public bool AlbumTracksMode { get; set; }
            public string? AlbumId { get; set; }
            public bool HasArtistReturnContext { get; set; }
            public bool ArtistReturnAlbumsMode { get; set; }
            public bool HasSearchAlbumReturnContext { get; set; }
            public string? SearchAlbumReturnArtistId { get; set; }
            public string SearchAlbumReturnArtistName { get; set; } = string.Empty;
            public bool SearchAlbumReturnShowsAlbums { get; set; }
            public List<LibraryItem> SearchAlbumReturnTrackResults { get; set; } = new();
            public List<LibraryItem> SearchAlbumReturnAlbumResults { get; set; } = new();
        }

        private sealed class VinylListContextSnapshot
        {
            public bool AlbumsMode { get; set; }
            public bool AlbumTracksMode { get; set; }
            public string? AlbumId { get; set; }

            public bool IsSearchMode { get; set; }
            public bool IsArtistBrowseMode { get; set; }
            public string? SearchArtistId { get; set; }
            public string SearchArtistName { get; set; } = string.Empty;
            public bool SearchShowsAlbums { get; set; }

            public List<LibraryItem> SearchTrackResults { get; set; } = new();
            public List<LibraryItem> SearchAlbumResults { get; set; } = new();
            public List<LibraryItem> CurrentAlbumTracks { get; set; } = new();

            public bool HasArtistReturnContext { get; set; }
            public bool ArtistReturnAlbumsMode { get; set; }

            public bool HasSearchAlbumReturnContext { get; set; }
            public string? SearchAlbumReturnArtistId { get; set; }
            public string SearchAlbumReturnArtistName { get; set; } = string.Empty;
            public bool SearchAlbumReturnShowsAlbums { get; set; }
            public List<LibraryItem> SearchAlbumReturnTrackResults { get; set; } = new();
            public List<LibraryItem> SearchAlbumReturnAlbumResults { get; set; } = new();

            public SearchOriginSnapshot? SearchOrigin { get; set; }

            public string CurrentSearchQuery { get; set; } = string.Empty;
            public string PendingSearchQuery { get; set; } = string.Empty;
            public string LastAppliedSearchQuery { get; set; } = string.Empty;

            // Точная последовательность, которую пользователь видел перед закрытием:
            // активные элементы и тусклое продолжение предыдущего списка.
            public List<LibraryItem> DisplayedSequence { get; set; } = new();
            public bool TransitionCarryOverList { get; set; }

            public double ActiveOffset { get; set; }
            public double TracksListOffset { get; set; }
            public double AlbumsListOffset { get; set; }
            public double SearchTrackListOffset { get; set; }
            public double SearchAlbumListOffset { get; set; }
            public Dictionary<string, double> AlbumListOffsets { get; set; } =
                new(StringComparer.OrdinalIgnoreCase);
        }


        private sealed class SearchResults
        {
            public List<LibraryItem> TrackResults { get; set; } = new();
            public List<LibraryItem> AlbumResults { get; set; } = new();
            public List<LibraryItem> InitialItems { get; set; } = new();
            public string? ArtistId { get; set; }
            public string ArtistName { get; set; } = string.Empty;
            public bool InitialViewIsAlbums { get; set; }
        }

        private bool _isVinylOpen = false;
        private bool _isVinylClosing = false;
        private bool _isVinylAnimating = false;
        private bool _vinylMotionRunning = false;

        // При развороте закрывающейся пластинки используем две фазы:
        // мягкое торможение с сохранением скорости и отдельный плавный возврат.
        private bool _vinylReverseBrakePhase = false;
        private bool _vinylReverseReturnPhase = false;
        private DateTime _vinylReverseBrakeStartTime;
        private double _vinylReverseBrakeDuration;
        private double _vinylReverseBrakeStartX;
        private double _vinylReverseBrakeStartVelocity;
        private double _coverReverseBrakeStartX;
        private double _coverReverseBrakeStartVelocity;

        private bool _isAlbumsMode = false;
        private bool _isSwitchingList = false;
        private bool _isAlbumTracksMode = false;

        // Поиск имеет собственный контекст и не смешивает его
        // с общими списками библиотеки.
        private bool _isSearchMode = false;
        private bool _isArtistBrowseMode = false;
        private string? _searchArtistId = null;
        private string _searchArtistName = string.Empty;
        private bool _searchShowsAlbums = false;
        private string _currentSearchQuery = string.Empty;

        private List<LibraryItem> _searchTrackResults = new();
        private List<LibraryItem> _searchAlbumResults = new();
        private double _searchTrackListOffset = 0;
        private double _searchAlbumListOffset = 0;

        private SearchOriginSnapshot? _searchOriginSnapshot;

        private bool _hasSearchAlbumReturnContext = false;
        private string? _searchAlbumReturnArtistId = null;
        private string _searchAlbumReturnArtistName = string.Empty;
        private bool _searchAlbumReturnShowsAlbums = false;
        private List<LibraryItem> _searchAlbumReturnTrackResults = new();
        private List<LibraryItem> _searchAlbumReturnAlbumResults = new();

        private bool _searchBarVisible = false;
        private bool _searchBarPinned = false;
        private bool _searchOpenedByTyping = false;
        private bool _restoreSearchOriginAfterVinylClose = false;
        private bool _searchClosingWithVinyl = false;
        private bool _suppressSearchTextChanged = false;
        private bool _searchUpdateWorkerRunning = false;
        private bool _searchUpdateRequested = false;
        private string _pendingSearchQuery = string.Empty;
        private string _lastAppliedSearchQuery = string.Empty;
        private int _searchBarAnimationVersion = 0;

        // Во время замены поисковой выдачи сохраняем только небольшой
        // визуальный фрагмент прерванного перехода. Он нужен как исходная
        // последовательность для следующего актуального запроса.
        private bool _transitionCarryOverList = false;

        private const double SearchRevealWidth = 560.0;
        private const double SearchRevealHeight = 100.0;

        // Непрерывное перенаправление поиска: сохраняем текущую скорость,
        // а новой выдаче меняем только ускорение и конечную точку движения.
        private const double SearchRetargetSpringStrength = 48.0;
        private const double SearchRetargetSpringDamping = 13.5;
        private const double SearchRetargetFadeDuration = 1.05;

        private bool _hasArtistReturnContext = false;
        private bool _artistReturnAlbumsMode = false;

        private bool _hasDisplayedVinylList = false;
        private VinylListContextSnapshot? _closedVinylListContext;

        private int _closedListFirstVisibleIndex = 0;
        private bool _hasClosedListFirstVisibleIndex = false;

        private string? _openAlbumId = null;

        private string _coverAlbumId = "reality-awaits";

        private List<LibraryItem> _currentAlbumTracks = new();

        private DateTime _vinylMotionStartTime;
        private double _vinylMotionDuration;
        private bool _vinylMotionOpening;

        private double _vinylStartX;
        private double _vinylTargetX;
        private double _vinylStartAngle;
        private double _vinylTargetAngle;

        private double _coverStartX;
        private double _coverTargetX;
        private double _coverStartProgress;

        private double _tracksListOffset = 0;
        private double _albumsListOffset = 0;

        private readonly Dictionary<string, double> _albumListOffsets =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, List<LibraryItem>> _albumTrackCatalog =
            new(StringComparer.OrdinalIgnoreCase);

        private double _scrollVelocity = 0;
        private DateTime _lastScrollTime;
        private DateTime _lastWheelTime = DateTime.MinValue;

        private const double ScrollFriction = 4.5;
        private const double ScrollMaxSpeed = 14.0;
        private const double ScrollImpulse = 5.0;

        private const double SpringStrength = 105.0;
        private const double SpringDamping = 16.0;
        private const double MaxOverscroll = 55.0;

        private const double ScrollBrakeFriction = 18.0;
        private const double ScrollBrakeStopSpeed = 8.0;

        private bool _isBrakingBeforeVinylClose = false;
        private bool _closeAfterScrollBrake = false;

        // Отдельное управляемое торможение при нажатии на сердцевину.
        // Оно плавно сводит инерцию к ближайшей строке перед сменой списка.
        private bool _isBrakingForListSwitch = false;
        private bool _isWaitingToSwitchAfterScroll = false;
        private double _listSwitchBrakeTarget = 0;

        private const double ListSwitchBrakeStrength = 110.0;
        private const double ListSwitchBrakeDamping = 21.0;
        private const double ListSwitchBrakeStopDistance = 0.35;
        private const double ListSwitchBrakeStopSpeed = 3.0;

        private const double SnapIdleDelay = 0.18;
        private const double SnapStartSpeed = 35.0;
        private const double SnapStrength = 24.0;
        private const double SnapDamping = 10.0;

        private const double BoundaryWheelPause = 0.30;
        private bool _boundarySpringTriggered = false;

        private const double ContinuationOpacity = 0.23;
        private const double IncomingStartOpacity = 0.08;

        private const int TransitionVisibleItems = 10;
        private const int TransitionItemsWithTopEdge = 10;
        private const int VisibleRows = 7;

        private const double MinTransitionDuration = 1.45;
        private const double MaxTransitionDuration = 1.90;

        private const double VinylTravelDistance = 900.0;
        private const double VinylRollRadius = 750.0;

        private const double AutoHideDelay = 0.05;
        private const double VinylMotionDuration = 0.95;
        private const double VinylReverseReturnDuration = 0.62;

        private const double CoverMotionCloseDelayRatio = 0.10;
        private const double CoverMotionOpenDelayRatio = 0.28421052631578947;
        private const double IncomingSlideDistance = 42.0;

        private const string DemoArtistId = "the-strokes";

        private bool _isSnapping = false;
        private double _snapTarget = 0;

        private bool _renderingScrollActive = false;

        private bool _windowMenuIconVisible = false;
        private bool _windowMenuDropDownVisible = false;

        private int _windowMenuIconAnimationVersion = 0;
        private int _windowMenuDropDownAnimationVersion = 0;

        private const double WindowMenuIconWidth = 58.0;
        private const double WindowMenuIconHeight = 58.0;
        private const double WindowMenuRightMargin = 32.0;
        private const double WindowMenuTopMargin = 24.0;

        private const double WindowMenuRevealWidth = 230.0;
        private const double WindowMenuRevealHeight = 224.0;

        private bool _closeRequestedDuringListSwitch = false;

        private const double ResizeBorderSize = 8.0;

        private const int WM_NCHITTEST = 0x0084;
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(
            IntPtr hWnd,
            out NativeRect lpRect);

        private readonly ObservableCollection<LibraryItem> _tracks = new();
        private readonly ObservableCollection<LibraryItem> _albums = new();

        private ItemsControl ActiveList => TrackList;


        // ------------------------------------------------------------
        // КОНСТРУКТОР
        // ------------------------------------------------------------

        public MainWindow()
        {
            InitializeComponent();
            InitializePlayback();

            _closeTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(AutoHideDelay)
            };

            _closeTimer.Tick += CloseTimer_Tick;

            _searchDebounceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(110)
            };

            _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

            Loaded += MainWindow_Loaded;

            // Однократно обновляем каталог по текущим правилам
            // до загрузки альбомов и композиций в интерфейс.
            EnsureAlbumCatalogIsCurrent();

            LoadDemoData();
            BuildAlbumTrackCatalog();

            TrackList.ItemsSource = _tracks;
        }


        // ------------------------------------------------------------
        // ОДНОКРАТНОЕ ОБНОВЛЕНИЕ КАТАЛОГА АЛЬБОМОВ
        // ------------------------------------------------------------

        private void EnsureAlbumCatalogIsCurrent()
        {
            try
            {
                string databasePath =
                    LibraryDatabase.GetDefaultDatabasePath();

                // Не создаём пустую базу, если рабочая библиотека
                // отсутствует. Обычная загрузка покажет свою ошибку.
                if (!File.Exists(databasePath))
                    return;


                int storedCatalogVersion =
                    ReadStoredAlbumCatalogVersion(
                        databasePath);


                if (storedCatalogVersion >=
                    LibraryMetadataRepository.CurrentAlbumCatalogVersion)
                {
                    return;
                }


                // Перед изменением схемы и перестроением каталога
                // создаём согласованную SQLite-копию.
                CreateAlbumCatalogBackup(databasePath);


                var database =
                    new LibraryDatabase(databasePath);

                database.Initialize();


                var metadataRepository =
                    new LibraryMetadataRepository(database);


                // Повторная проверка после инициализации базы.
                // Она защищает от повторного построения,
                // если другой экземпляр приложения уже завершил его.
                storedCatalogVersion =
                    metadataRepository.GetAlbumCatalogVersion();

                if (storedCatalogVersion >=
                    LibraryMetadataRepository.CurrentAlbumCatalogVersion)
                {
                    return;
                }


                var builder =
                    new LibraryAlbumBuilder(database);

                LibraryAlbumBuildPreview preview =
                    builder.BuildPreview();


                if (preview.SourceTrackCount > 0 &&
                    preview.CandidateAlbumCount == 0)
                {
                    throw new InvalidOperationException(
                        "Построитель не сформировал ни одного " +
                        "кандидата альбома, хотя в библиотеке есть " +
                        "композиции. Сохранение версии каталога отменено.");
                }


                if (preview.BlockedAlbumCount > 0 ||
                    preview.BlockingIssueCount > 0)
                {
                    string blockingDetails =
                        string.Join(
                            Environment.NewLine,
                            preview.Issues
                                .Where(issue => issue.IsBlocking)
                                .Take(5)
                                .Select(issue =>
                                    issue.Stage + ": " + issue.Message));


                    throw new InvalidOperationException(
                        "Перестроение каталога содержит " +
                        preview.BlockedAlbumCount +
                        " заблокированных альбомов и " +
                        preview.BlockingIssueCount +
                        " блокирующих сообщений." +
                        Environment.NewLine +
                        Environment.NewLine +
                        blockingDetails);
                }


                var catalogRepository =
                    new AlbumCatalogRepository(database);

                AlbumCatalogSaveResult saveResult =
                    catalogRepository.Save(preview);


                if (saveResult.AlbumCount !=
                    preview.CandidateAlbumCount)
                {
                    throw new InvalidOperationException(
                        "Количество сохранённых альбомов " +
                        "не совпадает с количеством кандидатов. " +
                        "Версия каталога не обновлена.");
                }


                // Версия записывается только после успешного
                // атомарного сохранения каталога.
                metadataRepository.SetAlbumCatalogVersion(
                    LibraryMetadataRepository.CurrentAlbumCatalogVersion);
            }
            catch (Exception exception)
            {
                MessageBox.Show(
                    this,
                    "Не удалось обновить каталог альбомов " +
                    "по новым правилам.\n\n" +
                    "Приложение продолжит загрузку ранее " +
                    "сохранённой библиотеки. Обновление будет " +
                    "повторено при следующем запуске.\n\n" +
                    exception.Message,
                    "Ошибка обновления каталога",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ВЕРСИИ ДО ИНИЦИАЛИЗАЦИИ СХЕМЫ
        // ------------------------------------------------------------

        private static int ReadStoredAlbumCatalogVersion(
            string databasePath)
        {
            var connectionStringBuilder =
                new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false
                };

            using SqliteConnection connection =
                new SqliteConnection(
                    connectionStringBuilder.ToString());

            connection.Open();


            int schemaVersion;

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.CommandText =
                    "PRAGMA user_version;";

                schemaVersion =
                    Convert.ToInt32(
                        command.ExecuteScalar(),
                        CultureInfo.InvariantCulture);
            }


            // До схемы v7 таблица LibraryMetadata отсутствует.
            if (schemaVersion < 7)
                return 0;


            bool metadataTableExists;

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.CommandText =
                    """
                    SELECT COUNT(*)
                    FROM sqlite_master
                    WHERE type = 'table'
                      AND name = 'LibraryMetadata';
                    """;

                metadataTableExists =
                    Convert.ToInt32(
                        command.ExecuteScalar(),
                        CultureInfo.InvariantCulture) > 0;
            }


            if (!metadataTableExists)
                return 0;


            object? result;

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.CommandText =
                    """
                    SELECT MetadataValue
                    FROM LibraryMetadata
                    WHERE MetadataKey = 'AlbumCatalogVersion'
                    LIMIT 1;
                    """;

                result =
                    command.ExecuteScalar();
            }


            if (result == null || result == DBNull.Value)
                return 0;


            string value =
                Convert.ToString(
                    result,
                    CultureInfo.InvariantCulture) ?? string.Empty;

            if (!int.TryParse(
                value,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int catalogVersion) ||
                catalogVersion < 0)
            {
                throw new InvalidDataException(
                    "В базе данных сохранена некорректная " +
                    "версия каталога альбомов.");
            }

            return catalogVersion;
        }


        // ------------------------------------------------------------
        // СОЗДАНИЕ РЕЗЕРВНОЙ КОПИИ SQLITE
        // ------------------------------------------------------------

        private static string CreateAlbumCatalogBackup(
            string databasePath)
        {
            string localAppData =
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData);

            if (string.IsNullOrWhiteSpace(localAppData))
            {
                throw new InvalidOperationException(
                    "Не удалось определить папку LocalApplicationData " +
                    "для создания резервной копии.");
            }


            string backupDirectory =
                Path.Combine(
                    localAppData,
                    "playerr",
                    "Backups");

            Directory.CreateDirectory(backupDirectory);


            string timestamp =
                DateTime.UtcNow.ToString(
                    "yyyyMMdd-HHmmss",
                    CultureInfo.InvariantCulture);

            string uniqueSuffix =
                Guid.NewGuid().ToString("N").Substring(0, 8);

            string backupFileName =
                "playerr-library-before-album-catalog-" +
                timestamp +
                "-" +
                uniqueSuffix +
                ".sqlite3";


            string backupPath =
                Path.Combine(
                    backupDirectory,
                    backupFileName);

            string temporaryBackupPath =
                backupPath + ".tmp";


            try
            {
                var sourceBuilder =
                    new SqliteConnectionStringBuilder
                    {
                        DataSource = databasePath,
                        Mode = SqliteOpenMode.ReadWrite,
                        Pooling = false
                    };

                var destinationBuilder =
                    new SqliteConnectionStringBuilder
                    {
                        DataSource = temporaryBackupPath,
                        Mode = SqliteOpenMode.ReadWriteCreate,
                        Pooling = false
                    };


                using SqliteConnection source =
                    new SqliteConnection(
                        sourceBuilder.ToString());

                using SqliteConnection destination =
                    new SqliteConnection(
                        destinationBuilder.ToString());

                source.Open();
                destination.Open();

                // SQLite Backup API создаёт согласованный снимок,
                // учитывая активный журнал WAL.
                source.BackupDatabase(destination);


                destination.Close();
                source.Close();


                File.Move(
                    temporaryBackupPath,
                    backupPath);

                return backupPath;
            }
            catch
            {
                try
                {
                    if (File.Exists(temporaryBackupPath))
                        File.Delete(temporaryBackupPath);
                }
                catch
                {
                    // Первоначальная ошибка резервного копирования
                    // важнее ошибки удаления временного файла.
                }

                throw;
            }
        }
    }
}
