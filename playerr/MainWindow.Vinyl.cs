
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
using System.Windows.Threading;

namespace playerr
{
    public partial class MainWindow
    {
        // При позднем старте выезда обложке нужна собственная длительность:
        // она продолжает плавное движение и после полного выезда пластинки.
        private const double CoverMotionOpenDuration =
            VinylMotionDuration * (1.0 - CoverMotionCloseDelayRatio);

        // Временное профилирование завершено; оставляем его код для возможного
        // повторного включения, но в обычном запуске не собираем метрики.
        private static readonly bool VinylMotionDiagnosticsEnabled = false;
        private DispatcherTimer? _vinylMotionDiagnosticsHeartbeatTimer;

        // Временный захват фактических обновлений изображения монитора
        // при первом полном открытии пластинки после запуска приложения.
        private readonly VinylDisplayCapture _vinylDisplayCapture = new();

        // Сравнительный тест: на первом открытии убрать только отрисовку
        // списка, сохранив саму пластинку и параметры её движения.
        private const bool VinylTrackListRenderIsolationTestEnabled = false;
        private bool _vinylDisplayCaptureTestAttempted;
        private bool _vinylDisplayCaptureTestHidTrackList;
        private Visibility _vinylDisplayCaptureTestPreviousTrackListVisibility;
        private bool _vinylDisplayCaptureTestPreviousTrackListHitTest;

        private bool BeginVinylDisplayCaptureTrackListIsolationTest()
        {
            if (!VinylTrackListRenderIsolationTestEnabled ||
                _vinylDisplayCaptureTestAttempted ||
                _vinylDisplayCaptureTestHidTrackList)
            {
                return false;
            }

            _vinylDisplayCaptureTestAttempted = true;

            _vinylDisplayCaptureTestPreviousTrackListVisibility =
                TrackList.Visibility;

            _vinylDisplayCaptureTestPreviousTrackListHitTest =
                TrackList.IsHitTestVisible;

            TrackList.IsHitTestVisible = false;
            TrackList.Visibility = Visibility.Hidden;
            _vinylDisplayCaptureTestHidTrackList = true;

            return true;
        }

        private void RestoreVinylDisplayCaptureTrackList()
        {
            if (!_vinylDisplayCaptureTestHidTrackList)
                return;

            TrackList.Visibility =
                _vinylDisplayCaptureTestPreviousTrackListVisibility;

            TrackList.IsHitTestVisible =
                _vinylDisplayCaptureTestPreviousTrackListHitTest;

            _vinylDisplayCaptureTestHidTrackList = false;
        }

        private void BeginVinylMotionDiagnostics(string direction)
        {
            if (!VinylMotionDiagnosticsEnabled)
                return;

            try
            {
                ArcTrackPanel? panel =
                    FindVisualChild<ArcTrackPanel>(TrackList);

                int realizedCount = 0;

                if (panel != null &&
                    panel.TryGetRealizedItemRange(
                        TrackList.Items.Count,
                        out int firstIndex,
                        out int lastIndex))
                {
                    realizedCount = lastIndex - firstIndex + 1;
                }

                VinylMotionDiagnostics.Begin(
                    direction,
                    TrackList.Items.Count,
                    realizedCount,
                    RenderCapability.Tier,
                    RenderOptions.ProcessRenderMode.ToString(),
                    _visibleArtworkPreloadWorkerRunning);

                if (_vinylMotionDiagnosticsHeartbeatTimer == null)
                {
                    _vinylMotionDiagnosticsHeartbeatTimer =
                        new DispatcherTimer(DispatcherPriority.Input)
                        {
                            Interval = TimeSpan.FromMilliseconds(33)
                        };

                    _vinylMotionDiagnosticsHeartbeatTimer.Tick +=
                        VinylMotionDiagnosticsHeartbeatTimer_Tick;
                }

                _vinylMotionDiagnosticsHeartbeatTimer.Start();
            }
            catch
            {
                // Профайлер не должен влиять на открытие или закрытие пластинки.
                _vinylMotionDiagnosticsHeartbeatTimer?.Stop();
            }
        }

        private void VinylMotionDiagnosticsHeartbeatTimer_Tick(
            object? sender,
            EventArgs e)
        {
            if (!VinylMotionDiagnostics.IsActive)
            {
                _vinylMotionDiagnosticsHeartbeatTimer?.Stop();
                return;
            }

            VinylMotionDiagnostics.RecordUiHeartbeat();
        }

        private DateTime _coverMotionStartTime;
        private double _coverMotionDuration;


        // ------------------------------------------------------------
        // ЗАПРОС ЗАКРЫТИЯ ПЛАСТИНКИ
        // ------------------------------------------------------------

        private void RequestCloseVinyl()
        {
            if (!_isVinylOpen || _isVinylClosing)
                return;

            if (_isSwitchingList || _isWaitingToSwitchAfterScroll)
            {
                _closeRequestedDuringListSwitch = true;
                return;
            }

            // Если список ещё движется, сначала плавно гасим его текущую
            // скорость без доведения до ближайшей строки. Конечная позиция
            // сохраняется после естественного торможения, и только затем
            // запускается закрытие пластинки.
            BeginScrollBrakeBeforeClose();
        }

        private void BeginScrollBrakeBeforeClose()
        {
            if (!_renderingScrollActive)
            {
                CloseVinyl();
                return;
            }

            _isBrakingBeforeVinylClose = true;
            _closeAfterScrollBrake = true;
            _isSnapping = false;
        }

        private void FinishScrollBrakeAndClose()
        {
            bool shouldClose = _closeAfterScrollBrake;
            _isBrakingBeforeVinylClose = false;
            _closeAfterScrollBrake = false;
            StopScrolling();

            if (shouldClose &&
                _isVinylOpen &&
                !_isVinylClosing &&
                !VinylPanel.IsMouseOver)
            {
                CloseVinyl();
            }
        }

        private void CancelPendingVinylClose()
        {
            _closeRequestedDuringListSwitch = false;
            _closeAfterScrollBrake = false;
            _isBrakingBeforeVinylClose = false;
        }

