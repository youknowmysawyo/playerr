using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Удаляет устаревшие строки Albums, оставшиеся после перехода
    /// с прежнего способа назначения AlbumId на детерминированный.
    ///
    /// Физические Tracks и TrackArtists не изменяются.
    /// Artwork переносится на актуальный AlbumId перед удалением
    /// старой строки Albums.
    /// </summary>
    internal static class AlbumCatalogDuplicateCleanup
    {
        private sealed class StoredAlbum
        {
            public Guid AlbumId { get; init; }

            public string Title { get; init; } = string.Empty;

            public string? SortTitle { get; init; }

            public uint? Year { get; init; }

            public string? EditionDescription { get; init; }

            public string? ReleaseCountry { get; init; }

            public string? RecordLabel { get; init; }

            public string? CatalogNumber { get; init; }

            public string? Barcode { get; init; }

            public bool IsCompilation { get; init; }

            public string? MusicBrainzReleaseId { get; init; }

            public string? MusicBrainzReleaseGroupId { get; init; }

            public string? Comment { get; init; }
        }


        public static int RemoveSupersededDuplicates(
            SqliteConnection connection,
            SqliteTransaction transaction,
            IReadOnlyList<LibraryAlbumBuildCandidate> candidates)
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));

            if (transaction == null)
                throw new ArgumentNullException(nameof(transaction));

            if (candidates == null)
                throw new ArgumentNullException(nameof(candidates));

            var currentAlbumIds =
                new HashSet<Guid>();

            var currentAlbumsByIdentity =
                new Dictionary<string, Guid>(
                    StringComparer.Ordinal);

            foreach (LibraryAlbumBuildCandidate candidate in candidates)
            {
                AlbumRecord album = candidate.Album;

                currentAlbumIds.Add(album.AlbumId);

                // У сборников в ключ построителя входит положение
                // специального маркера VARIOUS ARTISTS. Оно не хранится
                // в AlbumArtists, поэтому автоматически сопоставлять
                // старые записи сборников здесь небезопасно.
                if (album.IsCompilation)
                    continue;

                Guid[] artistIds =
                    candidate.ArtistLinks
                        .OrderBy(link => link.Position)
                        .ThenBy(link => link.AlbumArtistId)
                        .Select(link => link.ArtistId)
                        .ToArray();

                if (artistIds.Length == 0)
                    continue;

                string identity =
                    BuildIdentityKey(
                        album.Title,
                        album.Year,
                        album.IsCompilation,
                        artistIds);

                if (currentAlbumsByIdentity.TryGetValue(
                    identity,
                    out Guid existingAlbumId) &&
                    existingAlbumId != album.AlbumId)
                {
                    throw new InvalidOperationException(
                        "Построитель сформировал несколько актуальных " +
                        "AlbumId для одной и той же идентичности альбома.");
                }

                currentAlbumsByIdentity[identity] =
                    album.AlbumId;
            }

            if (currentAlbumsByIdentity.Count == 0)
                return 0;

            List<StoredAlbum> storedAlbums =
                ReadStoredAlbums(
                    connection,
                    transaction);

            Dictionary<Guid, Guid[]> artistIdsByAlbum =
                ReadAlbumArtistIds(
                    connection,
                    transaction);

            int removedCount = 0;

            foreach (StoredAlbum storedAlbum in storedAlbums)
            {
                if (currentAlbumIds.Contains(storedAlbum.AlbumId))
                    continue;

                if (!HasNoDistinctEditionMetadata(storedAlbum))
                    continue;

                if (!artistIdsByAlbum.TryGetValue(
                    storedAlbum.AlbumId,
                    out Guid[]? storedArtistIds))
                {
                    storedArtistIds = Array.Empty<Guid>();
                }

                if (storedArtistIds.Length == 0)
                    continue;

                string identity =
                    BuildIdentityKey(
                        storedAlbum.Title,
                        storedAlbum.Year,
                        storedAlbum.IsCompilation,
                        storedArtistIds);

                if (!currentAlbumsByIdentity.TryGetValue(
                    identity,
                    out Guid currentAlbumId) ||
                    currentAlbumId == storedAlbum.AlbumId)
                {
                    continue;
                }

                MoveArtwork(
                    connection,
                    transaction,
                    storedAlbum.AlbumId,
                    currentAlbumId);

                int deletedRows =
                    DeleteAlbum(
                        connection,
                        transaction,
                        storedAlbum.AlbumId);

                if (deletedRows != 1)
                {
                    throw new InvalidOperationException(
                        "Не удалось удалить устаревшую запись альбома '" +
                        storedAlbum.AlbumId +
                        "'. Вся транзакция перестроения будет отменена.");
                }

                removedCount++;
            }

            return removedCount;
        }


        private static bool HasNoDistinctEditionMetadata(
            StoredAlbum album)
        {
            bool sortTitleIsDefault =
                string.IsNullOrWhiteSpace(album.SortTitle) ||
                string.Equals(
                    NormalizeGroupingText(album.SortTitle),
                    NormalizeGroupingText(album.Title),
                    StringComparison.Ordinal);

            return
                !album.IsCompilation &&
                sortTitleIsDefault &&
                string.IsNullOrWhiteSpace(album.EditionDescription) &&
                string.IsNullOrWhiteSpace(album.ReleaseCountry) &&
                string.IsNullOrWhiteSpace(album.RecordLabel) &&
                string.IsNullOrWhiteSpace(album.CatalogNumber) &&
                string.IsNullOrWhiteSpace(album.Barcode) &&
                string.IsNullOrWhiteSpace(album.MusicBrainzReleaseId) &&
                string.IsNullOrWhiteSpace(album.MusicBrainzReleaseGroupId) &&
                string.IsNullOrWhiteSpace(album.Comment);
        }


        private static List<StoredAlbum> ReadStoredAlbums(
            SqliteConnection connection,
            SqliteTransaction transaction)
        {
            using SqliteCommand command =
                connection.CreateCommand();

            command.Transaction = transaction;

            command.CommandText =
                """
                SELECT
                    AlbumId,
                    Title,
                    SortTitle,
                    Year,
                    EditionDescription,
                    ReleaseCountry,
                    RecordLabel,
                    CatalogNumber,
                    Barcode,
                    IsCompilation,
                    MusicBrainzReleaseId,
                    MusicBrainzReleaseGroupId,
                    Comment
                FROM Albums;
                """;

            using SqliteDataReader reader =
                command.ExecuteReader();

            var result =
                new List<StoredAlbum>();

            while (reader.Read())
            {
                uint? year = null;

                if (!reader.IsDBNull(3))
                {
                    long storedYear =
                        reader.GetInt64(3);

                    if (storedYear < 0 ||
                        storedYear > uint.MaxValue)
                    {
                        throw new InvalidOperationException(
                            "В Albums обнаружен год вне диапазона UInt32.");
                    }

                    year = (uint)storedYear;
                }

                result.Add(
                    new StoredAlbum
                    {
                        AlbumId =
                            Guid.Parse(reader.GetString(0)),

                        Title =
                            reader.GetString(1),

                        SortTitle =
                            ReadNullableString(reader, 2),

                        Year =
                            year,

                        EditionDescription =
                            ReadNullableString(reader, 4),

                        ReleaseCountry =
                            ReadNullableString(reader, 5),

                        RecordLabel =
                            ReadNullableString(reader, 6),

                        CatalogNumber =
                            ReadNullableString(reader, 7),

                        Barcode =
                            ReadNullableString(reader, 8),

                        IsCompilation =
                            reader.GetInt64(9) != 0,

                        MusicBrainzReleaseId =
                            ReadNullableString(reader, 10),

                        MusicBrainzReleaseGroupId =
                            ReadNullableString(reader, 11),

                        Comment =
                            ReadNullableString(reader, 12)
                    });
            }

            return result;
        }


        private static Dictionary<Guid, Guid[]> ReadAlbumArtistIds(
            SqliteConnection connection,
            SqliteTransaction transaction)
        {
            using SqliteCommand command =
                connection.CreateCommand();

            command.Transaction = transaction;

            command.CommandText =
                """
                SELECT
                    AlbumId,
                    ArtistId
                FROM AlbumArtists
                ORDER BY
                    AlbumId COLLATE NOCASE ASC,
                    Position ASC,
                    AlbumArtistId ASC;
                """;

            using SqliteDataReader reader =
                command.ExecuteReader();

            var grouped =
                new Dictionary<Guid, List<Guid>>();

            while (reader.Read())
            {
                Guid albumId =
                    Guid.Parse(reader.GetString(0));

                Guid artistId =
                    Guid.Parse(reader.GetString(1));

                if (!grouped.TryGetValue(
                    albumId,
                    out List<Guid>? artistIds))
                {
                    artistIds = new List<Guid>();
                    grouped.Add(albumId, artistIds);
                }

                artistIds.Add(artistId);
            }

            return grouped.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToArray());
        }


        private static string BuildIdentityKey(
            string title,
            uint? year,
            bool isCompilation,
            IReadOnlyList<Guid> artistIds)
        {
            string normalizedTitle =
                NormalizeGroupingText(title);

            var builder =
                new StringBuilder();

            AppendKeyPart(
                builder,
                "TITLE",
                normalizedTitle);

            builder.Append("|YEAR:")
                .Append(
                    year.HasValue
                        ? year.Value.ToString(
                            CultureInfo.InvariantCulture)
                        : "UNKNOWN");

            builder.Append("|COMPILATION:")
                .Append(isCompilation ? "1" : "0");

            builder.Append("|ARTISTS:")
                .Append(
                    artistIds.Count.ToString(
                        CultureInfo.InvariantCulture));

            foreach (Guid artistId in artistIds)
            {
                AppendKeyPart(
                    builder,
                    "ARTIST",
                    artistId.ToString("D"));
            }

            return builder.ToString();
        }


        private static void AppendKeyPart(
            StringBuilder builder,
            string name,
            string value)
        {
            builder.Append('|')
                .Append(name)
                .Append(':')
                .Append(
                    value.Length.ToString(
                        CultureInfo.InvariantCulture))
                .Append(':')
                .Append(value);
        }


        private static string NormalizeGroupingText(
            string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            string normalized =
                value.Normalize(
                    NormalizationForm.FormKC);

            string[] parts =
                normalized.Split(
                    new[]
                    {
                        ' ',
                        '\t',
                        '\r',
                        '\n'
                    },
                    StringSplitOptions.RemoveEmptyEntries);

            return string.Join(
                " ",
                parts).ToUpperInvariant();
        }


        private static void MoveArtwork(
            SqliteConnection connection,
            SqliteTransaction transaction,
            Guid oldAlbumId,
            Guid currentAlbumId)
        {
            using (SqliteCommand demoteCommand =
                connection.CreateCommand())
            {
                demoteCommand.Transaction = transaction;

                demoteCommand.CommandText =
                    """
                    UPDATE AlbumArtwork
                    SET IsPrimary = 0
                    WHERE AlbumId = $OldAlbumId
                      AND ArtworkType = 1
                      AND IsPrimary = 1
                      AND EXISTS
                      (
                          SELECT 1
                          FROM AlbumArtwork AS CurrentArtwork
                          WHERE CurrentArtwork.AlbumId = $CurrentAlbumId
                            AND CurrentArtwork.ArtworkType = 1
                            AND CurrentArtwork.IsPrimary = 1
                      );
                    """;

                demoteCommand.Parameters.AddWithValue(
                    "$OldAlbumId",
                    oldAlbumId.ToString("D"));

                demoteCommand.Parameters.AddWithValue(
                    "$CurrentAlbumId",
                    currentAlbumId.ToString("D"));

                demoteCommand.ExecuteNonQuery();
            }

            using (SqliteCommand moveCommand =
                connection.CreateCommand())
            {
                moveCommand.Transaction = transaction;

                moveCommand.CommandText =
                    """
                    UPDATE AlbumArtwork
                    SET AlbumId = $CurrentAlbumId
                    WHERE AlbumId = $OldAlbumId;
                    """;

                moveCommand.Parameters.AddWithValue(
                    "$CurrentAlbumId",
                    currentAlbumId.ToString("D"));

                moveCommand.Parameters.AddWithValue(
                    "$OldAlbumId",
                    oldAlbumId.ToString("D"));

                moveCommand.ExecuteNonQuery();
            }
        }


        private static int DeleteAlbum(
            SqliteConnection connection,
            SqliteTransaction transaction,
            Guid albumId)
        {
            using SqliteCommand command =
                connection.CreateCommand();

            command.Transaction = transaction;

            command.CommandText =
                """
                DELETE FROM Albums
                WHERE AlbumId = $AlbumId;
                """;

            command.Parameters.AddWithValue(
                "$AlbumId",
                albumId.ToString("D"));

            return command.ExecuteNonQuery();
        }


        private static string? ReadNullableString(
            SqliteDataReader reader,
            int index)
        {
            return reader.IsDBNull(index)
                ? null
                : reader.GetString(index);
        }
    }
}
