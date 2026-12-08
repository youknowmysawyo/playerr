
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
        // ДЕМОНСТРАЦИОННЫЕ ДАННЫЕ
        // ------------------------------------------------------------

        private void LoadDemoData()
        {
            AddAlbum("Is This It", "2001", "is-this-it");
            AddAlbum("Room on Fire", "2003", "room-on-fire");
            AddAlbum("First Impressions of Earth", "2006", "first-impressions");
            AddAlbum("Angles", "2011", "angles");
            AddAlbum("Comedown Machine", "2013", "comedown-machine");
            AddAlbum("Future Present Past", "2016", "future-present-past");
            AddAlbum("The New Abnormal", "2020", "the-new-abnormal");

            AddAlbum("Reality Awaits", "2026", "reality-awaits");

            AddAlbum("The Singles, Vol. 1", "2006", "singles-vol-1");
            AddAlbum("Room on Fire (Deluxe)", "2003", "room-on-fire");
            AddAlbum("Is This It (US Edition)", "2001", "is-this-it");
            AddAlbum("Angles (Deluxe)", "2011", "angles");
            AddAlbum("Comedown Machine (Deluxe)", "2013", "comedown-machine");

            // Is This It
            AddTrack("Is This It", "is-this-it");
            AddTrack("The Modern Age", "is-this-it");
            AddTrack("Soma", "is-this-it");
            AddTrack("Barely Legal", "is-this-it");
            AddTrack("Someday", "is-this-it");
            AddTrack("Alone, Together", "is-this-it");
            AddTrack("Last Nite", "is-this-it");
            AddTrack("Hard to Explain", "is-this-it");
            AddTrack("New York City Cops", "is-this-it");
            AddTrack("Trying Your Luck", "is-this-it");
            AddTrack("Take It or Leave It", "is-this-it");

            // Room on Fire
            AddTrack("What Ever Happened?", "room-on-fire");
            AddTrack("Reptilia", "room-on-fire");
            AddTrack("Automatic Stop", "room-on-fire");
            AddTrack("12:51", "room-on-fire");

            // First Impressions of Earth
            AddTrack("You Only Live Once", "first-impressions");
            AddTrack("Juicebox", "first-impressions");
            AddTrack("Heart in a Cage", "first-impressions");

            // Angles
            AddTrack("Under Cover of Darkness", "angles");
            AddTrack("Taken for a Fool", "angles");

            // Comedown Machine
            AddTrack("One Way Trigger", "comedown-machine");
            AddTrack("Welcome to Japan", "comedown-machine");

            // The New Abnormal
            AddTrack("Bad Decisions", "the-new-abnormal");
            AddTrack("The Adults Are Talking", "the-new-abnormal");

            // Future Present Past
            AddTrack("Drag Queen", "future-present-past");
            AddTrack("Oblivius", "future-present-past");
            AddTrack("Threat of Joy", "future-present-past");

            // Reality Awaits
            AddTrack("Psycho Shit", "reality-awaits");
            AddTrack("Dine N’Dash", "reality-awaits");
            AddTrack("Lonely in the Future", "reality-awaits");
            AddTrack("Falling out of Love", "reality-awaits");
            AddTrack("Going to Babble On", "reality-awaits");
            AddTrack("Going Shopping", "reality-awaits");
            AddTrack("Liar’s Remorse", "reality-awaits");
            AddTrack("The Fruits of Conquest", "reality-awaits");
            AddTrack("Tyrants of the Mellow Moon", "reality-awaits");
        }

        private void AddAlbum(
            string title,
            string year,
            string albumId)
        {
            _albums.Add(new LibraryItem(
                title,
                $"The Strokes · {year}",
                true,
                1.0,
                albumId,
                DemoArtistId,
                true));
        }

        private void AddTrack(
            string title,
            string albumId)
        {
            _tracks.Add(new LibraryItem(
                title,
                "The Strokes",
                true,
                1.0,
                albumId,
                DemoArtistId,
                false));
        }

        private void BuildAlbumTrackCatalog()
        {
            _albumTrackCatalog.Clear();

            foreach (IGrouping<string, LibraryItem> group in
                     _tracks.Where(item => !string.IsNullOrWhiteSpace(item.AlbumId))
                            .GroupBy(
                                item => item.AlbumId!,
                                StringComparer.OrdinalIgnoreCase))
            {
                _albumTrackCatalog[group.Key] = group.ToList();
            }

            string[] singleTitles =
            {
                "The Modern Age",
                "Last Nite",
                "12:51",
                "Reptilia",
                "Juicebox",
                "You Only Live Once",
                "Under Cover of Darkness"
            };

            var singles = new List<LibraryItem>();

            foreach (string title in singleTitles)
            {
                LibraryItem? source =
                    _tracks.FirstOrDefault(
                        item => string.Equals(
                            item.Title,
                            title,
                            StringComparison.Ordinal));

                if (source == null)
                    continue;

                singles.Add(new LibraryItem(
                    source.Title,
                    source.Subtitle,
                    true,
                    1.0,
                    "singles-vol-1",
                    DemoArtistId,
                    false));
            }

            _albumTrackCatalog["singles-vol-1"] = singles;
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