        // ------------------------------------------------------------
        // ОТКРЫТИЕ И ЗАКРЫТИЕ ПЛАСТИНКИ
        // ------------------------------------------------------------

        private async void Artist_Click(
            object sender,
            RoutedEventArgs e)
        {
            _closeTimer.Stop();

            if (!string.IsNullOrWhiteSpace(_currentPlaybackArtistId))
            {
                if (!_isSwitchingList)
                    CancelPendingVinylClose();

                await OpenArtistAsync(
                    _currentPlaybackArtistId,
                    _currentPlaybackArtistName,
                    showAlbums: false);
                return;
            }

            if (_isAlbumTracksMode && _hasArtistReturnContext)
            {
                if (!_isSwitchingList)
                    CancelPendingVinylClose();

                await ReturnToArtistContextAsync();
                return;
            }

            if (_isVinylClosing)
                OpenVinyl();
            else if (_isVinylOpen)
                CloseVinyl();
            else
                OpenVinyl();
        }

        private void OpenVinyl(bool restoreClosedList = false)
        {
            _closeTimer.Stop();
            CancelPendingVinylClose();

            if (_isVinylOpen && !_isVinylClosing)
                return;

            BeginVinylMotionDiagnostics("Открытие");
            long motionPreparationStarted =
                VinylMotionDiagnostics.StartOperation();

            if (restoreClosedList)
                RestoreClosedVinylListContext();
            else
                _closedVinylListContext = null;

            _restoreSearchOriginAfterVinylClose = false;
            _searchClosingWithVinyl = false;

            bool wasClosing = _isVinylClosing;

            bool startsFullyHidden =
                !_isVinylOpen &&
                !_isVinylClosing &&
                !_isVinylAnimating;

            long stopScrollingStarted =
                VinylMotionDiagnostics.StartOperation();
            try
            {
                StopScrolling();
            }
            finally
            {
                VinylMotionDiagnostics.RecordOpenStopScrolling(
                    stopScrollingStarted);
            }

            _isVinylOpen = true;

            long artworkRefreshRequestStarted =
                VinylMotionDiagnostics.StartOperation();
            try
            {
                RequestVisibleArtworkRefresh();
            }
            finally
            {
                VinylMotionDiagnostics.RecordOpenRequestArtworkRefresh(
                    artworkRefreshRequestStarted);
            }

            long hidePlaybackTimelineStarted =
                VinylMotionDiagnostics.StartOperation();
            try
            {
                SetPlaybackTimelineVisible(false, force: true);
            }
            finally
            {
                VinylMotionDiagnostics.RecordOpenHidePlaybackTimeline(
                    hidePlaybackTimelineStarted);
            }

            _isVinylClosing = false;
            _isVinylAnimating = true;

            long artworkMotionSetupStarted =
                VinylMotionDiagnostics.StartOperation();
            try
            {
                SetArtworkMotionRendering(true);
            }
            finally
            {
                VinylMotionDiagnostics.RecordOpenArtworkMotionSetup(
                    artworkMotionSetupStarted);
            }

            _hasDisplayedVinylList = true;

            long startVinylMotionStarted =
                VinylMotionDiagnostics.StartOperation();
            try
            {
                StartVinylMotion(
                    opening: true,
                    startsFullyHidden: startsFullyHidden,
                    reverseFromActiveMotion: wasClosing);
            }
            finally
            {
                VinylMotionDiagnostics.RecordOpenStartVinylMotion(
                    startVinylMotionStarted);
            }

            VinylMotionDiagnostics.RecordMotionPreparation(
                motionPreparationStarted);
        }

        private List<LibraryItem> SnapshotContextItems(
            IEnumerable<LibraryItem> items,
            bool cloneForPresentation)
        {
            return cloneForPresentation
                ? items.Select(item => CopyLibraryItem(item, true, 1.0)).ToList()
                : items.ToList();
        }


        private List<LibraryItem> SnapshotDisplayedItems(
            bool cloneForPresentation)
        {
            List<LibraryItem> displayedItems = GetDisplayedItems();

            if (!cloneForPresentation)
                return displayedItems;

            return displayedItems
                .Select(item =>
                {
                    LibraryItem copy = CopyLibraryItem(
                        item,
                        item.IsActive,
                        item.ItemOpacity);

                    // Изолированный снимок не должен удерживать миниатюры
                    // после скрытия пластинки.
                    copy.ArtworkImage = null;
                    copy.ArtworkContentHash = null;
                    return copy;
                })
                .ToList();
        }


