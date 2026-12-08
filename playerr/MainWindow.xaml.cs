
using playerr.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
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

        private const double CoverMotionDelayRatio = 0.10;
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
        private const double WindowMenuRevealHeight = 176.0;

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

        public MainWindow()
        {
            InitializeComponent();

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

            LoadDemoData();
            BuildAlbumTrackCatalog();

            TrackList.ItemsSource = _tracks;
        }

    }
}
