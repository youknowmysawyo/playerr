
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
    public partial class MainWindow
    {
        // ------------------------------------------------------------
        // ПЕРЕКЛЮЧЕНИЕ СПИСКОВ
        // ------------------------------------------------------------

        private async void VinylCenter_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_isSwitchingList ||
                _isWaitingToSwitchAfterScroll ||
                _transitionCarryOverList ||
                _isVinylAnimating)
            {
                return;
            }

            // На главной странице сердцевина сразу открывает альбомы
            // исполнителя текущей композиции. Внутри его поискового
            // контекста сохраняется привычное переключение режимов.
            bool searchIsForCurrentPlaybackArtist =
                _isSearchMode &&
                !string.IsNullOrWhiteSpace(_currentPlaybackArtistId) &&
                string.Equals(
                    _searchArtistId,
                    _currentPlaybackArtistId,
                    StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(_currentPlaybackArtistId) &&
                !searchIsForCurrentPlaybackArtist)
            {
                await OpenArtistAsync(
                    _currentPlaybackArtistId,
                    _currentPlaybackArtistName,
                    showAlbums: true);
                return;
            }

            // Если открыт альбом, выбранный из поисковой выдачи,
            // сердцевина возвращает к исходному поисковому списку
            // (треков или альбомов этого артиста), а не к библиотеке целиком.
            if (_isAlbumTracksMode && _hasSearchAlbumReturnContext)
            {
                await ReturnToArtistContextAsync();
                return;
            }

            if (_isSearchMode)
            {
                // Любой поисковый запрос имеет два независимых списка:
                // результаты по трекам и результаты по альбомам. Сердцевина
                // переключает между ними независимо от того, найден артист
                // или совпадения получены по названиям/метаданным.
                bool targetSearchAlbumsMode = !_searchShowsAlbums;

                IList<LibraryItem> searchItems = targetSearchAlbumsMode
                    ? _searchAlbumResults
                    : _searchTrackResults;

                if (searchItems.Count == 0)
                    return;

                await SwitchListAsync(
                    searchItems,
                    targetAlbumsMode: false,
                    targetAlbumTracksMode: false,
                    targetAlbumId: null,
                    targetSearchMode: true,
                    targetSearchArtistId: _searchArtistId,
                    targetSearchAlbumsMode: targetSearchAlbumsMode,
                    targetSearchTrackResults: _searchTrackResults,
                    targetSearchAlbumResults: _searchAlbumResults,
                    targetSearchArtistName: _searchArtistName);

                return;
            }

            bool targetAlbumsMode = !_isAlbumsMode;

            IList<LibraryItem> targetItems =
                targetAlbumsMode ? _albums : _tracks;

            await SwitchListAsync(
                targetItems,
                targetAlbumsMode,
                targetAlbumTracksMode: false,
                targetAlbumId: null);
        }

        private async Task SwitchListAsync(
            IList<LibraryItem> targetItems,
            bool targetAlbumsMode,
            bool targetAlbumTracksMode,
            string? targetAlbumId,
            bool targetSearchMode = false,
            string? targetSearchArtistId = null,
            bool targetSearchAlbumsMode = false,
            string? expectedSearchQuery = null,
            bool resetSearchOffsets = false,
            List<LibraryItem>? targetSearchTrackResults = null,
            List<LibraryItem>? targetSearchAlbumResults = null,
            string? targetSearchArtistName = null)
        {
            if (_isSwitchingList ||
                _isWaitingToSwitchAfterScroll ||
                _isVinylAnimating ||
                targetItems.Count == 0)
            {
                return;
            }

            var currentPanel =
                FindVisualChild<ArcTrackPanel>(TrackList);

            if (currentPanel == null)
                return;

            // Пользователь инициировал переход, поэтому отменяем ожидающее
            // автозакрытие и возможное торможение перед закрытием винила.
            _closeTimer.Stop();
            CancelPendingVinylClose();

            // Для поисковых и обычных переключений используем одинаковое
            // управляемое торможение прокрутки перед сменой ItemsSource.
            // Это сохраняет инерцию списка и не создаёт резкой остановки
            // только в поисковом режиме.
            if (_renderingScrollActive)
            {
                _isWaitingToSwitchAfterScroll = true;
                _isBrakingForListSwitch = true;

                double spacing =
                    (currentPanel.EndY - currentPanel.StartY) / 6.0;

                GetScrollLimits(
                    ActiveList,
                    currentPanel,
                    out double minOffset,
                    out double maxOffset);

                double predictedPosition = _isSnapping
                    ? _snapTarget
                    : currentPanel.VerticalOffset +
                      _scrollVelocity / ScrollFriction;

                _listSwitchBrakeTarget =
                    Math.Round(predictedPosition / spacing) * spacing;

                _listSwitchBrakeTarget = Math.Max(
                    minOffset,
                    Math.Min(maxOffset, _listSwitchBrakeTarget));

                try
                {
                    while (_renderingScrollActive)
                    {
                        await Task.Delay(16);
                    }
                }
                finally
                {
                    _isBrakingForListSwitch = false;
                    _isWaitingToSwitchAfterScroll = false;
                }

                if (_isSwitchingList ||
                    _isVinylAnimating ||
                    !_isVinylOpen ||
                    _isVinylClosing)
                {
                    return;
                }

                if (expectedSearchQuery != null &&
                    !string.Equals(
                        expectedSearchQuery,
                        _pendingSearchQuery.Trim(),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            _isSwitchingList = true;
            TrackList.IsHitTestVisible = false;

            _boundarySpringTriggered = false;
            _lastWheelTime = DateTime.MinValue;

            bool originalAlbumsMode = _isAlbumsMode;
            bool originalAlbumTracksMode = _isAlbumTracksMode;
            string? originalOpenAlbumId = _openAlbumId;
            List<LibraryItem> originalAlbumTracks = _currentAlbumTracks;

            bool originalSearchMode = _isSearchMode;
            string? originalSearchArtistId = _searchArtistId;
            string originalSearchArtistName = _searchArtistName;
            bool originalSearchShowsAlbums = _searchShowsAlbums;

            bool originalHasReturnContext = _hasArtistReturnContext;
            bool originalReturnAlbumsMode = _artistReturnAlbumsMode;

            List<LibraryItem>? previousSequence = null;
            List<LibraryItem>? transitionItems = null;

            double currentOffset = 0;

            bool transitionStarted = false;
            bool transitionCommitted = false;
            bool transitionSuperseded = false;
            bool originalTransitionCarryOverList = _transitionCarryOverList;

            try
            {
                previousSequence = GetDisplayedItems();

                if (previousSequence.Count == 0)
                    return;

                double spacing =
                    (currentPanel.EndY - currentPanel.StartY) / 6.0;

                currentOffset =
                    ClampListOffset(
                        currentPanel.VerticalOffset,
                        GetCurrentActiveItemCount(),
                        currentPanel);

                currentPanel.VerticalOffset = currentOffset;

                StoreCurrentListOffset(currentOffset);

                if (targetSearchMode && resetSearchOffsets)
                {
                    _searchTrackListOffset = 0;
                    _searchAlbumListOffset = 0;
                }

                int previousStartIndex =
                    GetFirstVisibleItemIndex(previousSequence.Count);

                double targetOffset =
                    ClampListOffset(
                        GetTargetStoredOffset(
                            targetAlbumsMode,
                            targetAlbumTracksMode,
                            targetAlbumId,
                            targetSearchMode,
                            targetSearchAlbumsMode),
                        targetItems.Count,
                        currentPanel);

                int targetFullRowIndex =
                    (int)Math.Floor(
                        targetOffset / spacing + 0.000001);

                int targetStartIndex =
                    targetOffset > 1.0
                        ? Math.Max(0, targetFullRowIndex - 1)
                        : 0;

                int desiredPrefixCount =
                    targetOffset > 1.0
                        ? TransitionItemsWithTopEdge
                        : TransitionVisibleItems;

                int targetPrefixCount = Math.Min(
                    desiredPrefixCount,
                    targetItems.Count - targetStartIndex);

                transitionItems = new List<LibraryItem>();

                for (int i = 0; i < targetPrefixCount; i++)
                {
                    LibraryItem source =
                        targetItems[targetStartIndex + i];

                    var incoming = CopyLibraryItem(
                        source,
                        true,
                        IncomingStartOpacity);

                    incoming.EntryTransform.X =
                        -IncomingSlideDistance;

                    transitionItems.Add(incoming);
                }

                int previousSequenceCountToCarry =
                    previousSequence.Count - previousStartIndex;

                if (expectedSearchQuery != null)
                {
                    // При обновлении выдачи переносим только видимый участок
                    // прежнего запроса и небольшой запас. Тысячи старых строк
                    // не должны продолжать ехать вниз по дуге пластинки.
                    int overscrollRows = spacing > 0
                        ? (int)Math.Ceiling(MaxOverscroll / spacing)
                        : 1;

                    int searchCarryOverLimit = Math.Max(
                        2,
                        VisibleRows + overscrollRows + 1);

                    previousSequenceCountToCarry = Math.Min(
                        previousSequenceCountToCarry,
                        searchCarryOverLimit);
                }

                int previousSequenceEnd =
                    previousStartIndex + previousSequenceCountToCarry;

                for (int i = previousStartIndex;
                     i < previousSequenceEnd;
                     i++)
                {
                    LibraryItem source = previousSequence[i];

                    transitionItems.Add(
                        CopyLibraryItem(
                            source,
                            false,
                            source.ItemOpacity));
                }

                double transitionStart =
                    targetPrefixCount * spacing +
                    currentOffset -
                    previousStartIndex * spacing;

                double transitionEnd =
                    targetOffset -
                    targetStartIndex * spacing;

                transitionStarted = true;

                TrackList.ItemsSource = transitionItems;

                currentPanel.BeginAnimation(
                    ArcTrackPanel.VerticalOffsetProperty,
                    null);

                currentPanel.VerticalOffset =
                    transitionStart;

                double transitionDistance =
                    Math.Abs(transitionStart - transitionEnd);

                bool isSearchContentRefresh =
                    targetSearchMode &&
                    originalSearchMode &&
                    originalSearchShowsAlbums == targetSearchAlbumsMode;

                // Каждая смена поисковой выдачи использует ту же полноценную
                // анимацию, что и смена списков через сердцевину. Пока переход
                // выполняется, его цель и набор входящих строк не меняются.
                // Следующий актуальный запрос обработает ProcessPendingSearchAsync
                // после завершения этого перехода.
                double duration = Math.Max(
                    MinTransitionDuration,
                    Math.Min(
                        MaxTransitionDuration,
                        1.20 + transitionDistance / 1800.0));

                double continuationFadeDuration = duration;

                AnimateContinuationOpacity(
                    transitionItems,
                    targetPrefixCount,
                    continuationFadeDuration);

                AnimateIncomingOpacity(
                    transitionItems,
                    targetPrefixCount,
                    duration);

                AnimateIncomingSlide(
                    transitionItems,
                    targetPrefixCount,
                    duration);

                AnimatePanelOffset(
                    currentPanel,
                    transitionStart,
                    transitionEnd,
                    duration);

                double rotationStartAngle = CenterRotation.Angle;
                double rotationTarget = rotationStartAngle;

                // При обычной смене режима (треков/альбомов) сохраняем
                // полный оборот сердцевины. При обновлении текста запроса
                // в том же режиме список продолжает анимироваться, но центр
                // не делает новый оборот на каждую введённую букву.
                if (!isSearchContentRefresh)
                {
                    rotationTarget = rotationStartAngle + 360.0;

                    var rotate = new DoubleAnimation
                    {
                        From = rotationStartAngle,
                        To = rotationTarget,
                        Duration = TimeSpan.FromSeconds(duration),
                        EasingFunction = new CubicEase
                        {
                            EasingMode = EasingMode.EaseInOut
                        }
                    };

                    CenterRotation.BeginAnimation(
                        RotateTransform.AngleProperty,
                        rotate);
                }

                DateTime transitionClock = DateTime.UtcNow;

                while (true)
                {
                    await Task.Delay(16);

                    if (expectedSearchQuery != null &&
                        _searchClosingWithVinyl)
                    {
                        transitionSuperseded = true;
                        break;
                    }

                    // Не перенаправляем текущую анимацию при изменении запроса.
                    // Она должна полностью завершиться со своей исходной целью;
                    // ProcessPendingSearchAsync после этого применит только
                    // последний актуальный запрос.
                    double elapsed =
                        (DateTime.UtcNow - transitionClock).TotalSeconds;

                    if (elapsed >= duration)
                        break;
                }

                // Создаём финальную последовательность до снятия часов анимации.
                // Уходящие строки получают обычную прозрачность продолжения;
                // живой подмены строк внутри перехода больше нет.
                List<LibraryItem> finalSequence =
                    CreateFinalSequence(
                        targetItems,
                        previousSequence,
                        previousStartIndex,
                        currentPanel,
                        includeContinuation: true);

                ClearTransitionAnimations(transitionItems);

                currentPanel.BeginAnimation(
                    ArcTrackPanel.VerticalOffsetProperty,
                    null);

                currentPanel.VerticalOffset =
                    transitionEnd;

                CenterRotation.BeginAnimation(
                    RotateTransform.AngleProperty,
                    null);

                CenterRotation.Angle = rotationTarget % 360.0;

                SetListContext(
                    targetAlbumsMode,
                    targetAlbumTracksMode,
                    targetAlbumId,
                    targetItems,
                    targetSearchMode,
                    targetSearchArtistId,
                    targetSearchAlbumsMode,
                    targetSearchTrackResults,
                    targetSearchAlbumResults,
                    targetSearchArtistName);

                TrackList.ItemsSource = finalSequence;

                currentPanel.BeginAnimation(
                    ArcTrackPanel.VerticalOffsetProperty,
                    null);

                currentPanel.VerticalOffset = targetOffset;

                StoreCurrentListOffset(targetOffset);

                _boundarySpringTriggered = false;
                _lastWheelTime = DateTime.MinValue;

                transitionCommitted = true;

                if (targetSearchMode && expectedSearchQuery != null)
                    _lastAppliedSearchQuery = expectedSearchQuery;

            }
            finally
            {
                if (transitionStarted)
                {
                    if (transitionSuperseded &&
                        expectedSearchQuery != null &&
                        transitionItems != null)
                    {
                        double liveOffset = currentPanel.VerticalOffset;
                        double liveRotation = CenterRotation.Angle;

                        double spacing =
                            (currentPanel.EndY - currentPanel.StartY) / 6.0;

                        int firstVisibleIndex =
                            GetFirstVisibleItemIndex(transitionItems.Count);

                        int overscrollRows = spacing > 0
                            ? (int)Math.Ceiling(MaxOverscroll / spacing)
                            : 1;

                        int retainedCount = Math.Max(
                            2,
                            VisibleRows + overscrollRows + 1) + 2;

                        var compactSequence = new List<LibraryItem>();

                        int captureStart = Math.Max(
                            0,
                            Math.Min(firstVisibleIndex - 2, transitionItems.Count));

                        int captureEnd = Math.Min(
                            transitionItems.Count,
                            captureStart + retainedCount);

                        for (int i = captureStart; i < captureEnd; i++)
                        {
                            LibraryItem source = transitionItems[i];

                            var snapshotItem = CopyLibraryItem(
                                source,
                                source.IsActive,
                                source.ItemOpacity);

                            snapshotItem.EntryTransform.X =
                                source.EntryTransform.X;

                            compactSequence.Add(snapshotItem);
                        }

                        ClearTransitionAnimations(transitionItems);

                        currentPanel.BeginAnimation(
                            ArcTrackPanel.VerticalOffsetProperty,
                            null);

                        CenterRotation.BeginAnimation(
                            RotateTransform.AngleProperty,
                            null);

                        TrackList.ItemsSource = compactSequence;

                        currentPanel.VerticalOffset = Math.Max(
                            0,
                            liveOffset - captureStart * spacing);

                        CenterRotation.Angle = liveRotation;
                        _transitionCarryOverList = true;
                    }
                    else
                    {
                        if (transitionItems != null)
                            ClearTransitionAnimations(transitionItems);

                        currentPanel.BeginAnimation(
                            ArcTrackPanel.VerticalOffsetProperty,
                            null);

                        if (!transitionCommitted)
                        {
                            CenterRotation.BeginAnimation(
                                RotateTransform.AngleProperty,
                                null);
                        }

                        if (!transitionCommitted &&
                            previousSequence != null)
                        {
                            _isAlbumsMode = originalAlbumsMode;
                            _isAlbumTracksMode = originalAlbumTracksMode;
                            _openAlbumId = originalOpenAlbumId;
                            _currentAlbumTracks = originalAlbumTracks;

                            _isSearchMode = originalSearchMode;
                            _searchArtistId = originalSearchArtistId;
                            _searchArtistName = originalSearchArtistName;
                            _searchShowsAlbums = originalSearchShowsAlbums;
                            _transitionCarryOverList = originalTransitionCarryOverList;

                            _hasArtistReturnContext = originalHasReturnContext;
                            _artistReturnAlbumsMode = originalReturnAlbumsMode;

                            TrackList.ItemsSource = previousSequence;

                            currentPanel.VerticalOffset = currentOffset;

                            StoreCurrentListOffset(currentOffset);

                            CenterRotation.Angle = 0;

                            CenterButtonText.Text = GetCenterButtonLabel();
                        }
                    }
                }
                else if (transitionItems != null)
                {
                    ClearTransitionAnimations(transitionItems);
                }

                TrackList.IsHitTestVisible = true;
                _isSwitchingList = false;

                if (_closeRequestedDuringListSwitch)
                {
                    _closeRequestedDuringListSwitch = false;

                    if (_isVinylOpen &&
                        !_isVinylClosing &&
                        !VinylPanel.IsMouseOver)
                    {
                        RequestCloseVinyl();
                    }
                }
            }
        }
    }
}