        private void CaptureClosedVinylListContext(
            bool preserveAnimatedPresentationState)
        {
            SaveCurrentListPosition();

            // При спокойном списке достаточно сохранить состав последовательностей.
            // Исходные LibraryItem не изменяются закрытием пластинки, поэтому
            // повторное создание тысяч WPF Animatable-объектов не требуется.
            // Глубокие копии оставляем для переходов, где presentation state
            // отдельных строк ещё может изменяться.
            List<LibraryItem> searchTracks =
                SnapshotContextItems(
                    _searchTrackResults,
                    preserveAnimatedPresentationState);

            List<LibraryItem> searchAlbums =
                SnapshotContextItems(
                    _searchAlbumResults,
                    preserveAnimatedPresentationState);

            List<LibraryItem> albumTracks =
                SnapshotContextItems(
                    _currentAlbumTracks,
                    preserveAnimatedPresentationState);

            _closedVinylListContext = new VinylListContextSnapshot
            {
                AlbumsMode = _isAlbumsMode,
                AlbumTracksMode = _isAlbumTracksMode,
                AlbumId = _openAlbumId,

                IsSearchMode = _isSearchMode,
                IsArtistBrowseMode = _isArtistBrowseMode,
                SearchArtistId = _searchArtistId,
                SearchArtistName = _searchArtistName,
                SearchShowsAlbums = _searchShowsAlbums,

                SearchTrackResults = searchTracks,
                SearchAlbumResults = searchAlbums,
                CurrentAlbumTracks = albumTracks,

                HasArtistReturnContext = _hasArtistReturnContext,
                ArtistReturnAlbumsMode = _artistReturnAlbumsMode,

                HasSearchAlbumReturnContext = _hasSearchAlbumReturnContext,
                SearchAlbumReturnArtistId = _searchAlbumReturnArtistId,
                SearchAlbumReturnArtistName = _searchAlbumReturnArtistName,
                SearchAlbumReturnShowsAlbums = _searchAlbumReturnShowsAlbums,
                SearchAlbumReturnTrackResults =
                    SnapshotContextItems(
                        _searchAlbumReturnTrackResults,
                        preserveAnimatedPresentationState),
                SearchAlbumReturnAlbumResults =
                    SnapshotContextItems(
                        _searchAlbumReturnAlbumResults,
                        preserveAnimatedPresentationState),

                SearchOrigin = CloneSearchOriginSnapshot(
                    _searchOriginSnapshot,
                    preserveAnimatedPresentationState),

                CurrentSearchQuery = _currentSearchQuery,
                PendingSearchQuery = _pendingSearchQuery,
                LastAppliedSearchQuery = _lastAppliedSearchQuery,

                DisplayedSequence =
                    SnapshotDisplayedItems(
                        preserveAnimatedPresentationState),
                TransitionCarryOverList = _transitionCarryOverList,

                ActiveOffset = GetCurrentStoredOffset(),
                TracksListOffset = _tracksListOffset,
                AlbumsListOffset = _albumsListOffset,
                SearchTrackListOffset = _searchTrackListOffset,
                SearchAlbumListOffset = _searchAlbumListOffset,
                AlbumListOffsets =
                    new Dictionary<string, double>(
                        _albumListOffsets,
                        StringComparer.OrdinalIgnoreCase)
            };
        }


        private SearchOriginSnapshot? CloneSearchOriginSnapshot(
            SearchOriginSnapshot? source,
            bool cloneForPresentation)
        {
            if (source == null)
                return null;

            return new SearchOriginSnapshot
            {
                Items = SnapshotContextItems(
                    source.Items,
                    cloneForPresentation),
                AlbumsMode = source.AlbumsMode,
                AlbumTracksMode = source.AlbumTracksMode,
                AlbumId = source.AlbumId,
                HasArtistReturnContext = source.HasArtistReturnContext,
                ArtistReturnAlbumsMode = source.ArtistReturnAlbumsMode,
                HasSearchAlbumReturnContext = source.HasSearchAlbumReturnContext,
                SearchAlbumReturnArtistId = source.SearchAlbumReturnArtistId,
                SearchAlbumReturnArtistName = source.SearchAlbumReturnArtistName,
                SearchAlbumReturnShowsAlbums = source.SearchAlbumReturnShowsAlbums,
                SearchAlbumReturnTrackResults =
                    SnapshotContextItems(
                        source.SearchAlbumReturnTrackResults,
                        cloneForPresentation),
                SearchAlbumReturnAlbumResults =
                    SnapshotContextItems(
                        source.SearchAlbumReturnAlbumResults,
                        cloneForPresentation)
            };
        }


