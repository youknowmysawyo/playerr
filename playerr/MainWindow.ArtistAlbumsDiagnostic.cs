using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using playerr.Library;

namespace playerr
{
    public partial class MainWindow
    {
        private void ShowArtistAlbumsDiagnostic(
            IList<LibraryItem> sourceItems,
            IList<LibraryItem> finalItems)
        {
            var report = new StringBuilder();

            report.AppendLine("Диагностика поиска «слава кпсс»");
            report.AppendLine();

            report.AppendLine(
                $"Исходная выдача: {sourceItems.Count} строк.");

            int distinctSourceAlbumIds = sourceItems
                .Where(item => !string.IsNullOrWhiteSpace(item.AlbumId))
                .Select(item => item.AlbumId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            report.AppendLine(
                $"Различных AlbumId: {distinctSourceAlbumIds}.");

            AppendDuplicateGroups(
                report,
                "Повторяющиеся AlbumId в исходной выдаче:",
                sourceItems,
                item => item.AlbumId);

            AppendDuplicateGroups(
                report,
                "Повторяющиеся названия в исходной выдаче:",
                sourceItems,
                item => NormalizeSearchText(item.Title));

            report.AppendLine();
            report.AppendLine(
                $"Итоговый список: {finalItems.Count} строк.");

            report.AppendLine(
                $"Активных: {finalItems.Count(item => item.IsActive)}; " +
                $"продолжение: {finalItems.Count(item => !item.IsActive)}.");

            AppendDuplicateGroups(
                report,
                "Повторяющиеся AlbumId в итоговом списке альбомов:",
                finalItems.Where(item => item.IsAlbumEntry),
                item => item.AlbumId);

            AppendDuplicateGroups(
                report,
                "Повторяющиеся названия в итоговом списке альбомов:",
                finalItems.Where(item => item.IsAlbumEntry),
                item => NormalizeSearchText(item.Title));

            AppendAlbumMetadata(report, sourceItems);

            report.AppendLine();
            report.AppendLine("Строки итогового списка:");

            AppendRows(report, finalItems);

            MessageBox.Show(
                this,
                report.ToString(),
                "Диагностика повторяющихся альбомов",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }


        private static void AppendAlbumMetadata(
            StringBuilder report,
            IList<LibraryItem> sourceItems)
        {
            report.AppendLine();
            report.AppendLine(
                "ПОДРОБНОЕ СРАВНЕНИЕ АЛЬБОМОВ С ОДИНАКОВЫМИ НАЗВАНИЯМИ");

            string databasePath =
                LibraryDatabase.GetDefaultDatabasePath();

            var database =
                new LibraryDatabase(databasePath);

            var albumRepository =
                new AlbumRepository(database);

            var albumArtistRepository =
                new AlbumArtistRepository(database);

            var albumTrackRepository =
                new AlbumTrackRepository(database);

            var trackRepository =
                new TrackRepository(database);

            var artistRepository =
                new ArtistRepository(database);

            var duplicateGroups = sourceItems
                .Where(item =>
                    item.IsAlbumEntry &&
                    !string.IsNullOrWhiteSpace(item.AlbumId))
                .GroupBy(
                    item => NormalizeSearchText(item.Title),
                    StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .OrderBy(
                    group => group.Key,
                    StringComparer.Ordinal)
                .ToList();

            if (duplicateGroups.Count == 0)
            {
                report.AppendLine(
                    "В исходном списке нет повторяющихся названий альбомов.");
                return;
            }

            foreach (var group in duplicateGroups)
            {
                report.AppendLine();
                report.AppendLine(
                    $"АЛЬБОМ: «{group.First().Title}»");

                foreach (LibraryItem item in group)
                {
                    if (!Guid.TryParse(item.AlbumId, out Guid albumId))
                    {
                        report.AppendLine(
                            $"  Некорректный AlbumId: {item.AlbumId}");
                        continue;
                    }

                    AlbumRecord? album =
                        albumRepository.GetAlbumById(albumId);

                    if (album == null)
                    {
                        report.AppendLine(
                            $"  AlbumId {albumId}: запись не найдена в SQLite.");
                        continue;
                    }

                    IReadOnlyList<AlbumArtistRecord> artistLinks =
                        albumArtistRepository.GetArtistLinksForAlbum(
                            albumId);

                    string albumArtistNames = string.Join(
                        " / ",
                        artistLinks.Select(link =>
                        {
                            ArtistRecord? artist =
                                artistRepository.GetArtistById(link.ArtistId);

                            return artist?.Name
                                ?? link.CreditName
                                ?? link.ArtistId.ToString("D");
                        }));

                    IReadOnlyList<AlbumTrackRecord> trackLinks =
                        albumTrackRepository.GetTrackLinksForAlbum(
                            albumId);

                    report.AppendLine(
                        $"  AlbumId: {albumId}");

                    report.AppendLine(
                        $"  Album.Year: {FormatYear(album.Year)}");

                    report.AppendLine(
                        $"  AlbumArtists: {albumArtistNames}");

                    report.AppendLine(
                        $"  ArtistIds: {string.Join(", ", artistLinks.Select(link => link.ArtistId))}");

                    report.AppendLine(
                        $"  EditionDescription: {album.EditionDescription ?? "(пусто)"}");

                    report.AppendLine(
                        $"  ReleaseCountry: {album.ReleaseCountry ?? "(пусто)"}");

                    report.AppendLine(
                        $"  RecordLabel: {album.RecordLabel ?? "(пусто)"}");

                    report.AppendLine(
                        $"  CatalogNumber: {album.CatalogNumber ?? "(пусто)"}");

                    report.AppendLine(
                        $"  Barcode: {album.Barcode ?? "(пусто)"}");

                    report.AppendLine(
                        $"  MusicBrainzReleaseId: {album.MusicBrainzReleaseId ?? "(пусто)"}");

                    report.AppendLine(
                        $"  MusicBrainzReleaseGroupId: {album.MusicBrainzReleaseGroupId ?? "(пусто)"}");

                    report.AppendLine(
                        $"  AlbumTracks: {trackLinks.Count}");

                    int sampleCount = Math.Min(3, trackLinks.Count);

                    for (int i = 0; i < sampleCount; i++)
                    {
                        TrackRecord? track =
                            trackRepository.GetTrackById(
                                trackLinks[i].TrackId);

                        if (track == null)
                            continue;

                        report.AppendLine(
                            $"    Трек: «{track.Title}»; " +
                            $"Track.Year={FormatYear(track.Year)}; " +
                            $"Track.AlbumTitle={track.AlbumTitle ?? "(пусто)"}");

                        report.AppendLine(
                            $"      Track.AlbumArtistNames=" +
                            $"{string.Join(" / ", track.AlbumArtistNames ?? Array.Empty<string>())}");
                    }
                }
            }

            report.AppendLine();
            report.AppendLine(
                "Ключ построителя каталога использует название альбома, " +
                "упорядоченный набор ArtistId и Year.");
        }


        private static string FormatYear(uint? year)
        {
            return year.HasValue
                ? year.Value.ToString()
                : "(пусто)";
        }


        private static void AppendDuplicateGroups(
            StringBuilder report,
            string heading,
            IEnumerable<LibraryItem> items,
            Func<LibraryItem, string?> keySelector)
        {
            var groups = items
                .Select(item => new
                {
                    Item = item,
                    Key = keySelector(item)
                })
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
                .GroupBy(
                    entry => entry.Key!,
                    StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .OrderBy(
                    group => group.Key,
                    StringComparer.OrdinalIgnoreCase)
                .ToList();

            report.AppendLine(heading);

            if (groups.Count == 0)
            {
                report.AppendLine("  нет");
                return;
            }

            foreach (var group in groups)
            {
                report.AppendLine(
                    $"  «{group.First().Item.Title}» — {group.Count()} шт.");

                foreach (var entry in group)
                {
                    report.AppendLine(
                        $"    AlbumId: {entry.Item.AlbumId ?? "(пусто)"}");
                }
            }
        }


        private static void AppendRows(
            StringBuilder report,
            IList<LibraryItem> items)
        {
            const int maximumRows = 80;

            for (int i = 0; i < items.Count && i < maximumRows; i++)
            {
                LibraryItem item = items[i];

                report.AppendLine(
                    $"{i + 1}. {(item.IsActive ? "АКТИВНЫЙ" : "продолжение")}; " +
                    $"IsAlbumEntry={item.IsAlbumEntry}; " +
                    $"Opacity={item.ItemOpacity:0.00}; " +
                    $"AlbumId={item.AlbumId ?? "(пусто)"}; " +
                    $"ArtistId={item.ArtistId ?? "(пусто)"}; " +
                    $"«{item.Title}»");
            }

            if (items.Count > maximumRows)
            {
                report.AppendLine(
                    $"… ещё {items.Count - maximumRows} строк не показано.");
            }
        }
    }
}
