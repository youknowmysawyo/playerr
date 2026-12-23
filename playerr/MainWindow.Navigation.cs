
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
        // НАВИГАЦИЯ ПО АЛЬБОМAМ И АРТИСТУ
        // ------------------------------------------------------------

        private async void AlbumCover_Click(
            object sender,
            MouseButtonEventArgs e)
        {
            e.Handled = true;

            if (!string.IsNullOrWhiteSpace(_coverAlbumId))
                await OpenAlbumAsync(_coverAlbumId);
        }

        private async void LibraryItem_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_transitionCarryOverList ||
                sender is not Button button ||
                button.DataContext is not LibraryItem item ||
                !item.IsActive)
            {
                return;
            }

            if (item.IsAlbumEntry &&
                !string.IsNullOrWhiteSpace(item.AlbumId))
            {
                await OpenAlbumAsync(item.AlbumId);
                return;
            }

            if (item.TrackId.HasValue)
            {
                await StartPlaybackFromClickedItemAsync(item);
            }
        }

        private async Task OpenArtistAsync(
            string artistId,
            string artistName,
            bool showAlbums)
        {
            ArtistNavigationDiagnostics.MarkUi(
                "OpenArtistAsync: вход",
                $"artist={artistName}; id={artistId}; showAlbums={showAlbums}; " +
                $"vinylOpen={_isVinylOpen}; vinylClosing={_isVinylClosing}; " +
                $"vinylAnimating={_isVinylAnimating}; switching={_isSwitchingList}; " +
                $"waitingScroll={_isWaitingToSwitchAfterScroll}; " +
                $"searchMode={_isSearchMode}; {_audioPlaybackService.State}");

            if (!Guid.TryParse(artistId, out _) ||
                string.IsNullOrWhiteSpace(artistName) ||
                _isSwitchingList ||
                _isWaitingToSwitchAfterScroll ||
                _transitionCarryOverList)
            {
                ArtistNavigationDiagnostics.MarkUi(
                    "OpenArtistAsync: выход по защитному условию",
                    $"switching={_isSwitchingList}; waitingScroll={_isWaitingToSwitchAfterScroll}; " +
                    $"carryOver={_transitionCarryOverList}");

                return;
            }

            _isArtistBrowseMode = true;

            bool sameArtistSearch =
                _isSearchMode &&
                string.Equals(
                    _searchArtistId,
                    artistId,
                    StringComparison.OrdinalIgnoreCase);

            if (sameArtistSearch &&
                _searchShowsAlbums == showAlbums)
            {
                if (_isVinylClosing)
                {
                    OpenVinyl();
                    await WaitForVinylMotionAsync();
                }
                else if (!_isVinylOpen)
                {
                    OpenVinyl();
                }
                else if (_isVinylAnimating)
                {
                    await WaitForVinylMotionAsync();
                }

                return;
            }

            List<LibraryItem> artistTracks;
            List<LibraryItem> artistAlbums;

            if (sameArtistSearch)
            {
                artistTracks = _searchTrackResults;
                artistAlbums = _searchAlbumResults;
            }
            else
            {
                long originStarted = ArtistNavigationDiagnostics.Timestamp();

                ArtistNavigationDiagnostics.MarkUi(
                    "Подготовка контекста возврата: начало",
                    $"searchOriginExists={_searchOriginSnapshot != null}; " +
                    $"albumTracksMode={_isAlbumTracksMode}; artistReturn={_hasArtistReturnContext}; " +
                    $"tracks={_tracks.Count}; albums={_albums.Count}");

                // Сохраняем исходную библиотеку/выдачу для возврата
                // после закрытия винила.
                //
                // Если до нажатия на имя артиста был открыт альбом
                // из обычной библиотеки, исходный контекст уже известен
                // через _artistReturnAlbumsMode. Не сохраняем вместо него
                // внутренний список треков открытого альбома.
                if (_searchOriginSnapshot == null &&
                    _isAlbumTracksMode &&
                    _hasArtistReturnContext &&
                    !_isSearchMode)
                {
                    IList<LibraryItem> originItems =
                        _artistReturnAlbumsMode ? _albums : _tracks;

                    _searchOriginSnapshot = new SearchOriginSnapshot
                    {
                        Items = originItems.ToList(),
                        AlbumsMode = _artistReturnAlbumsMode,
                        AlbumTracksMode = false,
                        AlbumId = null
                    };
                }
                else
                {
                    CaptureSearchOrigin();
                }

                ArtistNavigationDiagnostics.MarkUiDuration(
                    "Подготовка контекста возврата: завершена",
                    originStarted,
                    $"searchOriginExists={_searchOriginSnapshot != null}");

                long searchStarted = ArtistNavigationDiagnostics.Timestamp();

                ArtistNavigationDiagnostics.MarkUi(
                    "BuildArtistSearchResults: начало",
                    $"artist={artistName}; sourceTracks={_tracks.Count}; sourceAlbums={_albums.Count}");

                SearchResults results =
                    BuildArtistSearchResults(
                        artistId,
                        artistName);

                artistTracks = results.TrackResults;
                artistAlbums = results.AlbumResults;

                ArtistNavigationDiagnostics.MarkUiDuration(
                    "BuildArtistSearchResults: завершён",
                    searchStarted,
                    $"artistTracks={artistTracks.Count}; artistAlbums={artistAlbums.Count}");
            }

            IList<LibraryItem> targetItems =
                showAlbums ? artistAlbums : artistTracks;

            ArtistNavigationDiagnostics.MarkUi(
                "Целевой список определён",
                $"targetCount={targetItems.Count}; showAlbums={showAlbums}");

            if (targetItems.Count == 0)
            {
                ArtistNavigationDiagnostics.MarkUi(
                    "OpenArtistAsync: пустой целевой список", string.Empty);
                return;
            }

            if (_isVinylClosing)
            {
                OpenVinyl();
                await WaitForVinylMotionAsync();
            }
            else if (_isVinylOpen && _isVinylAnimating)
            {
                await WaitForVinylMotionAsync();
            }

            if (_isVinylOpen &&
                !_isVinylClosing &&
                !_isVinylAnimating)
            {
                await SwitchListAsync(
                    targetItems,
                    targetAlbumsMode: false,
                    targetAlbumTracksMode: false,
                    targetAlbumId: null,
                    targetSearchMode: true,
                    targetSearchArtistId: artistId,
                    targetSearchAlbumsMode: showAlbums,
                    resetSearchOffsets: !sameArtistSearch,
                    targetSearchTrackResults: artistTracks,
                    targetSearchAlbumResults: artistAlbums,
                    targetSearchArtistName: artistName);

                return;
            }

            long applyStarted = ArtistNavigationDiagnostics.Timestamp();

            ArtistNavigationDiagnostics.MarkUi(
                "Вызов ApplyListImmediately",
                $"targetCount={targetItems.Count}; sameArtistSearch={sameArtistSearch}");

            ApplyListImmediately(
                targetItems,
                targetAlbumsMode: false,
                targetAlbumTracksMode: false,
                targetAlbumId: null,
                targetSearchMode: true,
                targetSearchArtistId: artistId,
                targetSearchAlbumsMode: showAlbums,
                resetSearchOffsets: !sameArtistSearch,
                targetSearchTrackResults: artistTracks,
                targetSearchAlbumResults: artistAlbums,
                targetSearchArtistName: artistName);

            ArtistNavigationDiagnostics.MarkUiDuration(
                "ApplyListImmediately вернулся",
                applyStarted,
                $"displayedItems={TrackList.Items.Count}");

            if (!_isVinylOpen)
            {
                ArtistNavigationDiagnostics.MarkUi(
                    "Вызов OpenVinyl: начало",
                    $"displayedItems={TrackList.Items.Count}");

                long openVinylStarted = ArtistNavigationDiagnostics.Timestamp();

                OpenVinyl();

                ArtistNavigationDiagnostics.MarkUiDuration(
                    "OpenVinyl вернулся",
                    openVinylStarted,
                    $"vinylOpen={_isVinylOpen}; vinylAnimating={_isVinylAnimating}");
            }
        }


        private async Task OpenAlbumAsync(string albumId)
        {
            if (_isSwitchingList ||
                (_isVinylAnimating && !_isVinylClosing))
            {
                return;
            }

            List<LibraryItem> albumTracks =
                GetAlbumTracks(albumId);

            if (albumTracks.Count == 0)
                return;

            if (_isAlbumTracksMode &&
                string.Equals(
                    _openAlbumId,
                    albumId,
                    StringComparison.OrdinalIgnoreCase))
            {
                if (_isVinylClosing)
                    OpenVinyl();
                else if (!_isVinylOpen)
                    OpenVinyl();

                return;
            }

            if (!_isAlbumTracksMode)
            {
                SaveCurrentListPosition();

                if (_isSearchMode)
                {
                    _hasSearchAlbumReturnContext = true;
                    _searchAlbumReturnArtistId = _searchArtistId;
                    _searchAlbumReturnArtistName = _searchArtistName;
                    _searchAlbumReturnShowsAlbums = _searchShowsAlbums;
                    _searchAlbumReturnTrackResults = _searchTrackResults.ToList();
                    _searchAlbumReturnAlbumResults = _searchAlbumResults.ToList();
                }
                else
                {
                    _hasSearchAlbumReturnContext = false;
                    _artistReturnAlbumsMode = _isAlbumsMode;
                }

                _hasArtistReturnContext = true;
            }

            // Если пластинка уже начала закрываться, сначала возвращаем
            // её в открытое положение и ждём завершения этого движения.
            // Список в этот момент остаётся прежним.
            if (_isVinylClosing)
            {
                OpenVinyl();

                await WaitForVinylMotionAsync();
            }

            // Когда пластинка видна, смена списка всегда проходит
            // через полноценную анимацию перехода.
            if (_isVinylOpen &&
                !_isVinylClosing &&
                !_isVinylAnimating)
            {
                await SwitchListAsync(
                    albumTracks,
                    targetAlbumsMode: false,
                    targetAlbumTracksMode: true,
                    targetAlbumId: albumId);

                return;
            }

            // Если пластинка действительно скрыта, готовим новый список
            // без переходной анимации и после этого открываем её.
            ApplyListImmediately(
                albumTracks,
                targetAlbumsMode: false,
                targetAlbumTracksMode: true,
                targetAlbumId: albumId);

            if (_isVinylClosing)
                OpenVinyl();
            else if (!_isVinylOpen)
                OpenVinyl();
        }

        private async Task WaitForVinylMotionAsync()
        {
            while (_isVinylAnimating)
            {
                await Task.Delay(16);
            }
        }

        private async Task ReturnToArtistContextAsync()
        {
            if (!_hasArtistReturnContext || _isSwitchingList)
                return;

            if (_hasSearchAlbumReturnContext)
            {
                _searchArtistName = _searchAlbumReturnArtistName;

                IList<LibraryItem> searchItems =
                    _searchAlbumReturnShowsAlbums
                        ? _searchAlbumReturnAlbumResults
                        : _searchAlbumReturnTrackResults;

                if (_isVinylClosing)
                {
                    OpenVinyl();
                    await WaitForVinylMotionAsync();
                }
                else if (_isVinylOpen && _isVinylAnimating)
                {
                    await WaitForVinylMotionAsync();
                }

                if (searchItems.Count > 0)
                {
                    if (_isVinylOpen && !_isVinylClosing && !_isVinylAnimating)
                    {
                        await SwitchListAsync(
                            searchItems,
                            targetAlbumsMode: false,
                            targetAlbumTracksMode: false,
                            targetAlbumId: null,
                            targetSearchMode: true,
                            targetSearchArtistId: _searchAlbumReturnArtistId,
                            targetSearchAlbumsMode: _searchAlbumReturnShowsAlbums);
                    }
                    else
                    {
                        ApplyListImmediately(
                            searchItems,
                            targetAlbumsMode: false,
                            targetAlbumTracksMode: false,
                            targetAlbumId: null,
                            targetSearchMode: true,
                            targetSearchArtistId: _searchAlbumReturnArtistId,
                            targetSearchAlbumsMode: _searchAlbumReturnShowsAlbums);

                        if (!_isVinylOpen)
                            OpenVinyl();
                    }
                }

                _searchAlbumReturnTrackResults = new List<LibraryItem>();
                _searchAlbumReturnAlbumResults = new List<LibraryItem>();
                _hasSearchAlbumReturnContext = false;
                _hasArtistReturnContext = false;
                return;
            }

            bool targetAlbumsMode = _artistReturnAlbumsMode;

            IList<LibraryItem> targetItems =
                targetAlbumsMode ? _albums : _tracks;

            if (_isVinylClosing)
            {
                OpenVinyl();

                await WaitForVinylMotionAsync();
            }
            else if (_isVinylOpen && _isVinylAnimating)
            {
                await WaitForVinylMotionAsync();
            }

            if (_isVinylOpen &&
                !_isVinylClosing &&
                !_isVinylAnimating)
            {
                await SwitchListAsync(
                    targetItems,
                    targetAlbumsMode,
                    targetAlbumTracksMode: false,
                    targetAlbumId: null);

                return;
            }

            ApplyListImmediately(
                targetItems,
                targetAlbumsMode,
                targetAlbumTracksMode: false,
                targetAlbumId: null);

            if (_isVinylClosing)
                OpenVinyl();
            else if (!_isVinylOpen)
                OpenVinyl();
        }

        private void SetListContext(
            bool targetAlbumsMode,
            bool targetAlbumTracksMode,
            string? targetAlbumId,
            IList<LibraryItem> targetItems,
            bool targetSearchMode = false,
            string? targetSearchArtistId = null,
            bool targetSearchAlbumsMode = false,
            List<LibraryItem>? targetSearchTrackResults = null,
            List<LibraryItem>? targetSearchAlbumResults = null,
            string? targetSearchArtistName = null)
        {
            _transitionCarryOverList = false;
            _isSearchMode = targetSearchMode;
            _searchArtistId = targetSearchMode ? targetSearchArtistId : null;
            _searchShowsAlbums = targetSearchMode && targetSearchAlbumsMode;

            if (targetSearchMode)
            {
                if (targetSearchTrackResults != null)
                    _searchTrackResults = targetSearchTrackResults;

                if (targetSearchAlbumResults != null)
                    _searchAlbumResults = targetSearchAlbumResults;

                if (targetSearchArtistName != null)
                    _searchArtistName = targetSearchArtistName;
            }

            if (targetSearchMode)
            {
                _isAlbumsMode = false;
                _isAlbumTracksMode = false;
                _openAlbumId = null;
                _currentAlbumTracks = new List<LibraryItem>();
                _hasArtistReturnContext = false;
            }
            else
            {
                _isAlbumsMode = targetAlbumsMode;
                _isAlbumTracksMode = targetAlbumTracksMode;

                if (targetAlbumTracksMode)
                {
                    _openAlbumId = targetAlbumId;
                    _currentAlbumTracks = targetItems.ToList();
                }
                else
                {
                    _openAlbumId = null;
                    _currentAlbumTracks = new List<LibraryItem>();
                    _hasArtistReturnContext = false;
                }
            }

            CenterButtonText.Text = GetCenterButtonLabel();
        }

        private string GetCenterButtonLabel()
        {
            if (_isSearchMode)
            {
                if (!string.IsNullOrWhiteSpace(_searchArtistId))
                {
                    return _searchShowsAlbums
                        ? "ALBUMS"
                        : _searchArtistName.ToUpperInvariant();
                }

                return _searchShowsAlbums ? "TRACKS" : "ALBUMS";
            }

            if (_isAlbumsMode)
                return "ALBUMS";

            return string.IsNullOrWhiteSpace(_currentPlaybackArtistName)
                ? "THE STROKES"
                : _currentPlaybackArtistName.ToUpperInvariant();
        }

        private void ApplyListImmediately(
            IList<LibraryItem> targetItems,
            bool targetAlbumsMode,
            bool targetAlbumTracksMode,
            string? targetAlbumId,
            bool targetSearchMode = false,
            string? targetSearchArtistId = null,
            bool targetSearchAlbumsMode = false,
            bool resetSearchOffsets = false,
            List<LibraryItem>? targetSearchTrackResults = null,
            List<LibraryItem>? targetSearchAlbumResults = null,
            string? targetSearchArtistName = null)
        {
            long applyListStarted = ArtistNavigationDiagnostics.Timestamp();

            ArtistNavigationDiagnostics.MarkUi(
                "ApplyListImmediately: вход",
                $"targetCount={targetItems.Count}; searchMode={targetSearchMode}; " +
                $"albumsMode={targetAlbumsMode}; albumTracksMode={targetAlbumTracksMode}");

            if (targetItems.Count == 0)
            {
                ArtistNavigationDiagnostics.MarkUi(
                    "ApplyListImmediately: пустой список", string.Empty);
                return;
            }

            long panelLookupStarted = ArtistNavigationDiagnostics.Timestamp();
            var panel = FindVisualChild<ArcTrackPanel>(TrackList);

            ArtistNavigationDiagnostics.MarkUiDuration(
                "Поиск ArcTrackPanel",
                panelLookupStarted,
                $"panelFound={panel != null}");

            // В поиске старый список не переносится в продолжение.
            // Поэтому не создаём его снимок и не запускаем поиск первой
            // видимой строки через UpdateLayout и обход старых элементов.
            List<LibraryItem> previousSequence =
                targetSearchMode
                    ? new List<LibraryItem>()
                    : GetDisplayedItems();

            int previousStartIndex =
                targetSearchMode
                    ? 0
                    : GetPreviousSequenceStartIndex(previousSequence.Count);

            double targetOffset = 0;

            if (panel != null)
            {
                double currentOffset =
                    ClampListOffset(
                        panel.VerticalOffset,
                        GetCurrentActiveItemCount(),
                        panel);

                panel.VerticalOffset = currentOffset;

                StoreCurrentListOffset(currentOffset);

                if (targetSearchMode && resetSearchOffsets)
                {
                    _searchTrackListOffset = 0;
                    _searchAlbumListOffset = 0;
                }

                targetOffset =
                    ClampListOffset(
                        GetTargetStoredOffset(
                            targetAlbumsMode,
                            targetAlbumTracksMode,
                            targetAlbumId,
                            targetSearchMode,
                            targetSearchAlbumsMode),
                        targetItems.Count,
                        panel);
            }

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

            if (panel != null)
            {
                // В режиме поиска старые элементы нельзя оставлять после
                // найденной выдачи даже в виде тусклого продолжения: это
                // визуально выглядит как совпадение с текущим запросом.
                // Обычные списки сохраняют привычные две строки продолжения.
                bool includeContinuation =
                    !targetSearchMode &&
                    (!targetAlbumTracksMode || _hasDisplayedVinylList);

                // При немедленном открытии поисковой выдачи переходной
                // анимации нет, а продолжение старого списка отключено.
                // Достаточно нового списка ссылок: сами LibraryItem не нужно
                // клонировать и создавать для них лишние WPF Freezable-объекты.
                List<LibraryItem> finalSequence =
                    targetSearchMode
                        ? targetItems.ToList()
                        : CreateFinalSequence(
                            targetItems,
                            previousSequence,
                            previousStartIndex,
                            panel,
                            includeContinuation);

                long itemsSourceStarted = ArtistNavigationDiagnostics.Timestamp();

                ArtistNavigationDiagnostics.MarkUi(
                    "TrackList.ItemsSource: перед присваиванием",
                    $"newItems={finalSequence.Count}; searchMode={targetSearchMode}");

                TrackList.ItemsSource = finalSequence;

                ArtistNavigationDiagnostics.MarkUiDuration(
                    "TrackList.ItemsSource: присваивание завершилось",
                    itemsSourceStarted,
                    $"items={TrackList.Items.Count}");

                panel.BeginAnimation(
                    ArcTrackPanel.VerticalOffsetProperty,
                    null);

                panel.VerticalOffset = targetOffset;

                StoreCurrentListOffset(targetOffset);

                double spacing =
                    (panel.EndY - panel.StartY) / 6.0;

                _closedListFirstVisibleIndex =
                    spacing > 0
                        ? Math.Max(
                            0,
                            (int)Math.Floor(
                                targetOffset / spacing + 0.000001))
                        : 0;

                _hasClosedListFirstVisibleIndex = true;
            }
            else
            {
                TrackList.ItemsSource = targetItems;
            }

            _boundarySpringTriggered = false;
            _lastWheelTime = DateTime.MinValue;

            ArtistNavigationDiagnostics.MarkUiDuration(
                "ApplyListImmediately: выход",
                applyListStarted,
                $"displayedItems={TrackList.Items.Count}");
        }
    }
}