        private void RestoreClosedVinylListContext()
        {
            VinylListContextSnapshot? snapshot =
                _closedVinylListContext;

            if (snapshot == null)
                return;

            _closedVinylListContext = null;

            _tracksListOffset = snapshot.TracksListOffset;
            _albumsListOffset = snapshot.AlbumsListOffset;
            _searchTrackListOffset = snapshot.SearchTrackListOffset;
            _searchAlbumListOffset = snapshot.SearchAlbumListOffset;

            _albumListOffsets.Clear();
            foreach (var offset in snapshot.AlbumListOffsets)
                _albumListOffsets[offset.Key] = offset.Value;

            _searchTrackResults = snapshot.SearchTrackResults;
            _searchAlbumResults = snapshot.SearchAlbumResults;
            _currentAlbumTracks = snapshot.CurrentAlbumTracks;

            _isSearchMode = snapshot.IsSearchMode;
            _isArtistBrowseMode = snapshot.IsArtistBrowseMode;
            _searchArtistId = snapshot.SearchArtistId;
            _searchArtistName = snapshot.SearchArtistName;
            _searchShowsAlbums = snapshot.SearchShowsAlbums;

            _isAlbumsMode = snapshot.AlbumsMode;
            _isAlbumTracksMode = snapshot.AlbumTracksMode;
            _openAlbumId = snapshot.AlbumId;

            _hasArtistReturnContext = snapshot.HasArtistReturnContext;
            _artistReturnAlbumsMode = snapshot.ArtistReturnAlbumsMode;

            _hasSearchAlbumReturnContext =
                snapshot.HasSearchAlbumReturnContext;
            _searchAlbumReturnArtistId =
                snapshot.SearchAlbumReturnArtistId;
            _searchAlbumReturnArtistName =
                snapshot.SearchAlbumReturnArtistName;
            _searchAlbumReturnShowsAlbums =
                snapshot.SearchAlbumReturnShowsAlbums;
            _searchAlbumReturnTrackResults =
                snapshot.SearchAlbumReturnTrackResults;
            _searchAlbumReturnAlbumResults =
                snapshot.SearchAlbumReturnAlbumResults;

            _searchOriginSnapshot = snapshot.SearchOrigin;

            _currentSearchQuery = snapshot.CurrentSearchQuery;
            _pendingSearchQuery = snapshot.PendingSearchQuery;
            _lastAppliedSearchQuery = snapshot.LastAppliedSearchQuery;

            _transitionCarryOverList = snapshot.TransitionCarryOverList;

            IList<LibraryItem> targetItems;

            if (_isSearchMode)
            {
                targetItems = _searchShowsAlbums
                    ? _searchAlbumResults
                    : _searchTrackResults;

                _isAlbumsMode = false;
                _isAlbumTracksMode = false;
                _openAlbumId = null;
                _currentAlbumTracks = new List<LibraryItem>();
            }
            else if (_isAlbumTracksMode)
            {
                targetItems = _currentAlbumTracks;
                _isAlbumsMode = false;
            }
            else
            {
                targetItems = _isAlbumsMode
                    ? _albums
                    : _tracks;

                _isAlbumTracksMode = false;
                _openAlbumId = null;
                _currentAlbumTracks = new List<LibraryItem>();
            }

            if (targetItems.Count == 0)
                return;

            // Возвращаем именно сохранённую визуальную последовательность.
            // Повторно собирать её через ApplyListImmediately нельзя:
            // тогда прежний хвост может быть ошибочно взят из уже изменённого
            // списка и продублировать активные строки вместо продолжения артиста.
            IList<LibraryItem> restoredSequence =
                snapshot.DisplayedSequence.Count > 0
                    ? snapshot.DisplayedSequence
                    : targetItems;

            // Если последовательность и так осталась прежней, не переназначаем
            // ItemsSource: это вызвало бы Reset и повторную реализацию строк.
            bool sameSequence =
                TrackList.Items.Count == restoredSequence.Count;

            if (sameSequence)
            {
                for (int i = 0; i < restoredSequence.Count; i++)
                {
                    if (!ReferenceEquals(
                        TrackList.Items[i],
                        restoredSequence[i]))
                    {
                        sameSequence = false;
                        break;
                    }
                }
            }

            if (!sameSequence)
                TrackList.ItemsSource = restoredSequence;

            // ItemsSource обновляет ItemsControl и инвалидирует layout панели
            // синхронно. Принудительный UpdateLayout здесь не нужен:
            // смещение можно восстановить сразу, а WPF измерит и разместит
            // новый виртуализированный диапазон перед следующим кадром.
            ArcTrackPanel? panel =
                FindVisualChild<ArcTrackPanel>(TrackList);

            if (panel != null)
            {
                panel.BeginAnimation(
                    ArcTrackPanel.VerticalOffsetProperty,
                    null);

                double restoredOffset =
                    ClampListOffset(
                        snapshot.ActiveOffset,
                        GetCurrentActiveItemCount(),
                        panel);

                panel.VerticalOffset = restoredOffset;
                StoreCurrentListOffset(restoredOffset);
            }

            // SetListContext сбрасывает возвратный контекст для нового
            // поискового списка. Здесь возвращаем именно те связи,
            // которые существовали до закрытия пластинки.
            _hasArtistReturnContext = snapshot.HasArtistReturnContext;
            _artistReturnAlbumsMode = snapshot.ArtistReturnAlbumsMode;

            _hasSearchAlbumReturnContext =
                snapshot.HasSearchAlbumReturnContext;
            _searchAlbumReturnArtistId =
                snapshot.SearchAlbumReturnArtistId;
            _searchAlbumReturnArtistName =
                snapshot.SearchAlbumReturnArtistName;
            _searchAlbumReturnShowsAlbums =
                snapshot.SearchAlbumReturnShowsAlbums;
            _searchAlbumReturnTrackResults =
                snapshot.SearchAlbumReturnTrackResults;
            _searchAlbumReturnAlbumResults =
                snapshot.SearchAlbumReturnAlbumResults;

            _searchOriginSnapshot = snapshot.SearchOrigin;
            _isArtistBrowseMode = snapshot.IsArtistBrowseMode;
            CenterButtonText.Text = GetCenterButtonLabel();
        }


        private int GetFirstVisibleRealizedItemIndex(
            ArcTrackPanel panel,
            int itemCount)
        {
            if (itemCount <= 0 ||
                Content is not FrameworkElement root ||
                root.ActualWidth <= 0 ||
                root.ActualHeight <= 0)
            {
                return 0;
            }

            // ArcTrackPanel рассчитывает ограниченный диапазон строк,
            // который должен быть реализован для текущего VerticalOffset.
            // Проверяем только его, а не все элементы библиотеки.
            if (!panel.TryGetRealizedItemRange(
                itemCount,
                out int firstIndex,
                out int lastIndex))
            {
                return 0;
            }

            var generator = TrackList.ItemContainerGenerator;

            for (int i = firstIndex; i <= lastIndex; i++)
            {
                if (TrackList.Items[i] is not LibraryItem item)
                    continue;

                if (generator.ContainerFromIndex(i)
                    is not FrameworkElement container)
                {
                    continue;
                }

                TextBlock? titleBlock =
                    FindTitleTextBlock(
                        container,
                        item.Title);

                if (titleBlock == null ||
                    !titleBlock.IsVisible ||
                    titleBlock.ActualWidth <= 0 ||
                    titleBlock.ActualHeight <= 0)
                {
                    continue;
                }

                if (IsTitleActuallyVisible(titleBlock, root))
                    return i;
            }

            return 0;
        }


