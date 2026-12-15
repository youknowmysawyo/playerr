
// Файл: AlbumCatalogRepository.cs

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Результат атомарного сохранения каталога альбомов.
    /// </summary>
    public sealed class AlbumCatalogSaveResult
    {
        public int AlbumCount { get; }

        public int AlbumArtistLinkCount { get; }

        public int AlbumTrackLinkCount { get; }

        internal AlbumCatalogSaveResult(
            int albumCount,
            int albumArtistLinkCount,
            int albumTrackLinkCount)
        {
            AlbumCount = albumCount;
            AlbumArtistLinkCount = albumArtistLinkCount;
            AlbumTrackLinkCount = albumTrackLinkCount;
        }
    }


    /// <summary>
    /// Сохраняет каталог, подготовленный LibraryAlbumBuilder,
    /// одной общей SQLite-транзакцией.
    ///
    /// В одной транзакции выполняются:
    /// - UPSERT Albums;
    /// - полная замена AlbumArtists для затронутых альбомов;
    /// - полная замена AlbumTracks для затронутых альбомов.
    ///
    /// Правила уникальности AlbumId, AlbumArtistId,
    /// AlbumTrackId, позиций и SHA-256 физических копий
    /// проверяются до начала изменения таблиц.
    /// </summary>
    public sealed class AlbumCatalogRepository
    {
        private const int QueryChunkSize = 400;

        private readonly LibraryDatabase _database;
        private readonly object _writeLock;


        public AlbumCatalogRepository(LibraryDatabase database)
        {
            _database = database ??
                throw new ArgumentNullException(nameof(database));

            _writeLock =
                LibraryWriteCoordinator.GetLock(
                    _database.DatabasePath);
        }


        /// <summary>
        /// Атомарно сохраняет все готовые кандидаты из BuildPreview.
        /// Если хотя бы один кандидат заблокирован, пакет не записывается.
        /// </summary>
        public AlbumCatalogSaveResult Save(
            LibraryAlbumBuildPreview preview)
        {
            if (preview == null)
                throw new ArgumentNullException(nameof(preview));

            if (preview.BlockedAlbumCount != 0 ||
                preview.BlockingIssueCount != 0)
            {
                throw new InvalidOperationException(
                    "Каталог содержит заблокированные кандидаты " +
                    "или блокирующие сообщения. Сохранение отменено.");
            }

            if (preview.Albums.Count == 0)
            {
                return new AlbumCatalogSaveResult(0, 0, 0);
            }

            LibraryAlbumBuildCandidate[] candidates =
                preview.Albums.ToArray();

            if (candidates.Any(candidate =>
                candidate == null || !candidate.CanBePersisted))
            {
                throw new InvalidOperationException(
                    "В пакете найден кандидат, не готовый к сохранению.");
            }

            AlbumRecord[] albums =
                candidates
                    .Select(candidate => candidate.Album)
                    .ToArray();

            Dictionary<Guid, AlbumArtistRecord[]> artistLinks =
                candidates.ToDictionary(
                    candidate => candidate.Album.AlbumId,
                    candidate => candidate.ArtistLinks.ToArray());

            Dictionary<Guid, AlbumTrackRecord[]> trackLinks =
                candidates.ToDictionary(
                    candidate => candidate.Album.AlbumId,
                    candidate => candidate.TrackLinks.ToArray());

            ValidateAlbums(albums);

            int artistLinkCount =
                ValidateArtistLinks(artistLinks);

            int trackLinkCount =
                ValidateTrackLinks(trackLinks);

            _database.Initialize();

            lock (_writeLock)
            {
                using SqliteConnection connection =
                    _database.OpenConnection();

                using SqliteTransaction transaction =
                    connection.BeginTransaction();

                // Проверяем внешние ссылки и SHA-256 до первых изменений.
                EnsureArtistsExist(
                    connection,
                    transaction,
                    artistLinks.Values
                        .SelectMany(links => links)
                        .Select(link => link.ArtistId));

                Dictionary<Guid, string?> trackHashes =
                    LoadTrackHashes(
                        connection,
                        transaction,
                        trackLinks.Values
                            .SelectMany(links => links)
                            .Select(link => link.TrackId));

                ValidateNoDuplicateCopies(
                    trackLinks,
                    trackHashes);


                // Все три этапа используют одну connection и transaction.
                UpsertAlbums(
                    connection,
                    transaction,
                    albums);

                ReplaceAlbumArtists(
                    connection,
                    transaction,
                    artistLinks);

                ReplaceAlbumTracks(
                    connection,
                    transaction,
                    trackLinks);


                // Контроль результата выполняется до COMMIT.
                EnsureAlbumRowsExist(
                    connection,
                    transaction,
                    albums.Select(album => album.AlbumId));

                EnsureSavedLinkCounts(
                    connection,
                    transaction,
                    "AlbumArtists",
                    artistLinks.Keys,
                    artistLinkCount);

                EnsureSavedLinkCounts(
                    connection,
                    transaction,
                    "AlbumTracks",
                    trackLinks.Keys,
                    trackLinkCount);

                transaction.Commit();
            }

            return new AlbumCatalogSaveResult(
                albums.Length,
                artistLinkCount,
                trackLinkCount);
        }


        // ------------------------------------------------------------
        // ВАЛИДАЦИЯ ALBUMS
        // ------------------------------------------------------------

        private static void ValidateAlbums(
            IReadOnlyCollection<AlbumRecord> albums)
        {
            var albumIds = new HashSet<Guid>();

            foreach (AlbumRecord album in albums)
            {
                if (album == null)
                {
                    throw new InvalidOperationException(
                        "Пакет содержит пустую запись AlbumRecord.");
                }

                if (album.AlbumId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "AlbumId не может быть пустым.");
                }

                if (!albumIds.Add(album.AlbumId))
                {
                    throw new InvalidOperationException(
                        "В пакете обнаружен повторяющийся AlbumId.");
                }

                if (string.IsNullOrWhiteSpace(album.Title))
                {
                    throw new InvalidOperationException(
                        "Название альбома не может быть пустым.");
                }

                if (album.AddedUtc == default)
                {
                    throw new InvalidOperationException(
                        "AddedUtc альбома не может быть пустым.");
                }
            }
        }


        // ------------------------------------------------------------
        // ВАЛИДАЦИЯ ALBUMARTISTS
        // ------------------------------------------------------------

        private static int ValidateArtistLinks(
            IReadOnlyDictionary<Guid, AlbumArtistRecord[]> replacements)
        {
            int totalLinks = 0;
            var allLinkIds = new HashSet<Guid>();

            foreach (KeyValuePair<Guid, AlbumArtistRecord[]> group
                in replacements)
            {
                Guid albumId = group.Key;
                var positions = new HashSet<int>();

                if (albumId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "AlbumId в пакете AlbumArtists не может быть пустым.");
                }

                foreach (AlbumArtistRecord link in group.Value)
                {
                    if (link == null)
                    {
                        throw new InvalidOperationException(
                            "Список содержит пустую запись AlbumArtistRecord.");
                    }

                    if (link.AlbumArtistId == Guid.Empty)
                    {
                        throw new InvalidOperationException(
                            "AlbumArtistId не может быть пустым.");
                    }

                    if (!allLinkIds.Add(link.AlbumArtistId))
                    {
                        throw new InvalidOperationException(
                            "В пакете обнаружен повторяющийся AlbumArtistId.");
                    }

                    if (link.AlbumId != albumId)
                    {
                        throw new InvalidOperationException(
                            "AlbumId связи AlbumArtists не совпадает с ключом пакета.");
                    }

                    if (link.ArtistId == Guid.Empty)
                    {
                        throw new InvalidOperationException(
                            "ArtistId связи не может быть пустым.");
                    }

                    if (link.Position < 1)
                    {
                        throw new InvalidOperationException(
                            "Позиция исполнителя должна начинаться с 1.");
                    }

                    if (!positions.Add(link.Position))
                    {
                        throw new InvalidOperationException(
                            "Позиции исполнителей одного альбома должны быть уникальными.");
                    }

                    totalLinks++;
                }
            }

            return totalLinks;
        }


        // ------------------------------------------------------------
        // ВАЛИДАЦИЯ ALBUMTRACKS
        // ------------------------------------------------------------

        private static int ValidateTrackLinks(
            IReadOnlyDictionary<Guid, AlbumTrackRecord[]> replacements)
        {
            int totalLinks = 0;
            var allLinkIds = new HashSet<Guid>();

            foreach (KeyValuePair<Guid, AlbumTrackRecord[]> group
                in replacements)
            {
                Guid albumId = group.Key;
                var positions = new HashSet<int>();

                if (albumId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "AlbumId в пакете AlbumTracks не может быть пустым.");
                }

                foreach (AlbumTrackRecord link in group.Value)
                {
                    if (link == null)
                    {
                        throw new InvalidOperationException(
                            "Список содержит пустую запись AlbumTrackRecord.");
                    }

                    if (link.AlbumTrackId == Guid.Empty)
                    {
                        throw new InvalidOperationException(
                            "AlbumTrackId не может быть пустым.");
                    }

                    if (!allLinkIds.Add(link.AlbumTrackId))
                    {
                        throw new InvalidOperationException(
                            "В пакете обнаружен повторяющийся AlbumTrackId.");
                    }

                    if (link.AlbumId != albumId)
                    {
                        throw new InvalidOperationException(
                            "AlbumId связи AlbumTracks не совпадает с ключом пакета.");
                    }

                    if (link.TrackId == Guid.Empty)
                    {
                        throw new InvalidOperationException(
                            "TrackId не может быть пустым.");
                    }

                    if (link.Position < 1)
                    {
                        throw new InvalidOperationException(
                            "Позиция композиции в альбоме начинается с 1.");
                    }

                    if (!positions.Add(link.Position))
                    {
                        throw new InvalidOperationException(
                            "Позиции композиций одного альбома должны быть уникальными.");
                    }

                    if (link.AddedUtc == default)
                    {
                        throw new InvalidOperationException(
                            "AddedUtc связи AlbumTracks не может быть пустым.");
                    }

                    totalLinks++;
                }
            }

            return totalLinks;
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА СУЩЕСТВОВАНИЯ ИСПОЛНИТЕЛЕЙ
        // ------------------------------------------------------------

        private static void EnsureArtistsExist(
            SqliteConnection connection,
            SqliteTransaction transaction,
            IEnumerable<Guid> artistIds)
        {
            Guid[] ids = artistIds
                .Distinct()
                .ToArray();

            var existing = new HashSet<Guid>();

            for (int start = 0; start < ids.Length; start += QueryChunkSize)
            {
                Guid[] chunk = ids
                    .Skip(start)
                    .Take(QueryChunkSize)
                    .ToArray();

                using SqliteCommand command =
                    connection.CreateCommand();

                command.Transaction = transaction;
                command.CommandText =
                    "SELECT ArtistId FROM Artists WHERE ArtistId IN (" +
                    AddGuidParameters(command, chunk) + ");";

                using SqliteDataReader reader = command.ExecuteReader();

                while (reader.Read())
                {
                    existing.Add(Guid.Parse(reader.GetString(0)));
                }
            }

            Guid[] missing = ids
                .Where(id => !existing.Contains(id))
                .ToArray();

            if (missing.Length > 0)
            {
                throw new InvalidOperationException(
                    "Не найдены ArtistRecord для AlbumArtists: " +
                    string.Join(", ", missing));
            }
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ХЕШЕЙ ФИЗИЧЕСКИХ КОМПОЗИЦИЙ
        // ------------------------------------------------------------

        private static Dictionary<Guid, string?> LoadTrackHashes(
            SqliteConnection connection,
            SqliteTransaction transaction,
            IEnumerable<Guid> trackIds)
        {
            Guid[] ids = trackIds
                .Distinct()
                .ToArray();

            var result = new Dictionary<Guid, string?>();

            for (int start = 0; start < ids.Length; start += QueryChunkSize)
            {
                Guid[] chunk = ids
                    .Skip(start)
                    .Take(QueryChunkSize)
                    .ToArray();

                using SqliteCommand command =
                    connection.CreateCommand();

                command.Transaction = transaction;
                command.CommandText =
                    "SELECT TrackId, ContentHashSha256 FROM Tracks WHERE TrackId IN (" +
                    AddGuidParameters(command, chunk) + ");";

                using SqliteDataReader reader = command.ExecuteReader();

                while (reader.Read())
                {
                    Guid trackId = Guid.Parse(reader.GetString(0));

                    string? hash = reader.IsDBNull(1)
                        ? null
                        : NormalizeStoredHash(reader.GetString(1));

                    result[trackId] = hash;
                }
            }

            Guid[] missing = ids
                .Where(id => !result.ContainsKey(id))
                .ToArray();

            if (missing.Length > 0)
            {
                throw new InvalidOperationException(
                    "Не найдены TrackRecord для AlbumTracks: " +
                    string.Join(", ", missing));
            }

            return result;
        }


        // ------------------------------------------------------------
        // ЗАПРЕТ РАЗНЫХ ФИЗИЧЕСКИХ КОПИЙ В ОДНОМ АЛЬБОМЕ
        // ------------------------------------------------------------

        private static void ValidateNoDuplicateCopies(
            IReadOnlyDictionary<Guid, AlbumTrackRecord[]> replacements,
            IReadOnlyDictionary<Guid, string?> trackHashes)
        {
            foreach (KeyValuePair<Guid, AlbumTrackRecord[]> album
                in replacements)
            {
                var firstTrackByHash =
                    new Dictionary<string, Guid>(StringComparer.Ordinal);

                foreach (AlbumTrackRecord link in album.Value)
                {
                    string? hash = trackHashes[link.TrackId];

                    if (string.IsNullOrEmpty(hash))
                        continue;

                    if (firstTrackByHash.TryGetValue(
                        hash,
                        out Guid existingTrackId))
                    {
                        if (existingTrackId != link.TrackId)
                        {
                            throw new InvalidOperationException(
                                "В альбоме '" + album.Key +
                                "' обнаружены разные физические файлы " +
                                "с одинаковым SHA-256. Оставьте один TrackId.");
                        }
                    }
                    else
                    {
                        firstTrackByHash.Add(hash, link.TrackId);
                    }
                }
            }
        }


        // ------------------------------------------------------------
        // UPSERT ALBUMS
        // ------------------------------------------------------------

        private static void UpsertAlbums(
            SqliteConnection connection,
            SqliteTransaction transaction,
            IReadOnlyList<AlbumRecord> albums)
        {
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO Albums
                (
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
                    Comment,
                    AddedUtc,
                    LastUpdatedUtc
                )
                VALUES
                (
                    $AlbumId,
                    $Title,
                    $SortTitle,
                    $Year,
                    $EditionDescription,
                    $ReleaseCountry,
                    $RecordLabel,
                    $CatalogNumber,
                    $Barcode,
                    $IsCompilation,
                    $MusicBrainzReleaseId,
                    $MusicBrainzReleaseGroupId,
                    $Comment,
                    $AddedUtc,
                    $LastUpdatedUtc
                )
                ON CONFLICT(AlbumId)
                DO UPDATE SET
                    Title = excluded.Title,
                    SortTitle = excluded.SortTitle,
                    Year = excluded.Year,
                    EditionDescription = excluded.EditionDescription,
                    ReleaseCountry = excluded.ReleaseCountry,
                    RecordLabel = excluded.RecordLabel,
                    CatalogNumber = excluded.CatalogNumber,
                    Barcode = excluded.Barcode,
                    IsCompilation = excluded.IsCompilation,
                    MusicBrainzReleaseId = excluded.MusicBrainzReleaseId,
                    MusicBrainzReleaseGroupId = excluded.MusicBrainzReleaseGroupId,
                    Comment = excluded.Comment,
                    LastUpdatedUtc = excluded.LastUpdatedUtc;
                """;

            AddParameter(command, "$AlbumId", SqliteType.Text);
            AddParameter(command, "$Title", SqliteType.Text);
            AddParameter(command, "$SortTitle", SqliteType.Text);
            AddParameter(command, "$Year", SqliteType.Integer);
            AddParameter(command, "$EditionDescription", SqliteType.Text);
            AddParameter(command, "$ReleaseCountry", SqliteType.Text);
            AddParameter(command, "$RecordLabel", SqliteType.Text);
            AddParameter(command, "$CatalogNumber", SqliteType.Text);
            AddParameter(command, "$Barcode", SqliteType.Text);
            AddParameter(command, "$IsCompilation", SqliteType.Integer);
            AddParameter(command, "$MusicBrainzReleaseId", SqliteType.Text);
            AddParameter(command, "$MusicBrainzReleaseGroupId", SqliteType.Text);
            AddParameter(command, "$Comment", SqliteType.Text);
            AddParameter(command, "$AddedUtc", SqliteType.Text);
            AddParameter(command, "$LastUpdatedUtc", SqliteType.Text);
            command.Prepare();

            foreach (AlbumRecord album in albums)
            {
                SetParameter(command, "$AlbumId", album.AlbumId.ToString("D"));
                SetParameter(command, "$Title", album.Title.Trim());
                SetParameter(command, "$SortTitle", NormalizeOptionalText(album.SortTitle));
                SetParameter(command, "$Year", album.Year.HasValue ? (long)album.Year.Value : null);
                SetParameter(command, "$EditionDescription", NormalizeOptionalText(album.EditionDescription));
                SetParameter(command, "$ReleaseCountry", NormalizeOptionalText(album.ReleaseCountry));
                SetParameter(command, "$RecordLabel", NormalizeOptionalText(album.RecordLabel));
                SetParameter(command, "$CatalogNumber", NormalizeOptionalText(album.CatalogNumber));
                SetParameter(command, "$Barcode", NormalizeOptionalText(album.Barcode));
                SetParameter(command, "$IsCompilation", album.IsCompilation ? 1 : 0);
                SetParameter(command, "$MusicBrainzReleaseId", NormalizeOptionalText(album.MusicBrainzReleaseId));
                SetParameter(command, "$MusicBrainzReleaseGroupId", NormalizeOptionalText(album.MusicBrainzReleaseGroupId));
                SetParameter(command, "$Comment", NormalizeOptionalText(album.Comment));
                SetParameter(command, "$AddedUtc", FormatDate(album.AddedUtc));
                SetParameter(command, "$LastUpdatedUtc", FormatDate(album.LastUpdatedUtc));
                command.ExecuteNonQuery();
            }
        }


        // ------------------------------------------------------------
        // ПОЛНАЯ ЗАМЕНА ALBUMARTISTS В ТОЙ ЖЕ ТРАНЗАКЦИИ
        // ------------------------------------------------------------

        private static void ReplaceAlbumArtists(
            SqliteConnection connection,
            SqliteTransaction transaction,
            IReadOnlyDictionary<Guid, AlbumArtistRecord[]> replacements)
        {
            using SqliteCommand deleteCommand = connection.CreateCommand();
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText =
                "DELETE FROM AlbumArtists WHERE AlbumId = $AlbumId;";
            deleteCommand.Parameters.Add("$AlbumId", SqliteType.Text);
            deleteCommand.Prepare();

            using SqliteCommand insertCommand = connection.CreateCommand();
            insertCommand.Transaction = transaction;
            insertCommand.CommandText =
                """
                INSERT INTO AlbumArtists
                (
                    AlbumArtistId,
                    AlbumId,
                    ArtistId,
                    Position,
                    CreditName
                )
                VALUES
                (
                    $AlbumArtistId,
                    $AlbumId,
                    $ArtistId,
                    $Position,
                    $CreditName
                );
                """;

            AddParameter(insertCommand, "$AlbumArtistId", SqliteType.Text);
            AddParameter(insertCommand, "$AlbumId", SqliteType.Text);
            AddParameter(insertCommand, "$ArtistId", SqliteType.Text);
            AddParameter(insertCommand, "$Position", SqliteType.Integer);
            AddParameter(insertCommand, "$CreditName", SqliteType.Text);
            insertCommand.Prepare();

            foreach (KeyValuePair<Guid, AlbumArtistRecord[]> group in replacements)
            {
                deleteCommand.Parameters["$AlbumId"].Value = group.Key.ToString("D");
                deleteCommand.ExecuteNonQuery();

                foreach (AlbumArtistRecord link in group.Value)
                {
                    insertCommand.Parameters["$AlbumArtistId"].Value = link.AlbumArtistId.ToString("D");
                    insertCommand.Parameters["$AlbumId"].Value = link.AlbumId.ToString("D");
                    insertCommand.Parameters["$ArtistId"].Value = link.ArtistId.ToString("D");
                    insertCommand.Parameters["$Position"].Value = link.Position;
                    insertCommand.Parameters["$CreditName"].Value =
                        NormalizeOptionalText(link.CreditName) ?? (object)DBNull.Value;

                    insertCommand.ExecuteNonQuery();
                }
            }
        }


        // ------------------------------------------------------------
        // ПОЛНАЯ ЗАМЕНА ALBUMTRACKS В ТОЙ ЖЕ ТРАНЗАКЦИИ
        // ------------------------------------------------------------

        private static void ReplaceAlbumTracks(
            SqliteConnection connection,
            SqliteTransaction transaction,
            IReadOnlyDictionary<Guid, AlbumTrackRecord[]> replacements)
        {
            using SqliteCommand deleteCommand = connection.CreateCommand();
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText =
                "DELETE FROM AlbumTracks WHERE AlbumId = $AlbumId;";
            deleteCommand.Parameters.Add("$AlbumId", SqliteType.Text);
            deleteCommand.Prepare();

            using SqliteCommand insertCommand = connection.CreateCommand();
            insertCommand.Transaction = transaction;
            insertCommand.CommandText =
                """
                INSERT INTO AlbumTracks
                (
                    AlbumTrackId,
                    AlbumId,
                    TrackId,
                    Position,
                    DiscNumber,
                    TrackNumber,
                    AddedUtc
                )
                VALUES
                (
                    $AlbumTrackId,
                    $AlbumId,
                    $TrackId,
                    $Position,
                    $DiscNumber,
                    $TrackNumber,
                    $AddedUtc
                );
                """;

            AddParameter(insertCommand, "$AlbumTrackId", SqliteType.Text);
            AddParameter(insertCommand, "$AlbumId", SqliteType.Text);
            AddParameter(insertCommand, "$TrackId", SqliteType.Text);
            AddParameter(insertCommand, "$Position", SqliteType.Integer);
            AddParameter(insertCommand, "$DiscNumber", SqliteType.Integer);
            AddParameter(insertCommand, "$TrackNumber", SqliteType.Integer);
            AddParameter(insertCommand, "$AddedUtc", SqliteType.Text);
            insertCommand.Prepare();

            foreach (KeyValuePair<Guid, AlbumTrackRecord[]> group in replacements)
            {
                deleteCommand.Parameters["$AlbumId"].Value = group.Key.ToString("D");
                deleteCommand.ExecuteNonQuery();

                foreach (AlbumTrackRecord link in group.Value)
                {
                    insertCommand.Parameters["$AlbumTrackId"].Value = link.AlbumTrackId.ToString("D");
                    insertCommand.Parameters["$AlbumId"].Value = link.AlbumId.ToString("D");
                    insertCommand.Parameters["$TrackId"].Value = link.TrackId.ToString("D");
                    insertCommand.Parameters["$Position"].Value = link.Position;
                    insertCommand.Parameters["$DiscNumber"].Value = ToNullableLong(link.DiscNumber) ?? (object)DBNull.Value;
                    insertCommand.Parameters["$TrackNumber"].Value = ToNullableLong(link.TrackNumber) ?? (object)DBNull.Value;
                    insertCommand.Parameters["$AddedUtc"].Value = FormatDate(link.AddedUtc);

                    insertCommand.ExecuteNonQuery();
                }
            }
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА СОХРАНЁННЫХ СТРОК В ТРАНЗАКЦИИ
        // ------------------------------------------------------------

        private static void EnsureAlbumRowsExist(
            SqliteConnection connection,
            SqliteTransaction transaction,
            IEnumerable<Guid> albumIds)
        {
            Guid[] ids = albumIds.Distinct().ToArray();
            int found = CountRowsByAlbumIds(
                connection,
                transaction,
                "Albums",
                ids);

            if (found != ids.Length)
            {
                throw new InvalidOperationException(
                    "После UPSERT не все записи Albums доступны.");
            }
        }


        private static void EnsureSavedLinkCounts(
            SqliteConnection connection,
            SqliteTransaction transaction,
            string tableName,
            IEnumerable<Guid> albumIds,
            int expectedCount)
        {
            if (tableName != "AlbumArtists" && tableName != "AlbumTracks")
                throw new ArgumentOutOfRangeException(nameof(tableName));

            int actualCount = CountRowsByAlbumIds(
                connection,
                transaction,
                tableName,
                albumIds.Distinct().ToArray());

            if (actualCount != expectedCount)
            {
                throw new InvalidOperationException(
                    $"Проверка {tableName} до COMMIT не пройдена. " +
                    $"Ожидалось: {expectedCount}. Получено: {actualCount}.");
            }
        }


        private static int CountRowsByAlbumIds(
            SqliteConnection connection,
            SqliteTransaction transaction,
            string tableName,
            IReadOnlyList<Guid> albumIds)
        {
            if (tableName != "Albums" &&
                tableName != "AlbumArtists" &&
                tableName != "AlbumTracks")
            {
                throw new ArgumentOutOfRangeException(nameof(tableName));
            }

            int total = 0;

            for (int start = 0; start < albumIds.Count; start += QueryChunkSize)
            {
                Guid[] chunk = albumIds
                    .Skip(start)
                    .Take(QueryChunkSize)
                    .ToArray();

                using SqliteCommand command = connection.CreateCommand();
                command.Transaction = transaction;

                string parameterNames = AddGuidParameters(command, chunk);
                command.CommandText =
                    $"SELECT COUNT(*) FROM {tableName} WHERE AlbumId IN ({parameterNames});";

                total = checked(total + Convert.ToInt32(
                    command.ExecuteScalar(),
                    CultureInfo.InvariantCulture));
            }

            return total;
        }


        // ------------------------------------------------------------
        // GUID-ПАРАМЕТРЫ
        // ------------------------------------------------------------

        private static string AddGuidParameters(
            SqliteCommand command,
            IReadOnlyList<Guid> ids)
        {
            var names = new List<string>(ids.Count);

            for (int i = 0; i < ids.Count; i++)
            {
                string name = "$Id" + i.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
                command.Parameters.AddWithValue(name, ids[i].ToString("D"));
            }

            return string.Join(", ", names);
        }


        // ------------------------------------------------------------
        // SQLITE И ТЕКСТОВЫЕ ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ
        // ------------------------------------------------------------

        private static string? NormalizeStoredHash(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return value.Trim().ToUpperInvariant();
        }


        private static object? ToNullableLong(uint? value)
        {
            return value.HasValue
                ? (long)value.Value
                : null;
        }


        private static void AddParameter(
            SqliteCommand command,
            string name,
            SqliteType type)
        {
            command.Parameters.Add(name, type);
        }


        private static void SetParameter(
            SqliteCommand command,
            string name,
            object? value)
        {
            command.Parameters[name].Value = value ?? DBNull.Value;
        }


        private static string? NormalizeOptionalText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return value.Trim();
        }


        private static string FormatDate(DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString(
                "O",
                CultureInfo.InvariantCulture);
        }


        private static string? FormatDate(DateTimeOffset? value)
        {
            return value.HasValue
                ? FormatDate(value.Value)
                : null;
        }
    }
}
