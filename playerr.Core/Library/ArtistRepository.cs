
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Обеспечивает чтение и запись исполнителей музыкальной библиотеки.
    ///
    /// Основные операции записи выполняются в транзакциях.
    ///
    /// Идентичность исполнителя определяется по ArtistId,
    /// а не по отображаемому имени.
    ///
    /// Поиск учитывает нормализованные имена и подтверждённые
    /// альтернативные написания.
    ///
    /// Класс не зависит от WPF и не блокирует UI самостоятельно.
    /// </summary>
    public sealed class ArtistRepository
    {
        private readonly LibraryDatabase _database;
        private readonly object _writeLock;

        private const int MusicBrainzQueryChunkSize = 400;


        // ------------------------------------------------------------
        // КОНСТРУКТОР
        // ------------------------------------------------------------

        public ArtistRepository(LibraryDatabase database)
        {
            _database = database ??
                throw new ArgumentNullException(nameof(database));

            _writeLock =
                LibraryWriteCoordinator.GetLock(
                    _database.DatabasePath);
        }


        // ------------------------------------------------------------
        // ПАКЕТНОЕ СОХРАНЕНИЕ ИСПОЛНИТЕЛЕЙ
        // ------------------------------------------------------------

        public int UpsertMany(IEnumerable<ArtistRecord> artists)
        {
            if (artists == null)
                throw new ArgumentNullException(nameof(artists));

            ArtistRecord[] records = artists.ToArray();

            ValidateArtists(records);

            if (records.Length == 0)
                return 0;

            _database.Initialize();

            lock (_writeLock)
            {
                using SqliteConnection connection =
                    _database.OpenConnection();

                using SqliteTransaction transaction =
                    connection.BeginTransaction();

                EnsureMusicBrainzIdsDoNotConflict(
                    connection,
                    transaction,
                    records);

                using SqliteCommand command =
                    connection.CreateCommand();

                command.Transaction = transaction;
                command.CommandText = ArtistUpsertSql;

                PrepareArtistParameters(command);
                command.Prepare();

                foreach (ArtistRecord artist in records)
                {
                    SetArtistParameters(command, artist);
                    command.ExecuteNonQuery();
                }

                transaction.Commit();
            }

            return records.Length;
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ВСЕХ ИСПОЛНИТЕЛЕЙ
        // ------------------------------------------------------------

        public IReadOnlyList<ArtistRecord> GetArtistsOrdered(
            int? limit = null,
            int offset = 0)
        {
            ValidatePagination(limit, offset);

            if (limit == 0)
                return Array.Empty<ArtistRecord>();

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                BuildArtistSelectSql(limit, offset);

            AddPaginationParameters(
                command,
                limit,
                offset);

            using SqliteDataReader reader =
                command.ExecuteReader();

            return ReadArtists(reader);
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ИСПОЛНИТЕЛЯ ПО ИДЕНТИФИКАТОРУ
        // ------------------------------------------------------------

        public ArtistRecord? GetArtistById(Guid artistId)
        {
            if (artistId == Guid.Empty)
            {
                throw new ArgumentException(
                    "ArtistId не может быть пустым.",
                    nameof(artistId));
            }

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            // Важно: между базовой частью запроса и WHERE
            // обязательно должен быть разделитель.
            command.CommandText =
                ArtistSelectSql
                + "\n"
                + """
                  WHERE ArtistId = $ArtistId
                  LIMIT 1;
                  """;

            command.Parameters.AddWithValue(
                "$ArtistId",
                artistId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            return reader.Read()
                ? ReadArtist(reader)
                : null;
        }


        // ------------------------------------------------------------
        // ПОИСК ПО ИМЕНИ И ПОДТВЕРЖДЁННЫМ ПСЕВДОНИМАМ
        // ------------------------------------------------------------

        public IReadOnlyList<ArtistRecord> FindArtistsByName(
            string name)
        {
            if (name == null)
                throw new ArgumentNullException(nameof(name));

            string normalizedName =
                ArtistNameNormalizer.Normalize(name);

            if (normalizedName.Length == 0)
                return Array.Empty<ArtistRecord>();

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    A.ArtistId,
                    A.Name,
                    A.SortName,
                    A.Disambiguation,
                    A.MusicBrainzArtistId,
                    A.AddedUtc,
                    A.LastUpdatedUtc

                FROM Artists A

                WHERE
                    A.NormalizedName = $NormalizedName

                    OR EXISTS
                    (
                        SELECT 1
                        FROM ArtistAliases AA
                        WHERE AA.ArtistId = A.ArtistId
                          AND AA.NormalizedName = $NormalizedName
                    )

                ORDER BY
                    COALESCE(
                        NULLIF(TRIM(A.SortName), ''),
                        A.Name
                    ) COLLATE NOCASE ASC,
                    A.Name COLLATE NOCASE ASC,
                    A.ArtistId ASC;
                """;

            command.Parameters.AddWithValue(
                "$NormalizedName",
                normalizedName);

            using SqliteDataReader reader =
                command.ExecuteReader();

            return ReadArtists(reader);
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ПОДТВЕРЖДЁННЫХ ПСЕВДОНИМОВ
        // ------------------------------------------------------------

        public IReadOnlyList<ArtistAliasRecord> GetAliasesForArtist(
            Guid artistId)
        {
            if (artistId == Guid.Empty)
            {
                throw new ArgumentException(
                    "ArtistId не может быть пустым.",
                    nameof(artistId));
            }

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    ArtistAliasId,
                    ArtistId,
                    Name,
                    AddedUtc

                FROM ArtistAliases

                WHERE ArtistId = $ArtistId

                ORDER BY
                    NormalizedName COLLATE NOCASE ASC,
                    Name COLLATE NOCASE ASC,
                    ArtistAliasId ASC;
                """;

            command.Parameters.AddWithValue(
                "$ArtistId",
                artistId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            var result = new List<ArtistAliasRecord>();

            while (reader.Read())
            {
                result.Add(new ArtistAliasRecord
                {
                    ArtistAliasId =
                        Guid.Parse(reader.GetString(0)),

                    ArtistId =
                        Guid.Parse(reader.GetString(1)),

                    Name =
                        reader.GetString(2),

                    AddedUtc =
                        ReadRequiredDate(reader, 3)
                });
            }

            return result;
        }


        // ------------------------------------------------------------
        // ДОБАВЛЕНИЕ ОДНОГО ПСЕВДОНИМА
        // ------------------------------------------------------------

        public void AddAlias(ArtistAliasRecord alias)
        {
            if (alias == null)
                throw new ArgumentNullException(nameof(alias));

            AddAliases(new[] { alias });
        }


        // ------------------------------------------------------------
        // ПАКЕТНОЕ ДОБАВЛЕНИЕ ПСЕВДОНИМОВ
        // ------------------------------------------------------------

        public int AddAliases(
            IEnumerable<ArtistAliasRecord> aliases)
        {
            if (aliases == null)
                throw new ArgumentNullException(nameof(aliases));

            ArtistAliasRecord[] records = aliases.ToArray();

            var normalizedAliases =
                ValidateAliases(records);

            if (records.Length == 0)
                return 0;

            _database.Initialize();

            lock (_writeLock)
            {
                using SqliteConnection connection =
                    _database.OpenConnection();

                using SqliteTransaction transaction =
                    connection.BeginTransaction();

                using SqliteCommand artistCheckCommand =
                    connection.CreateCommand();

                artistCheckCommand.Transaction = transaction;

                artistCheckCommand.CommandText =
                    """
                    SELECT NormalizedName
                    FROM Artists
                    WHERE ArtistId = $ArtistId
                    LIMIT 1;
                    """;

                artistCheckCommand.Parameters.Add(
                    "$ArtistId",
                    SqliteType.Text);

                artistCheckCommand.Prepare();


                using SqliteCommand aliasCheckCommand =
                    connection.CreateCommand();

                aliasCheckCommand.Transaction = transaction;

                aliasCheckCommand.CommandText =
                    """
                    SELECT 1
                    FROM ArtistAliases
                    WHERE ArtistId = $ArtistId
                      AND NormalizedName = $NormalizedName
                    LIMIT 1;
                    """;

                aliasCheckCommand.Parameters.Add(
                    "$ArtistId",
                    SqliteType.Text);

                aliasCheckCommand.Parameters.Add(
                    "$NormalizedName",
                    SqliteType.Text);

                aliasCheckCommand.Prepare();


                using SqliteCommand insertCommand =
                    connection.CreateCommand();

                insertCommand.Transaction = transaction;

                insertCommand.CommandText =
                    """
                    INSERT INTO ArtistAliases
                    (
                        ArtistAliasId,
                        ArtistId,
                        Name,
                        NormalizedName,
                        AddedUtc
                    )
                    VALUES
                    (
                        $ArtistAliasId,
                        $ArtistId,
                        $Name,
                        $NormalizedName,
                        $AddedUtc
                    );
                    """;

                insertCommand.Parameters.Add(
                    "$ArtistAliasId",
                    SqliteType.Text);

                insertCommand.Parameters.Add(
                    "$ArtistId",
                    SqliteType.Text);

                insertCommand.Parameters.Add(
                    "$Name",
                    SqliteType.Text);

                insertCommand.Parameters.Add(
                    "$NormalizedName",
                    SqliteType.Text);

                insertCommand.Parameters.Add(
                    "$AddedUtc",
                    SqliteType.Text);

                insertCommand.Prepare();


                for (int i = 0; i < records.Length; i++)
                {
                    ArtistAliasRecord alias = records[i];

                    string normalizedName =
                        normalizedAliases[i];

                    artistCheckCommand.Parameters[
                        "$ArtistId"].Value =
                        alias.ArtistId.ToString("D");

                    object? artistResult =
                        artistCheckCommand.ExecuteScalar();

                    if (artistResult is not string canonicalName)
                    {
                        throw new InvalidOperationException(
                            "Невозможно добавить псевдоним: " +
                            "исполнитель с ArtistId '" +
                            alias.ArtistId +
                            "' не найден.");
                    }

                    if (string.Equals(
                        canonicalName,
                        normalizedName,
                        StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            "Псевдоним '" +
                            alias.Name +
                            "' после нормализации совпадает " +
                            "с основным именем этого исполнителя.");
                    }


                    aliasCheckCommand.Parameters[
                        "$ArtistId"].Value =
                        alias.ArtistId.ToString("D");

                    aliasCheckCommand.Parameters[
                        "$NormalizedName"].Value =
                        normalizedName;

                    if (aliasCheckCommand.ExecuteScalar() != null)
                    {
                        throw new InvalidOperationException(
                            "Такой псевдоним уже существует " +
                            "у этого исполнителя: '" +
                            alias.Name +
                            "'.");
                    }


                    insertCommand.Parameters[
                        "$ArtistAliasId"].Value =
                        alias.ArtistAliasId.ToString("D");

                    insertCommand.Parameters[
                        "$ArtistId"].Value =
                        alias.ArtistId.ToString("D");

                    insertCommand.Parameters[
                        "$Name"].Value =
                        alias.Name.Trim();

                    insertCommand.Parameters[
                        "$NormalizedName"].Value =
                        normalizedName;

                    insertCommand.Parameters[
                        "$AddedUtc"].Value =
                        FormatDate(alias.AddedUtc);

                    insertCommand.ExecuteNonQuery();
                }

                transaction.Commit();
            }

            return records.Length;
        }


        // ------------------------------------------------------------
        // УДАЛЕНИЕ ПОДТВЕРЖДЁННОГО ПСЕВДОНИМА
        // ------------------------------------------------------------

        public bool RemoveAlias(Guid artistAliasId)
        {
            if (artistAliasId == Guid.Empty)
            {
                throw new ArgumentException(
                    "ArtistAliasId не может быть пустым.",
                    nameof(artistAliasId));
            }

            _database.Initialize();

            lock (_writeLock)
            {
                using SqliteConnection connection =
                    _database.OpenConnection();

                using SqliteTransaction transaction =
                    connection.BeginTransaction();

                using SqliteCommand command =
                    connection.CreateCommand();

                command.Transaction = transaction;

                command.CommandText =
                    """
                    DELETE FROM ArtistAliases
                    WHERE ArtistAliasId = $ArtistAliasId;
                    """;

                command.Parameters.AddWithValue(
                    "$ArtistAliasId",
                    artistAliasId.ToString("D"));

                int affectedRows =
                    command.ExecuteNonQuery();

                transaction.Commit();

                return affectedRows > 0;
            }
        }


        // ------------------------------------------------------------
        // ПОИСК ПО MUSICBRAINZ ID
        // ------------------------------------------------------------

        public ArtistRecord? GetArtistByMusicBrainzId(
            string musicBrainzArtistId)
        {
            string normalizedId =
                NormalizeMusicBrainzId(musicBrainzArtistId)
                ?? throw new ArgumentException(
                    "MusicBrainzArtistId не может быть пустым.",
                    nameof(musicBrainzArtistId));

            IReadOnlyDictionary<string, Guid> matches =
                GetArtistIdsByMusicBrainzIds(
                    new[] { normalizedId });

            if (!matches.TryGetValue(
                normalizedId,
                out Guid artistId))
            {
                return null;
            }

            return GetArtistById(artistId);
        }


        public IReadOnlyDictionary<string, Guid>
            GetArtistIdsByMusicBrainzIds(
                IEnumerable<string> musicBrainzArtistIds)
        {
            if (musicBrainzArtistIds == null)
            {
                throw new ArgumentNullException(
                    nameof(musicBrainzArtistIds));
            }

            var requestedIds = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            foreach (string? id in musicBrainzArtistIds)
            {
                string? normalizedId =
                    NormalizeMusicBrainzId(id);

                if (normalizedId != null)
                    requestedIds.Add(normalizedId);
            }

            var result = new Dictionary<string, Guid>(
                StringComparer.OrdinalIgnoreCase);

            if (requestedIds.Count == 0)
                return result;

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            string[] ids = requestedIds.ToArray();

            for (int start = 0;
                 start < ids.Length;
                 start += MusicBrainzQueryChunkSize)
            {
                string[] chunk = ids
                    .Skip(start)
                    .Take(MusicBrainzQueryChunkSize)
                    .ToArray();

                using SqliteCommand command =
                    connection.CreateCommand();

                var parameterNames = new List<string>();

                for (int i = 0; i < chunk.Length; i++)
                {
                    string parameterName = "$id" + i;

                    parameterNames.Add(parameterName);

                    command.Parameters.AddWithValue(
                        parameterName,
                        chunk[i]);
                }

                command.CommandText =
                    """
                    SELECT MusicBrainzArtistId, ArtistId
                    FROM Artists
                    WHERE MusicBrainzArtistId COLLATE NOCASE IN (
                    """
                    + string.Join(", ", parameterNames)
                    + ");";

                using SqliteDataReader reader =
                    command.ExecuteReader();

                while (reader.Read())
                {
                    string storedId =
                        NormalizeMusicBrainzId(
                            reader.GetString(0))
                        ?? throw new InvalidDataException(
                            "В базе обнаружен пустой MusicBrainzArtistId.");

                    Guid artistId =
                        Guid.Parse(reader.GetString(1));

                    if (result.TryGetValue(
                        storedId,
                        out Guid existingArtistId))
                    {
                        if (existingArtistId != artistId)
                        {
                            throw new InvalidDataException(
                                "MusicBrainzArtistId '" +
                                storedId +
                                "' принадлежит нескольким исполнителям.");
                        }

                        continue;
                    }

                    result.Add(storedId, artistId);
                }
            }

            return result;
        }


        // ------------------------------------------------------------
        // КОЛИЧЕСТВО ИСПОЛНИТЕЛЕЙ
        // ------------------------------------------------------------

        public long GetArtistCount()
        {
            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                "SELECT COUNT(*) FROM Artists;";

            return Convert.ToInt64(
                command.ExecuteScalar(),
                CultureInfo.InvariantCulture);
        }


        // ------------------------------------------------------------
        // SQL: СОХРАНЕНИЕ ИСПОЛНИТЕЛЕЙ
        // ------------------------------------------------------------

        private const string ArtistUpsertSql =
            """
            INSERT INTO Artists
            (
                ArtistId,
                Name,
                NormalizedName,
                SortName,
                Disambiguation,
                MusicBrainzArtistId,
                AddedUtc,
                LastUpdatedUtc
            )
            VALUES
            (
                $ArtistId,
                $Name,
                $NormalizedName,
                $SortName,
                $Disambiguation,
                $MusicBrainzArtistId,
                $AddedUtc,
                $LastUpdatedUtc
            )
            ON CONFLICT(ArtistId)
            DO UPDATE SET
                Name = excluded.Name,
                NormalizedName = excluded.NormalizedName,
                SortName = excluded.SortName,
                Disambiguation = excluded.Disambiguation,
                MusicBrainzArtistId = excluded.MusicBrainzArtistId,
                LastUpdatedUtc = excluded.LastUpdatedUtc;
            """;


        private static void PrepareArtistParameters(
            SqliteCommand command)
        {
            command.Parameters.Add(
                "$ArtistId",
                SqliteType.Text);

            command.Parameters.Add(
                "$Name",
                SqliteType.Text);

            command.Parameters.Add(
                "$NormalizedName",
                SqliteType.Text);

            command.Parameters.Add(
                "$SortName",
                SqliteType.Text);

            command.Parameters.Add(
                "$Disambiguation",
                SqliteType.Text);

            command.Parameters.Add(
                "$MusicBrainzArtistId",
                SqliteType.Text);

            command.Parameters.Add(
                "$AddedUtc",
                SqliteType.Text);

            command.Parameters.Add(
                "$LastUpdatedUtc",
                SqliteType.Text);
        }


        private static void SetArtistParameters(
            SqliteCommand command,
            ArtistRecord artist)
        {
            string cleanName = artist.Name.Trim();

            SetParameter(
                command,
                "$ArtistId",
                artist.ArtistId.ToString("D"));

            SetParameter(
                command,
                "$Name",
                cleanName);

            SetParameter(
                command,
                "$NormalizedName",
                ArtistNameNormalizer.Normalize(cleanName));

            SetParameter(
                command,
                "$SortName",
                NormalizeOptionalText(artist.SortName));

            SetParameter(
                command,
                "$Disambiguation",
                NormalizeOptionalText(artist.Disambiguation));

            SetParameter(
                command,
                "$MusicBrainzArtistId",
                NormalizeMusicBrainzId(
                    artist.MusicBrainzArtistId));

            SetParameter(
                command,
                "$AddedUtc",
                FormatDate(artist.AddedUtc));

            SetParameter(
                command,
                "$LastUpdatedUtc",
                FormatDate(artist.LastUpdatedUtc));
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА УНИКАЛЬНОСТИ MUSICBRAINZ ID
        // ------------------------------------------------------------

        private static void EnsureMusicBrainzIdsDoNotConflict(
            SqliteConnection connection,
            SqliteTransaction transaction,
            IReadOnlyCollection<ArtistRecord> records)
        {
            var requestedIds = new Dictionary<string, Guid>(
                StringComparer.OrdinalIgnoreCase);

            foreach (ArtistRecord artist in records)
            {
                string? musicBrainzId =
                    NormalizeMusicBrainzId(
                        artist.MusicBrainzArtistId);

                if (musicBrainzId != null)
                {
                    requestedIds.Add(
                        musicBrainzId,
                        artist.ArtistId);
                }
            }

            if (requestedIds.Count == 0)
                return;

            string[] ids = requestedIds.Keys.ToArray();

            for (int start = 0;
                 start < ids.Length;
                 start += MusicBrainzQueryChunkSize)
            {
                string[] chunk = ids
                    .Skip(start)
                    .Take(MusicBrainzQueryChunkSize)
                    .ToArray();

                using SqliteCommand command =
                    connection.CreateCommand();

                command.Transaction = transaction;

                var parameterNames = new List<string>();

                for (int i = 0; i < chunk.Length; i++)
                {
                    string parameterName = "$id" + i;

                    parameterNames.Add(parameterName);

                    command.Parameters.AddWithValue(
                        parameterName,
                        chunk[i]);
                }

                command.CommandText =
                    """
                    SELECT MusicBrainzArtistId, ArtistId
                    FROM Artists
                    WHERE MusicBrainzArtistId COLLATE NOCASE IN (
                    """
                    + string.Join(", ", parameterNames)
                    + ");";

                using SqliteDataReader reader =
                    command.ExecuteReader();

                while (reader.Read())
                {
                    string storedMusicBrainzId =
                        NormalizeMusicBrainzId(
                            reader.GetString(0))
                        ?? throw new InvalidDataException(
                            "В базе обнаружен пустой MusicBrainzArtistId.");

                    Guid storedArtistId =
                        Guid.Parse(reader.GetString(1));

                    if (!requestedIds.TryGetValue(
                        storedMusicBrainzId,
                        out Guid requestedArtistId))
                    {
                        continue;
                    }

                    if (storedArtistId != requestedArtistId)
                    {
                        throw new InvalidOperationException(
                            "MusicBrainzArtistId '" +
                            storedMusicBrainzId +
                            "' уже принадлежит другому ArtistId. " +
                            "Для обновления необходимо использовать " +
                            "существующий идентификатор исполнителя.");
                    }
                }
            }
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ПСЕВДОНИМОВ
        // ------------------------------------------------------------

        private static string[] ValidateAliases(
            IReadOnlyCollection<ArtistAliasRecord> aliases)
        {
            var aliasIds = new HashSet<Guid>();

            var artistAliasNames =
                new HashSet<(Guid ArtistId, string NormalizedName)>();

            var normalizedNames = new string[aliases.Count];

            int index = 0;

            foreach (ArtistAliasRecord alias in aliases)
            {
                if (alias == null)
                {
                    throw new InvalidOperationException(
                        "Пакет содержит пустую запись ArtistAliasRecord.");
                }

                if (alias.ArtistAliasId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "ArtistAliasId не может быть пустым.");
                }

                if (!aliasIds.Add(alias.ArtistAliasId))
                {
                    throw new InvalidOperationException(
                        "В одном пакете обнаружен повторяющийся " +
                        "ArtistAliasId.");
                }

                if (alias.ArtistId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "ArtistId псевдонима не может быть пустым.");
                }

                if (string.IsNullOrWhiteSpace(alias.Name))
                {
                    throw new InvalidOperationException(
                        "Имя псевдонима не может быть пустым.");
                }

                if (alias.AddedUtc == default)
                {
                    throw new InvalidOperationException(
                        "AddedUtc псевдонима не может быть пустым.");
                }

                string normalizedName =
                    ArtistNameNormalizer.Normalize(alias.Name);

                if (normalizedName.Length == 0)
                {
                    throw new InvalidOperationException(
                        "Не удалось получить нормализованное имя псевдонима.");
                }

                if (!artistAliasNames.Add(
                    (alias.ArtistId, normalizedName)))
                {
                    throw new InvalidOperationException(
                        "В одном пакете обнаружен повторяющийся " +
                        "псевдоним одного исполнителя.");
                }

                normalizedNames[index] = normalizedName;
                index++;
            }

            return normalizedNames;
        }


        // ------------------------------------------------------------
        // ПОСТРОЕНИЕ ЗАПРОСА ЧТЕНИЯ
        // ------------------------------------------------------------

        private static string BuildArtistSelectSql(
            int? limit,
            int offset)
        {
            // Важно: добавляем перевод строки перед ORDER BY,
            // чтобы он не склеился с "FROM Artists".
            string sql =
                ArtistSelectSql
                + "\n"
                + """
                  ORDER BY
                      COALESCE(
                          NULLIF(TRIM(SortName), ''),
                          Name
                      ) COLLATE NOCASE ASC,
                      Name COLLATE NOCASE ASC,
                      ArtistId ASC
                  """;

            if (limit.HasValue)
            {
                sql +=
                    """
                     LIMIT $Limit OFFSET $Offset;
                    """;
            }
            else if (offset > 0)
            {
                sql +=
                    """
                     LIMIT -1 OFFSET $Offset;
                    """;
            }

            return sql;
        }


        private const string ArtistSelectSql =
            """
            SELECT
                ArtistId,
                Name,
                SortName,
                Disambiguation,
                MusicBrainzArtistId,
                AddedUtc,
                LastUpdatedUtc
            FROM Artists
            """;


        // ------------------------------------------------------------
        // СБОРКА РЕЗУЛЬТАТОВ ЧТЕНИЯ
        // ------------------------------------------------------------

        private static IReadOnlyList<ArtistRecord> ReadArtists(
            SqliteDataReader reader)
        {
            var result = new List<ArtistRecord>();

            while (reader.Read())
            {
                result.Add(ReadArtist(reader));
            }

            return result;
        }


        private static ArtistRecord ReadArtist(
            SqliteDataReader reader)
        {
            return new ArtistRecord
            {
                ArtistId = Guid.Parse(reader.GetString(0)),

                Name = reader.GetString(1),

                SortName =
                    ReadNullableString(reader, 2),

                Disambiguation =
                    ReadNullableString(reader, 3),

                MusicBrainzArtistId =
                    ReadNullableString(reader, 4),

                AddedUtc =
                    ReadRequiredDate(reader, 5),

                LastUpdatedUtc =
                    ReadNullableDate(reader, 6)
            };
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ПАКЕТА ИСПОЛНИТЕЛЕЙ
        // ------------------------------------------------------------

        private static void ValidateArtists(
            IReadOnlyCollection<ArtistRecord> artists)
        {
            var artistIds = new HashSet<Guid>();

            var musicBrainzIds = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            foreach (ArtistRecord artist in artists)
            {
                if (artist == null)
                {
                    throw new InvalidOperationException(
                        "Пакет содержит пустую запись ArtistRecord.");
                }

                if (artist.ArtistId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "ArtistId не может быть пустым.");
                }

                if (!artistIds.Add(artist.ArtistId))
                {
                    throw new InvalidOperationException(
                        "В одном пакете обнаружен повторяющийся ArtistId.");
                }

                if (string.IsNullOrWhiteSpace(artist.Name))
                {
                    throw new InvalidOperationException(
                        "Имя исполнителя не может быть пустым.");
                }

                if (artist.AddedUtc == default)
                {
                    throw new InvalidOperationException(
                        "AddedUtc исполнителя не может быть пустым.");
                }

                string? musicBrainzId =
                    NormalizeMusicBrainzId(
                        artist.MusicBrainzArtistId);

                if (musicBrainzId != null &&
                    !musicBrainzIds.Add(musicBrainzId))
                {
                    throw new InvalidOperationException(
                        "В одном пакете обнаружен повторяющийся " +
                        "MusicBrainzArtistId.");
                }
            }
        }


        // ------------------------------------------------------------
        // ПАГИНАЦИЯ
        // ------------------------------------------------------------

        private static void ValidatePagination(
            int? limit,
            int offset)
        {
            if (limit.HasValue && limit.Value < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(limit));
            }

            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(offset));
            }
        }


        private static void AddPaginationParameters(
            SqliteCommand command,
            int? limit,
            int offset)
        {
            if (limit.HasValue)
            {
                command.Parameters.AddWithValue(
                    "$Limit",
                    limit.Value);

                command.Parameters.AddWithValue(
                    "$Offset",
                    offset);
            }
            else if (offset > 0)
            {
                command.Parameters.AddWithValue(
                    "$Offset",
                    offset);
            }
        }


        // ------------------------------------------------------------
        // ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ
        // ------------------------------------------------------------

        private static void SetParameter(
            SqliteCommand command,
            string name,
            object? value)
        {
            command.Parameters[name].Value =
                value ?? DBNull.Value;
        }


        private static string? NormalizeOptionalText(
            string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return value.Trim();
        }


        private static string? NormalizeMusicBrainzId(
            string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return value.Trim();
        }


        private static string FormatDate(
            DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString(
                "O",
                CultureInfo.InvariantCulture);
        }


        private static string? FormatDate(
            DateTimeOffset? value)
        {
            return value.HasValue
                ? FormatDate(value.Value)
                : null;
        }


        private static string? ReadNullableString(
            SqliteDataReader reader,
            int index)
        {
            return reader.IsDBNull(index)
                ? null
                : reader.GetString(index);
        }


        private static DateTimeOffset ReadRequiredDate(
            SqliteDataReader reader,
            int index)
        {
            return DateTimeOffset.Parse(
                reader.GetString(index),
                CultureInfo.InvariantCulture,
                DateTimeStyles.None);
        }


        private static DateTimeOffset? ReadNullableDate(
            SqliteDataReader reader,
            int index)
        {
            if (reader.IsDBNull(index))
                return null;

            string value = reader.GetString(index);

            if (string.IsNullOrWhiteSpace(value))
                return null;

            return DateTimeOffset.Parse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None);
        }
    }
}