        private void CloseVinyl(bool duringListTransition = false)
        {
            _closeTimer.Stop();

            if ((!_isVinylOpen && !_isVinylAnimating) ||
                _isVinylClosing)
            {
                return;
            }

            BeginVinylMotionDiagnostics("Закрытие");
            long motionPreparationStarted =
                VinylMotionDiagnostics.StartOperation();

            // Сохраняем именно тот список и тот режим, которые пользователь
            // видел в момент закрытия. Это не зависит от того, является ли
            // список общей библиотекой, альбомом, артистом или поиском.
            CaptureClosedVinylListContext(
                preserveAnimatedPresentationState:
                    duringListTransition ||
                    _isSwitchingList ||
                    _transitionCarryOverList);

            // Поисковая строка является частью открытой поисковой пластинки.
            // Поэтому при любом закрытии такой пластинки скрываем строку,
            // очищаем запрос и после анимации возвращаем прежний список.
            // Просмотр исполнителя — самостоятельный контекст списка,
            // а не временная поисковая выдача. При закрытии пластинки
            // сохраняем его, чтобы левое наведение открыло тот же список.
            bool hasSearchSession =
                !_isArtistBrowseMode &&
                (_isSearchMode ||
                 _searchOriginSnapshot != null ||
                 _searchOpenedByTyping ||
                 _searchBarVisible ||
                 _searchBarPinned ||
                 !string.IsNullOrWhiteSpace(SearchTextBox.Text));

            if (hasSearchSession)
            {
                _searchOpenedByTyping = false;
                _searchBarPinned = false;
                _searchDebounceTimer.Stop();

                _suppressSearchTextChanged = true;
                SearchTextBox.Clear();
                _suppressSearchTextChanged = false;
                SearchPlaceholder.Visibility = Visibility.Visible;

                _pendingSearchQuery = string.Empty;
                _lastAppliedSearchQuery = string.Empty;
                _restoreSearchOriginAfterVinylClose =
                    _searchOriginSnapshot != null;
                _searchClosingWithVinyl = true;

                HideSearchBarForVinylClose();
            }

            bool reverseFromActiveMotion = _vinylMotionRunning;
            _closeRequestedDuringListSwitch = false;

            if (!duringListTransition)
            {
                StopScrolling();

                var panel = FindVisualChild<ArcTrackPanel>(TrackList);

                if (panel != null)
                {
                    _closedListFirstVisibleIndex =
                        GetFirstVisibleRealizedItemIndex(
                            panel,
                            TrackList.Items.Count);

                    _hasClosedListFirstVisibleIndex = true;

                    double offset =
                        ClampListOffset(
                            panel.VerticalOffset,
                            GetCurrentActiveItemCount(),
                            panel);

                    panel.VerticalOffset = offset;
                    StoreCurrentListOffset(offset);
                }
            }
            else
            {
                StopScrolling();
            }

            _isBrakingBeforeVinylClose = false;
            _closeAfterScrollBrake = false;
            _isVinylOpen = false;
            _isVinylClosing = true;
            _isVinylAnimating = true;
            SetArtworkMotionRendering(true);

            StartVinylMotion(
                opening: false,
                startsFullyHidden: false,
                reverseFromActiveMotion: reverseFromActiveMotion);

            VinylMotionDiagnostics.RecordMotionPreparation(
                motionPreparationStarted);
        }

        private static double GetRotationAngleForPosition(double x)
        {
            return x * 180.0 /
                   (Math.PI * VinylRollRadius);
        }

        private void StartVinylDisplayCapture(
            bool trackListHiddenForIsolationTest)
        {
            if (MainRootGrid == null ||
                VinylPanel == null ||
                MainRootGrid.ActualWidth <= 0 ||
                MainRootGrid.ActualHeight <= 0)
            {
                _vinylDisplayCapture.StartFirstOpening(
                    0, 0, 0, 0,
                    "WPF-геометрия окна ещё не готова.",
                    trackListHiddenForIsolationTest:
                        trackListHiddenForIsolationTest);
                return;
            }

            Rect captureBounds;

            try
            {
                Rect currentPanelBounds =
                    VinylPanel.TransformToAncestor(MainRootGrid)
                        .TransformBounds(
                            new Rect(
                                0,
                                0,
                                VinylPanel.ActualWidth,
                                VinylPanel.ActualHeight));

                Rect finalPanelBounds = currentPanelBounds;
                finalPanelBounds.Offset(
                    _vinylTargetX - VinylTransform.X,
                    0);

                captureBounds =
                    Rect.Union(currentPanelBounds, finalPanelBounds);

                captureBounds.Intersect(
                    new Rect(
                        0,
                        0,
                        MainRootGrid.ActualWidth,
                        MainRootGrid.ActualHeight));

                if (captureBounds.IsEmpty ||
                    captureBounds.Width <= 0 ||
                    captureBounds.Height <= 0)
                {
                    throw new InvalidOperationException(
                        "Не удалось определить видимую область движения пластинки.");
                }
            }
            catch
            {
                // Резервная область ограничена левой частью окна, чтобы
                // диагностическая запись не захватывала весь рабочий стол.
                captureBounds = new Rect(
                    0,
                    0,
                    Math.Min(700.0, MainRootGrid.ActualWidth),
                    MainRootGrid.ActualHeight);
            }

            try
            {
                Point screenTopLeft =
                    MainRootGrid.PointToScreen(captureBounds.TopLeft);

                Point screenBottomRight =
                    MainRootGrid.PointToScreen(captureBounds.BottomRight);

                int left = (int)Math.Floor(screenTopLeft.X);
                int top = (int)Math.Floor(screenTopLeft.Y);
                int right = (int)Math.Ceiling(screenBottomRight.X);
                int bottom = (int)Math.Ceiling(screenBottomRight.Y);

                _vinylDisplayCapture.StartFirstOpening(
                    left,
                    top,
                    right - left,
                    bottom - top,
                    trackListHiddenForIsolationTest:
                        trackListHiddenForIsolationTest);
            }
            catch (Exception exception)
            {
                _vinylDisplayCapture.StartFirstOpening(
                    0, 0, 0, 0,
                    exception.ToString(),
                    trackListHiddenForIsolationTest:
                        trackListHiddenForIsolationTest);
            }
        }

        private void StopVinylMotion()
        {
            if (!_vinylMotionRunning)
                return;

            CompositionTarget.Rendering -= VinylMotion_Rendering;
            _vinylMotionRunning = false;
            _vinylReverseBrakePhase = false;
            _vinylReverseReturnPhase = false;
        }

