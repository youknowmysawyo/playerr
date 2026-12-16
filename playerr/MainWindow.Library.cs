
using playerr.Controls;
using System;
using System.Collections.Generic;
using System.Linq;

namespace playerr
{
    public partial class MainWindow
    {
        // ------------------------------------------------------------
        // ЗАГРУЗКА РЕАЛЬНОЙ МУЗЫКАЛЬНОЙ БИБЛИОТЕКИ
        // ------------------------------------------------------------

        // Имя метода сохранено, поскольку он вызывается
        // из существующего конструктора MainWindow.
        private void LoadDemoData()
        {
            LoadRealLibraryData();
        }

        // ------------------------------------------------------------
        // ФОРМИРОВАНИЕ КАТАЛОГА КОМПОЗИЦИЙ АЛЬБОМОВ
        // ------------------------------------------------------------

        // Вызывается после LoadDemoData() из существующего
        // конструктора. Строит списки по таблице AlbumTracks.
        private void BuildAlbumTrackCatalog()
        {
            BuildAlbumTrackCatalogFromDatabase();
        }

        private List<LibraryItem> GetAlbumTracks(string? albumId)
        {
            if (string.IsNullOrWhiteSpace(albumId))
                return new List<LibraryItem>();

            if (_albumTrackCatalog.TryGetValue(
                    albumId,
                    out List<LibraryItem>? result))
            {
                return result;
            }

            return new List<LibraryItem>();
        }

        // ------------------------------------------------------------
        // СОХРАНЕНИЕ ПОЗИЦИЙ СПИСКОВ
        // ------------------------------------------------------------

        private double GetStoredListOffset(bool albumsMode)
        {
            return albumsMode
                ? _albumsListOffset
                : _tracksListOffset;
        }

        private void StoreListOffset(bool albumsMode, double offset)
        {
            if (albumsMode)
                _albumsListOffset = offset;
            else
                _tracksListOffset = offset;
        }

        private double GetAlbumStoredOffset(string albumId)
        {
            return _albumListOffsets.TryGetValue(
                albumId,
                out double offset)
                    ? offset
                    : 0;
        }

        private void StoreAlbumOffset(string albumId, double offset)
        {
            _albumListOffsets[albumId] = offset;
        }

        private IList<LibraryItem> GetCurrentActiveItems()
        {
            if (_isSearchMode)
                return _searchShowsAlbums
                    ? _searchAlbumResults
                    : _searchTrackResults;

            if (_isAlbumTracksMode)
                return _currentAlbumTracks;

            return _isAlbumsMode
                ? _albums
                : _tracks;
        }

        private int GetCurrentActiveItemCount()
        {
            if (_transitionCarryOverList)
                return TrackList.Items.Count;

            return GetCurrentActiveItems().Count;
        }

        private double GetCurrentStoredOffset()
        {
            if (_isSearchMode)
                return _searchShowsAlbums
                    ? _searchAlbumListOffset
                    : _searchTrackListOffset;

            if (_isAlbumTracksMode &&
                !string.IsNullOrWhiteSpace(_openAlbumId))
            {
                return GetAlbumStoredOffset(_openAlbumId);
            }

            return GetStoredListOffset(_isAlbumsMode);
        }

        private void StoreCurrentListOffset(double offset)
        {
            if (_transitionCarryOverList)
                return;

            if (_isSearchMode)
            {
                if (_searchShowsAlbums)
                    _searchAlbumListOffset = offset;
                else
                    _searchTrackListOffset = offset;

                return;
            }

            if (_isAlbumTracksMode &&
                !string.IsNullOrWhiteSpace(_openAlbumId))
            {
                StoreAlbumOffset(_openAlbumId, offset);
            }
            else
            {
                StoreListOffset(_isAlbumsMode, offset);
            }
        }

        private double GetTargetStoredOffset(
            bool targetAlbumsMode,
            bool targetAlbumTracksMode,
            string? targetAlbumId,
            bool targetSearchMode = false,
            bool targetSearchAlbumsMode = false)
        {
            if (targetSearchMode)
                return targetSearchAlbumsMode
                    ? _searchAlbumListOffset
                    : _searchTrackListOffset;

            if (targetAlbumTracksMode &&
                !string.IsNullOrWhiteSpace(targetAlbumId))
            {
                return GetAlbumStoredOffset(targetAlbumId);
            }

            return GetStoredListOffset(targetAlbumsMode);
        }

        private double GetMaximumOffset(
            int activeItemCount,
            ArcTrackPanel panel)
        {
            double spacing =
                (panel.EndY - panel.StartY) / 6.0;

            return Math.Max(
                0,
                (activeItemCount - VisibleRows) * spacing);
        }

        private double ClampListOffset(
            double offset,
            int activeItemCount,
            ArcTrackPanel panel)
        {
            double maximum =
                GetMaximumOffset(
                    activeItemCount,
                    panel);

            return Math.Max(
                0,
                Math.Min(maximum, offset));
        }

        private void SaveCurrentListPosition()
        {
            var panel = FindVisualChild<ArcTrackPanel>(TrackList);

            if (panel == null)
                return;

            double offset =
                ClampListOffset(
                    panel.VerticalOffset,
                    GetCurrentActiveItemCount(),
                    panel);

            panel.VerticalOffset = offset;

            StoreCurrentListOffset(offset);
        }
    }
}