        private void GetCurrentVinylMotionVelocities(
            out double vinylVelocity,
            out double coverVelocity)
        {
            vinylVelocity = 0;
            coverVelocity = 0;

            if (!_vinylMotionRunning)
                return;

            if (_vinylReverseBrakePhase)
            {
                double u = Math.Max(
                    0,
                    Math.Min(
                        1,
                        (DateTime.UtcNow - _vinylReverseBrakeStartTime).TotalSeconds /
                        Math.Max(0.001, _vinylReverseBrakeDuration)));

                double factor = 1.0 - 3.0 * u * u + 2.0 * u * u * u;

                vinylVelocity = _vinylReverseBrakeStartVelocity * factor;
                coverVelocity = _coverReverseBrakeStartVelocity * factor;
                return;
            }

            double elapsed =
                (DateTime.UtcNow - _vinylMotionStartTime).TotalSeconds;

            double progress = Math.Max(
                0,
                Math.Min(
                    1,
                    elapsed / Math.Max(0.001, _vinylMotionDuration)));

            if (_vinylReverseReturnPhase)
            {
                double derivative =
                    6.0 * progress * (1.0 - progress) /
                    Math.Max(0.001, _vinylMotionDuration);

                vinylVelocity =
                    (_vinylTargetX - _vinylStartX) * derivative;

                coverVelocity =
                    (_coverTargetX - _coverStartX) * derivative;

                return;
            }

            double vinylEaseDerivative = _vinylMotionOpening
                ? 3.0 * Math.Pow(1.0 - progress, 2.0)
                : 3.0 * progress * progress;

            vinylVelocity =
                (_vinylTargetX - _vinylStartX) *
                vinylEaseDerivative /
                Math.Max(0.001, _vinylMotionDuration);

            double coverElapsed =
                (DateTime.UtcNow - _coverMotionStartTime).TotalSeconds;

            double coverProgress = Math.Max(
                0,
                Math.Min(
                    1,
                    coverElapsed /
                    Math.Max(0.001, _coverMotionDuration)));

            double coverEaseDerivative = _vinylMotionOpening
                ? 630.0 *
                  coverProgress * coverProgress *
                  coverProgress * coverProgress *
                  (1.0 - coverProgress) *
                  (1.0 - coverProgress) *
                  (1.0 - coverProgress) *
                  (1.0 - coverProgress)
                : 4.0 * Math.Pow(1.0 - coverProgress, 3.0);

            coverVelocity =
                (_coverTargetX - _coverStartX) *
                coverEaseDerivative /
                Math.Max(0.001, _coverMotionDuration);
        }

        private void StartVinylMotion(
            bool opening,
            bool startsFullyHidden,
            bool reverseFromActiveMotion)
        {
            double currentX = VinylTransform.X;
            double currentAngle = VinylRotation.Angle;
            double currentCoverX = CoverTransform.X;

            double inheritedVinylVelocity = 0;
            double inheritedCoverVelocity = 0;

            if (reverseFromActiveMotion && _vinylMotionRunning)
            {
                GetCurrentVinylMotionVelocities(
                    out inheritedVinylVelocity,
                    out inheritedCoverVelocity);
            }

            StopVinylMotion();

            long panelLookupStarted =
                VinylMotionDiagnostics.StartOperation();
            var panel = FindVisualChild<ArcTrackPanel>(TrackList);
            VinylMotionDiagnostics.RecordStartMotionPanelLookup(
                panelLookupStarted);

            long panelPreparationStarted =
                VinylMotionDiagnostics.StartOperation();
            if (opening && startsFullyHidden && panel != null)
            {
                double savedOffset =
                    ClampListOffset(
                        GetCurrentStoredOffset(),
                        GetCurrentActiveItemCount(),
                        panel);

                panel.BeginAnimation(
                    ArcTrackPanel.VerticalOffsetProperty,
                    null);

                panel.VerticalOffset = savedOffset;

                // При первом открытии явно запрашиваем измерение панели.
                // Это нужно, если сохранённое смещение совпадает с текущим
                // и изменение VerticalOffset не вызывает обновление диапазона.
                panel.InvalidateMeasure();
            }
            VinylMotionDiagnostics.RecordStartMotionPanelPreparation(
                panelPreparationStarted);

            long motionStateSetupStarted =
                VinylMotionDiagnostics.StartOperation();
            double targetX = opening
                ? 0
                : -VinylTravelDistance;

            double targetAngle =
                GetRotationAngleForPosition(targetX);

            _vinylMotionOpening = opening;
            _vinylMotionDuration = VinylMotionDuration;
            _vinylMotionStartTime = DateTime.UtcNow;

            VinylMotionDiagnostics.RecordVisualMotionStart(
                currentX,
                currentAngle,
                currentCoverX);

            _vinylStartX = currentX;
            _vinylTargetX = targetX;
            _vinylStartAngle = currentAngle;
            _vinylTargetAngle = targetAngle;
            _coverStartX = currentCoverX;
            _coverTargetX = opening ? -65 : 0;

            // При развороте обложка тоже участвует в фазе торможения
            // с её собственной фактической скоростью.
            _coverStartProgress =
                reverseFromActiveMotion
                    ? 0
                    : opening
                        ? CoverMotionOpenDelayRatio
                        : CoverMotionCloseDelayRatio;

            // Время старта обложки привязано к анимации пластинки,
            // но её движение больше не обязано закончиться вместе с винилом.
            _coverMotionStartTime =
                _vinylMotionStartTime.AddSeconds(
                    _vinylMotionDuration * _coverStartProgress);

            _coverMotionDuration = opening
                ? CoverMotionOpenDuration
                : _vinylMotionDuration * (1.0 - _coverStartProgress);

            _vinylReverseBrakePhase = reverseFromActiveMotion;
            _vinylReverseReturnPhase = false;

            if (reverseFromActiveMotion)
            {
                _vinylReverseBrakeStartTime = DateTime.UtcNow;
                _vinylReverseBrakeStartX = currentX;
                _vinylReverseBrakeStartVelocity = inheritedVinylVelocity;
                _coverReverseBrakeStartX = currentCoverX;
                _coverReverseBrakeStartVelocity = inheritedCoverVelocity;

                double strongestVelocity = Math.Max(
                    Math.Abs(inheritedVinylVelocity),
                    Math.Abs(inheritedCoverVelocity));

                _vinylReverseBrakeDuration = Math.Max(
                    0.07,
                    Math.Min(0.22, strongestVelocity / 7000.0));

                // Ограничиваем торможение оставшимся расстоянием до края
                // в направлении текущего движения, не позволяя объектам
                // продолжать заметное движение за конечную точку.
                if (Math.Abs(inheritedVinylVelocity) > 0.5)
                {
                    double remainingVinylTravel = inheritedVinylVelocity < 0
                        ? Math.Max(0, currentX + VinylTravelDistance)
                        : Math.Max(0, -currentX);

                    double maximumBrakeDuration =
                        2.0 * remainingVinylTravel /
                        Math.Abs(inheritedVinylVelocity);

                    if (maximumBrakeDuration > 0)
                    {
                        _vinylReverseBrakeDuration = Math.Min(
                            _vinylReverseBrakeDuration,
                            Math.Max(0.045, maximumBrakeDuration));
                    }
                }

                if (Math.Abs(inheritedCoverVelocity) > 0.5)
                {
                    double remainingCoverTravel = inheritedCoverVelocity < 0
                        ? Math.Max(0, currentCoverX + 65.0)
                        : Math.Max(0, -currentCoverX);

                    double maximumCoverBrakeDuration =
                        2.0 * remainingCoverTravel /
                        Math.Abs(inheritedCoverVelocity);

                    if (maximumCoverBrakeDuration > 0)
                    {
                        _vinylReverseBrakeDuration = Math.Min(
                            _vinylReverseBrakeDuration,
                            Math.Max(0.045, maximumCoverBrakeDuration));
                    }
                }
            }

            VinylMotionDiagnostics.RecordStartMotionStateSetup(
                motionStateSetupStarted);

            _vinylMotionRunning = true;

            if (opening && startsFullyHidden)
            {
                bool trackListHiddenForIsolationTest =
                    BeginVinylDisplayCaptureTrackListIsolationTest();

                StartVinylDisplayCapture(
                    trackListHiddenForIsolationTest);
            }

            long renderingSubscriptionStarted =
                VinylMotionDiagnostics.StartOperation();
            CompositionTarget.Rendering += VinylMotion_Rendering;
            VinylMotionDiagnostics.RecordStartMotionRenderingSubscription(
                renderingSubscriptionStarted);
        }

        private void VinylMotion_Rendering(
            object? sender,
            EventArgs e)
        {
            TimeSpan? renderingTime =
                e is RenderingEventArgs renderingArgs
                    ? renderingArgs.RenderingTime
                    : null;

            long displayCaptureFrameStarted =
                _vinylDisplayCapture.BeginWpfRenderingFrame();

            long diagnosticFrame =
                VinylMotionDiagnostics.FrameStarted(renderingTime);

            try
            {
                VinylMotion_RenderingCore(sender, e);
            }
            finally
            {
                _vinylDisplayCapture.CompleteWpfRenderingFrame(
                    displayCaptureFrameStarted,
                    renderingTime?.Ticks ?? -1,
                    VinylTransform.X,
                    VinylRotation.Angle,
                    CoverTransform.X);

                VinylMotionDiagnostics.FrameFinished(
                    diagnosticFrame,
                    VinylTransform.X,
                    VinylRotation.Angle,
                    CoverTransform.X);
            }
        }


        private void VinylMotion_RenderingCore(
            object? sender,
            EventArgs e)
        {
            if (!_vinylMotionRunning)
                return;

            if (_vinylReverseBrakePhase)
            {
                double brakeElapsed =
                    (DateTime.UtcNow - _vinylReverseBrakeStartTime).TotalSeconds;

                double u = Math.Max(
                    0,
                    Math.Min(1, brakeElapsed / _vinylReverseBrakeDuration));

                // Интеграл плавного закона скорости:
                // скорость начинается с исходной и мягко падает до нуля.
                // В начале и конце торможения ускорение также равно нулю.
                double displacementFactor =
                    u - (u * u * u) + (0.5 * u * u * u * u);

                double velocityFactor =
                    1.0 - 3.0 * u * u + 2.0 * u * u * u;

                VinylTransform.X =
                    _vinylReverseBrakeStartX +
                    _vinylReverseBrakeStartVelocity *
                    _vinylReverseBrakeDuration * displacementFactor;

                CoverTransform.X =
                    _coverReverseBrakeStartX +
                    _coverReverseBrakeStartVelocity *
                    _vinylReverseBrakeDuration * displacementFactor;

                VinylRotation.Angle =
                    GetRotationAngleForPosition(VinylTransform.X);

                if (u >= 1.0)
                {
                    // Конец торможения — точка нулевой скорости. Отсюда
                    // начинается отдельный плавный возврат без рывка.
                    _vinylReverseBrakePhase = false;
                    _vinylReverseReturnPhase = true;
                    _vinylMotionStartTime = DateTime.UtcNow;
                    _vinylMotionDuration = VinylReverseReturnDuration;

                    _vinylStartX = VinylTransform.X;
                    _vinylStartAngle = VinylRotation.Angle;
                    _coverStartX = CoverTransform.X;

                    _vinylTargetX = _vinylMotionOpening
                        ? 0
                        : -VinylTravelDistance;

                    _vinylTargetAngle =
                        GetRotationAngleForPosition(_vinylTargetX);

                    _coverTargetX = _vinylMotionOpening ? -65 : 0;
                }

                return;
            }

            if (_vinylReverseReturnPhase)
            {
                double returnElapsed =
                    (DateTime.UtcNow - _vinylMotionStartTime).TotalSeconds;

                double p = Math.Max(
                    0,
                    Math.Min(1, returnElapsed / _vinylMotionDuration));

                // Smoothstep имеет нулевую скорость в начале и конце.
                // Поэтому пластинка сначала полностью гасит уход влево,
                // а затем мягко разгоняется вправо.
                double easedReturn = p * p * (3.0 - 2.0 * p);

                VinylTransform.X =
                    _vinylStartX +
                    (_vinylTargetX - _vinylStartX) * easedReturn;

                VinylRotation.Angle =
                    _vinylStartAngle +
                    (_vinylTargetAngle - _vinylStartAngle) * easedReturn;

                CoverTransform.X =
                    _coverStartX +
                    (_coverTargetX - _coverStartX) * easedReturn;

                if (p >= 1.0)
                {
                    VinylTransform.X = _vinylTargetX;
                    VinylRotation.Angle = _vinylTargetAngle;
                    CoverTransform.X = _coverTargetX;
                    CompleteVinylMotion();
                }

                return;
            }

            double elapsed =
                (DateTime.UtcNow - _vinylMotionStartTime).TotalSeconds;

            double rawProgress =
                Math.Max(
                    0,
                    Math.Min(
                        1,
                        elapsed / _vinylMotionDuration));

            double easedProgress =
                _vinylMotionOpening
                    ? 1.0 - Math.Pow(1.0 - rawProgress, 3.0)
                    : rawProgress * rawProgress * rawProgress;

            VinylTransform.X =
                _vinylStartX +
                (_vinylTargetX - _vinylStartX) * easedProgress;

            VinylRotation.Angle =
                _vinylStartAngle +
                (_vinylTargetAngle - _vinylStartAngle) * easedProgress;

            double coverElapsed =
                (DateTime.UtcNow - _coverMotionStartTime).TotalSeconds;

            double coverProgress = Math.Max(
                0,
                Math.Min(
                    1,
                    coverElapsed /
                    Math.Max(0.001, _coverMotionDuration)));

            double coverEased =
                _vinylMotionOpening
                    ? coverProgress * coverProgress *
                      coverProgress * coverProgress *
                      coverProgress *
                      (126.0 - 420.0 * coverProgress +
                       540.0 * coverProgress * coverProgress -
                       315.0 * coverProgress * coverProgress *
                       coverProgress +
                       70.0 * coverProgress * coverProgress *
                       coverProgress * coverProgress)
                    : 1.0 - Math.Pow(1.0 - coverProgress, 4.0);

            CoverTransform.X =
                _coverStartX +
                (_coverTargetX - _coverStartX) * coverEased;

            if (rawProgress >= 1.0)
            {
                VinylTransform.X = _vinylTargetX;
                VinylRotation.Angle = _vinylTargetAngle;
            }

            // При открытии обложка может завершать движение уже после того,
            // как пластинка полностью выехала. Не останавливаем Rendering раньше.
            if (rawProgress >= 1.0 && coverProgress >= 1.0)
            {
                CoverTransform.X = _coverTargetX;
                CompleteVinylMotion();
            }
        }

        private void CompleteVinylMotion()
        {
            _vinylDisplayCapture.StopAfterMotion();
            RestoreVinylDisplayCaptureTrackList();
            StopVinylMotion();
            _isVinylAnimating = false;
            _isVinylOpen = _vinylMotionOpening;
            _isVinylClosing = false;
            SetArtworkMotionRendering(
                _renderingScrollActive || _isSwitchingList);

            if (_vinylMotionOpening)
            {
                RequestVisibleArtworkRefresh();

                // Автоскрытие запускается только после завершения выезда,
                // а не пока пластинка ещё приближается к курсору.
                if (!VinylPanel.IsMouseOver &&
                    !IsPointerInSearchRevealZone() &&
                    !IsPointerInLeftRevealZone() &&
                    !SearchPanel.IsMouseOver &&
                    !SearchTextBox.IsKeyboardFocusWithin &&
                    !IsPointerOverAlbumCoverInteractionArea() &&
                    !_closeTimer.IsEnabled)
                {
                    _closeTimer.Interval = TimeSpan.FromSeconds(AutoHideDelay);
                    _closeTimer.Start();
                }
            }
            else
            {
                // Сохраняем миниатюры текущего диапазона строк.
                // Благодаря этому при следующем открытии пластинки они
                // уже готовы; при прокрутке старые строки всё равно
                // освобождаются по мере выхода из диапазона виртуализации.
                RequestVisibleArtworkRefresh();

                // После закрытия винила линия показывается только в том
                // случае, если курсор действительно находится у нижнего края.
                UpdatePlaybackTimelineReveal(Mouse.GetPosition(this));

                if (_restoreSearchOriginAfterVinylClose)
                {
                    _restoreSearchOriginAfterVinylClose = false;
                    RestoreSearchOriginImmediately();
                }
                else
                {
                    _searchClosingWithVinyl = false;
                }
            }

            VinylMotionDiagnostics.MarkCompleted(
                _visibleArtworkPreloadWorkerRunning);
        }

        // ------------------------------------------------------------
        // АВТОСКРЫТИЕ
        // ------------------------------------------------------------

        private void VinylPanel_MouseEnter(
            object sender,
            MouseEventArgs e)
        {
            _closeTimer.Stop();
            CancelPendingVinylClose();

            if (_isVinylClosing)
                OpenVinyl();
        }

        private void VinylPanel_MouseLeave(
            object sender,
            MouseEventArgs e)
        {
            if (_isVinylOpen &&
                !_isVinylClosing &&
                !_isVinylAnimating)
            {
                _closeTimer.Stop();

                if (!IsPointerInSearchRevealZone() &&
                    !IsPointerInLeftRevealZone() &&
                    !SearchPanel.IsMouseOver &&
                    !SearchTextBox.IsKeyboardFocusWithin &&
                    !IsPointerOverAlbumCoverInteractionArea())
                {
                    _closeTimer.Interval = TimeSpan.FromSeconds(AutoHideDelay);
                    _closeTimer.Start();
                }
            }
        }

        private void CloseTimer_Tick(
            object? sender,
            EventArgs e)
        {
            _closeTimer.Stop();

            if (IsPointerInSearchRevealZone() ||
                IsPointerInLeftRevealZone() ||
                SearchPanel.IsMouseOver ||
                SearchTextBox.IsKeyboardFocusWithin ||
                IsPointerOverAlbumCoverInteractionArea())
            {
                return;
            }

            if (!_isVinylOpen ||
                _isVinylClosing ||
                _isVinylAnimating ||
                VinylPanel.IsMouseOver)
            {
                return;
            }

            _closeTimer.Interval = TimeSpan.FromSeconds(AutoHideDelay);
            RequestCloseVinyl();
        }
    }
}
