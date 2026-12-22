
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Обеспечивает чтение и запись физических музыкальных композиций.
    ///
    /// Основные операции записи выполняются пакетами
    /// в одной транзакции.
    ///
    /// Каждый физический файл сохраняется самостоятельно
    /// со своим TrackId, даже если его содержимое совпадает
    /// с содержимым других файлов.
    ///
    /// Для обнаружения точных копий используется SHA-256.
    ///
    /// Класс не зависит от WPF и не блокирует UI самостоятельно.
    /// Вызывать операции записи следует из фонового рабочего процесса.
    /// </summary>
    public sealed class TrackRepository
    {
        private readonly LibraryDatabase _database;
        private readonly object _writeLock;

        private const int PathQueryChunkSize = 400;


        // ------------------------------------------------------------
        // КОНСТРУКТОР
        // ------------------------------------------------------------

        public TrackRepository(LibraryDatabase database)
        {
            _database = database ??
                throw new ArgumentNullException(nameof(database));

            _writeLock =
                LibraryWriteCoordinator.GetLock(
                    _database.DatabasePath);
        }


        // ------------------------------------------------------------
        // ПАКЕТНОЕ СОХРАНЕНИЕ
        // ------------------------------------------------------------

        /// <summary>
        /// Добавляет или обновляет несколько композиций
        /// в рамках одной транзакции.
        ///
        /// Существующий TrackId сохраняется.
        ///
        /// Если FilePath уже принадлежит другой записи,
        /// SQLite отклонит операцию вместо автоматического
        /// объединения физических файлов.
        ///
        /// При необходимости можно одновременно заменить
        /// связи композиций с исполнителями.
        ///
        /// Список в TrackArtistReplacements является полным
        /// новым набором исполнителей для указанной композиции.
        ///
        /// Если ContentHashSha256 равен null, ранее сохранённый
        /// хеш существующей композиции сохраняется.
        ///
        /// Для явной очистки или замены хеша используется
        /// UpdateContentHashes.
        /// </summary>
        public int UpsertMany(
            IEnumerable<TrackRecord> tracks,
            IReadOnlyDictionary<Guid, IReadOnlyList<TrackArtistRecord>>?
                trackArtistReplacements = null)
        {
            if (tracks == null)
                throw new ArgumentNullException(nameof(tracks));

            TrackRecord[] records = tracks.ToArray();

            ValidateTracks(records);

            ValidateArtistReplacements(
                records,
                trackArtistReplacements);

            if (records.Length == 0 &&
                (trackArtistReplacements == null ||
                 trackArtistReplacements.Count == 0))
            {
                return 0;
            }

            _database.Initialize();

            lock (_writeLock)
            {
                using SqliteConnection connection =
                    _database.OpenConnection();

                using SqliteTransaction transaction =
                    connection.BeginTransaction();

                if (records.Length > 0)
                {
                    // Освобождаем все старые пути входящих TrackId внутри
                    // этой же транзакции. Это позволяет безопасно менять
                    // нумерацию целой последовательности файлов:
                    // 2001 -> 2000, 2002 -> 2001 и так далее.
                    //
                    // Временные значения не являются абсолютными путями
                    // Windows и не могут совпасть с нормализованным FilePath.
                    // Они не видны другим подключениям и не переживают COMMIT:
                    // ниже каждая
                    // запись получает окончательный проверенный FilePath.
                    using (SqliteCommand stagePathsCommand =
                        connection.CreateCommand())
                    {
                        stagePathsCommand.Transaction = transaction;
                        stagePathsCommand.CommandText =
                            """
                            UPDATE Tracks
                            SET FilePath = $TemporaryPath
                            WHERE TrackId = $TrackId;
                            """;

                        AddParameter(
                            stagePathsCommand,
                            "$TemporaryPath",
                            SqliteType.Text);

                        AddParameter(
                            stagePathsCommand,
                            "$TrackId",
                            SqliteType.Text);

                        stagePathsCommand.Prepare();

                        string batchToken =
                            Guid.NewGuid().ToString("N");

                        foreach (TrackRecord track in records)
                        {
                            SetParameter(
                                stagePathsCommand,
                                "$TemporaryPath",
                                "playerr-internal-sync-temp://" +
                                batchToken +
                                ":" +
                                track.TrackId.ToString("N"));

                            SetParameter(
                                stagePathsCommand,
                                "$TrackId",
                                track.TrackId.ToString("D"));

                            stagePathsCommand.ExecuteNonQuery();
                        }
                    }

                    using SqliteCommand command =
                        connection.CreateCommand();

                    command.Transaction = transaction;
                    command.CommandText = TrackUpsertSql;

                    PrepareTrackParameters(command);
                    command.Prepare();

                    foreach (TrackRecord track in records)
                    {
                        SetTrackParameters(command, track);
                        command.ExecuteNonQuery();
                    }
                }

                if (trackArtistReplacements != null)
                {
                    ReplaceArtistLinks(
                        connection,
                        transaction,
                        trackArtistReplacements);
                }

                transaction.Commit();
            }

            return records.Length;
        }


        // ------------------------------------------------------------
        // ОБНОВЛЕНИЕ ХЕШЕЙ ФИЗИЧЕСКИХ ФАЙЛОВ
        // ------------------------------------------------------------

        /// <summary>
        /// Пакетно обновляет SHA-256 физических файлов.
        ///
        /// Ключ словаря — TrackId.
        ///
        /// Строковое значение — новый SHA-256.
        /// Значение null явно очищает ранее сохранённый хеш.
        ///
        /// Этот метод позволяет сканеру обновлять хеши независимо
        /// от остальных метаданных композиции.
        ///
        /// Если хотя бы один TrackId отсутствует в базе,
        /// вся транзакция откатывается.
        /// </summary>
        public int UpdateContentHashes(
            IReadOnlyDictionary<Guid, string?> contentHashes)
        {
            if (contentHashes == null)
            {
                throw new ArgumentNullException(
                    nameof(contentHashes));
            }

            if (contentHashes.Count == 0)
                return 0;

            var normalizedHashes =
                new Dictionary<Guid, string?>();

            foreach (var item in contentHashes)
            {
                if (item.Key == Guid.Empty)
                {
                    throw new ArgumentException(
                        "TrackId не может быть пустым.",
                        nameof(contentHashes));
                }

                normalizedHashes.Add(
                    item.Key,
                    NormalizeContentHash(item.Value));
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
                    UPDATE Tracks
                    SET ContentHashSha256 = $ContentHashSha256
                    WHERE TrackId = $TrackId;
                    """;

                AddParameter(
                    command,
                    "$ContentHashSha256",
                    SqliteType.Text);

                AddParameter(
                    command,
                    "$TrackId",
                    SqliteType.Text);

                command.Prepare();

                foreach (var item in normalizedHashes)
                {
                    SetParameter(
                        command,
                        "$ContentHashSha256",
                        item.Value);

                    SetParameter(
                        command,
                        "$TrackId",
                        item.Key.ToString("D"));

                    int affectedRows =
                        command.ExecuteNonQuery();

                    if (affectedRows != 1)
                    {
                        throw new InvalidOperationException(
                            "Композиция с TrackId '" +
                            item.Key +
                            "' не найдена. Обновление хешей отменено.");
                    }
                }

                transaction.Commit();
            }

            return normalizedHashes.Count;
        }


        // ------------------------------------------------------------
        // ПОИСК СУЩЕСТВУЮЩИХ ИДЕНТИФИКАТОРОВ ПО ПУТИ
        // ------------------------------------------------------------

        /// <summary>
        /// Находит уже зарегистрированные TrackId
        /// для переданных физических файлов.
        ///
        /// Используется при повторном сканировании библиотеки:
        /// если файл уже известен, его TrackId необходимо сохранить.
        ///
        /// Пути сравниваются без учёта регистра.
        /// Запросы выполняются небольшими пакетами,
        /// чтобы не превышать лимит SQL-параметров.
        /// </summary>
        public IReadOnlyDictionary<string, Guid>
            GetExistingTrackIdsByPaths(
                IEnumerable<string> filePaths)
        {
            if (filePaths == null)
                throw new ArgumentNullException(nameof(filePaths));

            var normalizedPaths = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            foreach (string path in filePaths)
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;

                normalizedPaths.Add(
                    NormalizeFilePath(path));
            }

            var result = new Dictionary<string, Guid>(
                StringComparer.OrdinalIgnoreCase);

            if (normalizedPaths.Count == 0)
                return result;

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            string[] paths = normalizedPaths.ToArray();

            for (int start = 0;
                 start < paths.Length;
                 start += PathQueryChunkSize)
            {
                string[] chunk = paths
                    .Skip(start)
                    .Take(PathQueryChunkSize)
                    .ToArray();

                using SqliteCommand command =
                    connection.CreateCommand();

                var parameterNames = new List<string>();

                for (int i = 0; i < chunk.Length; i++)
                {
                    string parameterName = "$path" + i;

                    parameterNames.Add(parameterName);

                    command.Parameters.AddWithValue(
                        parameterName,
                        chunk[i]);
                }

                command.CommandText =
                    """
                    SELECT FilePath, TrackId
                    FROM Tracks
                    WHERE FilePath IN (
                    """
                    + string.Join(", ", parameterNames)
                    + ");";

                using SqliteDataReader reader =
                    command.ExecuteReader();

                while (reader.Read())
                {
                    string path =
                        NormalizeFilePath(reader.GetString(0));

                    Guid trackId =
                        Guid.Parse(reader.GetString(1));

                    result[path] = trackId;
                }
            }

            return result;
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ВСЕХ КОМПОЗИЦИЙ
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает композиции в основном порядке библиотеки.
        ///
        /// Сортировка:
        /// 1. FileOrderNumber по убыванию.
        /// 2. FilePath по возрастанию без учёта регистра.
        /// 3. TrackId по возрастанию.
        ///
        /// includeCopies = true:
        /// возвращает все физические файлы.
        ///
        /// includeCopies = false:
        /// возвращает по одному представителю каждой группы
        /// одинаковых SHA-256.
        ///
        /// Композиции без вычисленного хеша не объединяются.
        /// Пагинация применяется до соединения с исполнителями.
        /// </summary>
        public IReadOnlyList<TrackRecord> GetTracksOrdered(
            int? limit = null,
            int offset = 0,
            bool includeCopies = true)
        {
            ValidatePagination(limit, offset);

            if (limit == 0)
                return Array.Empty<TrackRecord>();

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                BuildTrackSelectSql(
                    filterSql: null,
                    limit,
                    offset,
                    includeCopies);

            AddPaginationParameters(
                command,
                limit,
                offset);

            using SqliteDataReader reader =
                command.ExecuteReader();

            return ReadTracks(reader);
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ КОМПОЗИЦИЙ ИСПОЛНИТЕЛЯ
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает композиции указанного исполнителя.
        ///
        /// Источник данных — основная библиотека и TrackArtists,
        /// а не очереди или сохранённые пластинки.
        ///
        /// Если композиция имеет несколько исполнителей,
        /// возвращается полная информация обо всех них.
        ///
        /// includeCopies = true:
        /// все физические копии композиций исполнителя.
        ///
        /// includeCopies = false:
        /// по одному представителю каждой группы точных копий
        /// среди композиций этого исполнителя.
        ///
        /// Композиции без вычисленного хеша не объединяются.
        /// </summary>
        public IReadOnlyList<TrackRecord> GetTracksForArtist(
            Guid artistId,
            int? limit = null,
            int offset = 0,
            bool includeCopies = true)
        {
            if (artistId == Guid.Empty)
            {
                throw new ArgumentException(
                    "ArtistId не может быть пустым.",
                    nameof(artistId));
            }

            ValidatePagination(limit, offset);

            if (limit == 0)
                return Array.Empty<TrackRecord>();

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                BuildTrackSelectSql(
                    """
                    WHERE EXISTS
                    (
                        SELECT 1
                        FROM TrackArtists FilterArtists
                        WHERE FilterArtists.TrackId = T.TrackId
                          AND FilterArtists.ArtistId = $ArtistId
                    )
                    """,
                    limit,
                    offset,
                    includeCopies);

            command.Parameters.AddWithValue(
                "$ArtistId",
                artistId.ToString("D"));

            AddPaginationParameters(
                command,
                limit,
                offset);

            using SqliteDataReader reader =
                command.ExecuteReader();

            return ReadTracks(reader);
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ОДНОЙ КОМПОЗИЦИИ
        // ------------------------------------------------------------

        public TrackRecord? GetTrackById(Guid trackId)
        {
            if (trackId == Guid.Empty)
            {
                throw new ArgumentException(
                    "TrackId не может быть пустым.",
                    nameof(trackId));
            }

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                BuildTrackSelectSql(
                    "WHERE T.TrackId = $TrackId",
                    limit: 1,
                    offset: 0,
                    includeCopies: true);

            command.Parameters.AddWithValue(
                "$TrackId",
                trackId.ToString("D"));

            AddPaginationParameters(
                command,
                limit: 1,
                offset: 0);

            using SqliteDataReader reader =
                command.ExecuteReader();

            IReadOnlyList<TrackRecord> records =
                ReadTracks(reader);

            return records.Count > 0
                ? records[0]
                : null;
        }


        // ------------------------------------------------------------
        // КОЛИЧЕСТВО ЗАПИСЕЙ
        // ------------------------------------------------------------

        public long GetTrackCount()
        {
            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                "SELECT COUNT(*) FROM Tracks;";

            return Convert.ToInt64(
                command.ExecuteScalar());
        }


        // ------------------------------------------------------------
        // ПОСТРОЕНИЕ ЗАПРОСА ЧТЕНИЯ
        // ------------------------------------------------------------

        /// <summary>
        /// Сначала формирует набор физических композиций.
        ///
        /// При скрытии копий выбирает один TrackId
        /// из каждой группы одинаковых SHA-256.
        ///
        /// Представитель определяется основным порядком библиотеки.
        ///
        /// Только после этого применяется пагинация и соединение
        /// с исполнителями.
        ///
        /// Композиция с несколькими исполнителями занимает
        /// ровно одно место на странице.
        /// </summary>
        private static string BuildTrackSelectSql(
            string? filterSql,
            int? limit,
            int offset,
            bool includeCopies)
        {
            var sql = new StringBuilder();

            sql.AppendLine("WITH CandidateTracks AS");
            sql.AppendLine("(");

            sql.AppendLine("    SELECT");
            sql.AppendLine("        T.TrackId,");
            sql.AppendLine("        T.FileOrderNumber,");
            sql.AppendLine("        T.FilePath");

            if (!includeCopies)
            {
                sql.AppendLine(",");
                sql.AppendLine(
                    """
                            ROW_NUMBER() OVER
                            (
                                PARTITION BY
                                    CASE
                                        WHEN T.ContentHashSha256 IS NOT NULL
                                             AND T.ContentHashSha256 <> ''
                                        THEN 'HASH:' || T.ContentHashSha256
                                        ELSE 'TRACK:' || T.TrackId
                                    END

                                ORDER BY
                                    T.FileOrderNumber DESC,
                                    T.FilePath COLLATE NOCASE ASC,
                                    T.TrackId ASC
                            ) AS CopyRank
                    """);
            }

            sql.AppendLine("    FROM Tracks T");

            if (!string.IsNullOrWhiteSpace(filterSql))
                sql.AppendLine(filterSql);

            sql.AppendLine("),");

            sql.AppendLine("SelectedTracks AS");
            sql.AppendLine("(");

            sql.AppendLine(
                """
                    SELECT
                        TrackId,
                        FileOrderNumber,
                        FilePath
                    FROM CandidateTracks
                """);

            if (!includeCopies)
                sql.AppendLine("    WHERE CopyRank = 1");

            sql.AppendLine(
                """
                    ORDER BY
                        FileOrderNumber DESC,
                        FilePath COLLATE NOCASE ASC,
                        TrackId ASC
                """);

            if (limit.HasValue)
            {
                sql.AppendLine(
                    "    LIMIT $Limit OFFSET $Offset");
            }
            else if (offset > 0)
            {
                sql.AppendLine(
                    "    LIMIT -1 OFFSET $Offset");
            }

            sql.AppendLine(")");

            sql.AppendLine(TrackSelectDetailsSql);

            return sql.ToString();
        }


        private const string TrackSelectDetailsSql =
            """
            SELECT
                T.TrackId,
                T.FilePath,
                T.FileOrderNumber,
                T.FileSizeBytes,
                T.FileLastWriteTimeUtc,
                T.IsAvailable,
                T.Title,
                T.AlbumTitle,
                T.Year,
                T.GenreNamesJson,
                T.ComposerNamesJson,
                T.Comment,
                T.TagTrackNumber,
                T.TagTrackCount,
                T.DiscNumber,
                T.DiscCount,
                T.DurationTicks,
                T.BitrateKbps,
                T.SampleRateHz,
                T.Channels,
                T.AddedUtc,
                T.LastScannedUtc,
                T.LastScanError,
                T.ContentHashSha256,
                T.AlbumArtistNamesJson,

                COALESCE(
                    NULLIF(TRIM(TA.CreditName), ''),
                    A.Name
                ) AS ArtistName,

                T.PhysicalFileIdentity

            FROM SelectedTracks Selected

            INNER JOIN Tracks T
                ON T.TrackId = Selected.TrackId

            LEFT JOIN TrackArtists TA
                ON TA.TrackId = T.TrackId

            LEFT JOIN Artists A
                ON A.ArtistId = TA.ArtistId

            ORDER BY
                T.FileOrderNumber DESC,
                T.FilePath COLLATE NOCASE ASC,
                T.TrackId ASC,
                TA.Position ASC
            """;


        // ------------------------------------------------------------
        // SQL: СОХРАНЕНИЕ КОМПОЗИЦИЙ
        // ------------------------------------------------------------

        private const string TrackUpsertSql =
            """
            INSERT INTO Tracks
            (
                TrackId,
                FilePath,
                FileOrderNumber,
                FileSizeBytes,
                FileLastWriteTimeUtc,
                IsAvailable,
                Title,
                AlbumTitle,
                Year,
                GenreNamesJson,
                ComposerNamesJson,
                Comment,
                TagTrackNumber,
                TagTrackCount,
                DiscNumber,
                DiscCount,
                DurationTicks,
                BitrateKbps,
                SampleRateHz,
                Channels,
                AddedUtc,
                LastScannedUtc,
                LastScanError,
                ContentHashSha256,
                AlbumArtistNamesJson,
                PhysicalFileIdentity
            )
            VALUES
            (
                $TrackId,
                $FilePath,
                $FileOrderNumber,
                $FileSizeBytes,
                $FileLastWriteTimeUtc,
                $IsAvailable,
                $Title,
                $AlbumTitle,
                $Year,
                $GenreNamesJson,
                $ComposerNamesJson,
                $Comment,
                $TagTrackNumber,
                $TagTrackCount,
                $DiscNumber,
                $DiscCount,
                $DurationTicks,
                $BitrateKbps,
                $SampleRateHz,
                $Channels,
                $AddedUtc,
                $LastScannedUtc,
                $LastScanError,
                $ContentHashSha256,
                $AlbumArtistNamesJson,
                $PhysicalFileIdentity
            )
            ON CONFLICT(TrackId)
            DO UPDATE SET
                FilePath = excluded.FilePath,
                FileOrderNumber = excluded.FileOrderNumber,
                FileSizeBytes = excluded.FileSizeBytes,
                FileLastWriteTimeUtc = excluded.FileLastWriteTimeUtc,
                IsAvailable = excluded.IsAvailable,
                Title = excluded.Title,
                AlbumTitle = excluded.AlbumTitle,
                Year = excluded.Year,
                GenreNamesJson = excluded.GenreNamesJson,
                ComposerNamesJson = excluded.ComposerNamesJson,
                Comment = excluded.Comment,
                TagTrackNumber = excluded.TagTrackNumber,
                TagTrackCount = excluded.TagTrackCount,
                DiscNumber = excluded.DiscNumber,
                DiscCount = excluded.DiscCount,
                DurationTicks = excluded.DurationTicks,
                BitrateKbps = excluded.BitrateKbps,
                SampleRateHz = excluded.SampleRateHz,
                Channels = excluded.Channels,
                LastScannedUtc = excluded.LastScannedUtc,
                LastScanError = excluded.LastScanError,

                -- Если новый хеш не передан,
                -- сохраняем ранее вычисленный.
                ContentHashSha256 = COALESCE(
                    excluded.ContentHashSha256,
                    Tracks.ContentHashSha256
                ),

                AlbumArtistNamesJson =
                    excluded.AlbumArtistNamesJson,
                PhysicalFileIdentity =
                    excluded.PhysicalFileIdentity;
            """;


        private static void PrepareTrackParameters(
            SqliteCommand command)
        {
            AddParameter(command, "$TrackId", SqliteType.Text);
            AddParameter(command, "$FilePath", SqliteType.Text);
            AddParameter(command, "$FileOrderNumber", SqliteType.Integer);
            AddParameter(command, "$FileSizeBytes", SqliteType.Integer);
            AddParameter(command, "$FileLastWriteTimeUtc", SqliteType.Text);
            AddParameter(command, "$IsAvailable", SqliteType.Integer);
            AddParameter(command, "$Title", SqliteType.Text);
            AddParameter(command, "$AlbumTitle", SqliteType.Text);
            AddParameter(command, "$Year", SqliteType.Integer);
            AddParameter(command, "$GenreNamesJson", SqliteType.Text);
            AddParameter(command, "$ComposerNamesJson", SqliteType.Text);
            AddParameter(command, "$Comment", SqliteType.Text);
            AddParameter(command, "$TagTrackNumber", SqliteType.Integer);
            AddParameter(command, "$TagTrackCount", SqliteType.Integer);
            AddParameter(command, "$DiscNumber", SqliteType.Integer);
            AddParameter(command, "$DiscCount", SqliteType.Integer);
            AddParameter(command, "$DurationTicks", SqliteType.Integer);
            AddParameter(command, "$BitrateKbps", SqliteType.Integer);
            AddParameter(command, "$SampleRateHz", SqliteType.Integer);
            AddParameter(command, "$Channels", SqliteType.Integer);
            AddParameter(command, "$AddedUtc", SqliteType.Text);
            AddParameter(command, "$LastScannedUtc", SqliteType.Text);
            AddParameter(command, "$LastScanError", SqliteType.Text);
            AddParameter(command, "$ContentHashSha256", SqliteType.Text);
            AddParameter(command, "$AlbumArtistNamesJson", SqliteType.Text);
            AddParameter(command, "$PhysicalFileIdentity", SqliteType.Text);
        }


        private static void SetTrackParameters(
            SqliteCommand command,
            TrackRecord track)
        {
            SetParameter(
                command,
                "$TrackId",
                track.TrackId.ToString("D"));

            SetParameter(
                command,
                "$FilePath",
                NormalizeFilePath(track.FilePath));

            SetParameter(
                command,
                "$FileOrderNumber",
                track.FileOrderNumber);

            SetParameter(
                command,
                "$FileSizeBytes",
                track.FileSizeBytes);

            SetParameter(
                command,
                "$FileLastWriteTimeUtc",
                FormatDate(track.FileLastWriteTimeUtc));

            SetParameter(
                command,
                "$IsAvailable",
                track.IsAvailable ? 1 : 0);

            SetParameter(
                command,
                "$Title",
                track.Title ?? string.Empty);

            SetParameter(
                command,
                "$AlbumTitle",
                track.AlbumTitle);

            SetParameter(
                command,
                "$Year",
                track.Year.HasValue
                    ? (long)track.Year.Value
                    : null);

            SetParameter(
                command,
                "$GenreNamesJson",
                JsonSerializer.Serialize(
                    track.GenreNames ?? Array.Empty<string>()));

            SetParameter(
                command,
                "$ComposerNamesJson",
                JsonSerializer.Serialize(
                    track.ComposerNames ?? Array.Empty<string>()));

            SetParameter(
                command,
                "$Comment",
                track.Comment);

            SetParameter(
                command,
                "$TagTrackNumber",
                ToNullableLong(track.TagTrackNumber));

            SetParameter(
                command,
                "$TagTrackCount",
                ToNullableLong(track.TagTrackCount));

            SetParameter(
                command,
                "$DiscNumber",
                ToNullableLong(track.DiscNumber));

            SetParameter(
                command,
                "$DiscCount",
                ToNullableLong(track.DiscCount));

            SetParameter(
                command,
                "$DurationTicks",
                track.Duration?.Ticks);

            SetParameter(
                command,
                "$BitrateKbps",
                ToNullableLong(track.BitrateKbps));

            SetParameter(
                command,
                "$SampleRateHz",
                ToNullableLong(track.SampleRateHz));

            SetParameter(
                command,
                "$Channels",
                track.Channels.HasValue
                    ? (long)track.Channels.Value
                    : null);

            SetParameter(
                command,
                "$AddedUtc",
                FormatDate(track.AddedUtc));

            SetParameter(
                command,
                "$LastScannedUtc",
                FormatDate(track.LastScannedUtc));

            SetParameter(
                command,
                "$LastScanError",
                track.LastScanError);

            SetParameter(
                command,
                "$ContentHashSha256",
                NormalizeContentHash(track.ContentHashSha256));

            SetParameter(
                command,
                "$AlbumArtistNamesJson",
                JsonSerializer.Serialize(
                    track.AlbumArtistNames ?? Array.Empty<string>()));

            SetParameter(
                command,
                "$PhysicalFileIdentity",
                track.PhysicalFileIdentity);
        }


        // ------------------------------------------------------------
        // ЗАМЕНА СВЯЗЕЙ С ИСПОЛНИТЕЛЯМИ
        // ------------------------------------------------------------

        private static void ValidateArtistReplacements(
            IReadOnlyCollection<TrackRecord> tracks,
            IReadOnlyDictionary<Guid, IReadOnlyList<TrackArtistRecord>>?
                replacements)
        {
            if (replacements == null)
                return;

            var trackIds = tracks
                .Select(track => track.TrackId)
                .ToHashSet();

            foreach (var group in replacements)
            {
                if (group.Key == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "TrackId связи не может быть пустым.");
                }

                if (!trackIds.Contains(group.Key))
                {
                    throw new InvalidOperationException(
                        "Для замены исполнителей композиция " +
                        "должна присутствовать в том же пакете Tracks.");
                }

                if (group.Value == null)
                {
                    throw new InvalidOperationException(
                        "Список связей с исполнителями не может быть null.");
                }

                var positions = new HashSet<int>();

                foreach (TrackArtistRecord link in group.Value)
                {
                    if (link.TrackArtistId == Guid.Empty ||
                        link.TrackId != group.Key ||
                        link.ArtistId == Guid.Empty ||
                        link.Position < 1)
                    {
                        throw new InvalidOperationException(
                            "Обнаружена некорректная связь TrackArtistRecord.");
                    }

                    if (!positions.Add(link.Position))
                    {
                        throw new InvalidOperationException(
                            "Позиции исполнителей одной композиции " +
                            "должны быть уникальными.");
                    }
                }
            }
        }


        private static void ReplaceArtistLinks(
            SqliteConnection connection,
            SqliteTransaction transaction,
            IReadOnlyDictionary<Guid, IReadOnlyList<TrackArtistRecord>>
                replacements)
        {
            using SqliteCommand deleteCommand =
                connection.CreateCommand();

            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText =
                """
                DELETE FROM TrackArtists
                WHERE TrackId = $TrackId;
                """;

            deleteCommand.Parameters.AddWithValue(
                "$TrackId",
                string.Empty);

            using SqliteCommand insertCommand =
                connection.CreateCommand();

            insertCommand.Transaction = transaction;

            insertCommand.CommandText =
                """
                INSERT INTO TrackArtists
                (
                    TrackArtistId,
                    TrackId,
                    ArtistId,
                    Position,
                    CreditName
                )
                VALUES
                (
                    $TrackArtistId,
                    $TrackId,
                    $ArtistId,
                    $Position,
                    $CreditName
                );
                """;

            AddParameter(
                insertCommand,
                "$TrackArtistId",
                SqliteType.Text);

            AddParameter(
                insertCommand,
                "$TrackId",
                SqliteType.Text);

            AddParameter(
                insertCommand,
                "$ArtistId",
                SqliteType.Text);

            AddParameter(
                insertCommand,
                "$Position",
                SqliteType.Integer);

            AddParameter(
                insertCommand,
                "$CreditName",
                SqliteType.Text);

            deleteCommand.Prepare();
            insertCommand.Prepare();

            foreach (var group in replacements)
            {
                deleteCommand.Parameters["$TrackId"].Value =
                    group.Key.ToString("D");

                deleteCommand.ExecuteNonQuery();

                foreach (TrackArtistRecord link in group.Value)
                {
                    SetParameter(
                        insertCommand,
                        "$TrackArtistId",
                        link.TrackArtistId.ToString("D"));

                    SetParameter(
                        insertCommand,
                        "$TrackId",
                        link.TrackId.ToString("D"));

                    SetParameter(
                        insertCommand,
                        "$ArtistId",
                        link.ArtistId.ToString("D"));

                    SetParameter(
                        insertCommand,
                        "$Position",
                        link.Position);

                    SetParameter(
                        insertCommand,
                        "$CreditName",
                        link.CreditName);

                    insertCommand.ExecuteNonQuery();
                }
            }
        }


        // ------------------------------------------------------------
        // СБОРКА РЕЗУЛЬТАТОВ ЧТЕНИЯ
        // ------------------------------------------------------------

        private static IReadOnlyList<TrackRecord> ReadTracks(
            SqliteDataReader reader)
        {
            var result = new List<TrackRecord>();

            TrackBuilder? current = null;

            while (reader.Read())
            {
                Guid trackId =
                    Guid.Parse(reader.GetString(0));

                if (current == null ||
                    current.TrackId != trackId)
                {
                    if (current != null)
                        result.Add(current.Build());

                    current = ReadTrackBuilder(reader);
                }

                if (!reader.IsDBNull(25))
                {
                    string artistName =
                        reader.GetString(25);

                    if (!string.IsNullOrWhiteSpace(artistName))
                    {
                        current.ArtistNames.Add(artistName);
                    }
                }
            }

            if (current != null)
                result.Add(current.Build());

            return result;
        }


        private static TrackBuilder ReadTrackBuilder(
            SqliteDataReader reader)
        {
            return new TrackBuilder
            {
                TrackId = Guid.Parse(reader.GetString(0)),
                FilePath = reader.GetString(1),

                FileOrderNumber = ReadNullableInt64(reader, 2),
                FileSizeBytes = ReadNullableInt64(reader, 3),

                FileLastWriteTimeUtc =
                    ReadNullableDate(reader, 4),

                IsAvailable = reader.GetInt64(5) != 0,

                Title = reader.GetString(6),

                AlbumTitle =
                    ReadNullableString(reader, 7),

                Year =
                    ReadNullableUInt32(reader, 8),

                GenreNames =
                    ReadStringArray(reader.GetString(9)),

                ComposerNames =
                    ReadStringArray(reader.GetString(10)),

                Comment =
                    ReadNullableString(reader, 11),

                TagTrackNumber =
                    ReadNullableUInt32(reader, 12),

                TagTrackCount =
                    ReadNullableUInt32(reader, 13),

                DiscNumber =
                    ReadNullableUInt32(reader, 14),

                DiscCount =
                    ReadNullableUInt32(reader, 15),

                Duration =
                    ReadNullableInt64(reader, 16) is long ticks
                        ? TimeSpan.FromTicks(ticks)
                        : null,

                BitrateKbps =
                    ReadNullableUInt32(reader, 17),

                SampleRateHz =
                    ReadNullableUInt32(reader, 18),

                Channels =
                    ReadNullableUInt16(reader, 19),

                AddedUtc =
                    ReadRequiredDate(reader, 20),

                LastScannedUtc =
                    ReadNullableDate(reader, 21),

                LastScanError =
                    ReadNullableString(reader, 22),

                ContentHashSha256 =
                    ReadNullableString(reader, 23),

                AlbumArtistNames =
                    ReadStringArray(reader.GetString(24)),

                PhysicalFileIdentity =
                    ReadNullableString(reader, 26)
            };
        }


        private sealed class TrackBuilder
        {
            public Guid TrackId { get; init; }

            public string FilePath { get; init; }
                = string.Empty;

            public long? FileOrderNumber { get; init; }

            public long? FileSizeBytes { get; init; }

            public DateTimeOffset? FileLastWriteTimeUtc
            { get; init; }

            public bool IsAvailable { get; init; }

            public string Title { get; init; }
                = string.Empty;

            public IReadOnlyList<string> GenreNames { get; init; }
                = Array.Empty<string>();

            public IReadOnlyList<string> ComposerNames { get; init; }
                = Array.Empty<string>();

            public string? AlbumTitle { get; init; }

            public IReadOnlyList<string> AlbumArtistNames { get; init; }
                = Array.Empty<string>();

            public uint? Year { get; init; }

            public string? Comment { get; init; }

            public uint? TagTrackNumber { get; init; }

            public uint? TagTrackCount { get; init; }

            public uint? DiscNumber { get; init; }

            public uint? DiscCount { get; init; }

            public TimeSpan? Duration { get; init; }

            public uint? BitrateKbps { get; init; }

            public uint? SampleRateHz { get; init; }

            public ushort? Channels { get; init; }

            public DateTimeOffset AddedUtc { get; init; }

            public DateTimeOffset? LastScannedUtc { get; init; }

            public string? LastScanError { get; init; }

            public string? ContentHashSha256 { get; init; }

            public string? PhysicalFileIdentity { get; init; }

            public List<string> ArtistNames { get; } = new();


            public TrackRecord Build()
            {
                return new TrackRecord
                {
                    TrackId = TrackId,
                    FilePath = FilePath,

                    FileOrderNumber = FileOrderNumber,
                    FileSizeBytes = FileSizeBytes,
                    FileLastWriteTimeUtc = FileLastWriteTimeUtc,

                    PhysicalFileIdentity = PhysicalFileIdentity,

                    ContentHashSha256 = ContentHashSha256,

                    IsAvailable = IsAvailable,

                    Title = Title,
                    ArtistNames = ArtistNames.ToArray(),
                    AlbumTitle = AlbumTitle,
                    AlbumArtistNames = AlbumArtistNames,

                    Year = Year,
                    GenreNames = GenreNames,
                    ComposerNames = ComposerNames,
                    Comment = Comment,

                    TagTrackNumber = TagTrackNumber,
                    TagTrackCount = TagTrackCount,
                    DiscNumber = DiscNumber,
                    DiscCount = DiscCount,

                    Duration = Duration,
                    BitrateKbps = BitrateKbps,
                    SampleRateHz = SampleRateHz,
                    Channels = Channels,

                    AddedUtc = AddedUtc,
                    LastScannedUtc = LastScannedUtc,
                    LastScanError = LastScanError
                };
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
        // ПРОВЕРКА ПАКЕТА КОМПОЗИЦИЙ
        // ------------------------------------------------------------

        private static void ValidateTracks(
            IReadOnlyCollection<TrackRecord> tracks)
        {
            var trackIds = new HashSet<Guid>();

            var filePaths = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            foreach (TrackRecord track in tracks)
            {
                if (track == null)
                {
                    throw new InvalidOperationException(
                        "Пакет содержит пустую запись TrackRecord.");
                }

                if (track.TrackId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "TrackId не может быть пустым.");
                }

                if (!trackIds.Add(track.TrackId))
                {
                    throw new InvalidOperationException(
                        "В одном пакете обнаружен повторяющийся TrackId.");
                }

                string path =
                    NormalizeFilePath(track.FilePath);

                if (!filePaths.Add(path))
                {
                    throw new InvalidOperationException(
                        "В одном пакете обнаружен повторяющийся путь файла.");
                }

                if (track.FileOrderNumber.HasValue &&
                    track.FileOrderNumber.Value < 0)
                {
                    throw new InvalidOperationException(
                        "FileOrderNumber не может быть отрицательным.");
                }

                if (track.FileSizeBytes.HasValue &&
                    track.FileSizeBytes.Value < 0)
                {
                    throw new InvalidOperationException(
                        "Размер файла не может быть отрицательным.");
                }

                if (track.Duration.HasValue &&
                    track.Duration.Value < TimeSpan.Zero)
                {
                    throw new InvalidOperationException(
                        "Продолжительность трека не может быть отрицательной.");
                }

                // Проверяем формат хеша, но не требуем,
                // чтобы он обязательно присутствовал.
                NormalizeContentHash(track.ContentHashSha256);
            }
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА И НОРМАЛИЗАЦИЯ SHA-256
        // ------------------------------------------------------------

        /// <summary>
        /// Проверяет формат SHA-256 и приводит его к верхнему регистру.
        ///
        /// SHA-256 в шестнадцатеричном виде содержит ровно 64 символа.
        /// Пустое значение означает отсутствие вычисленного хеша.
        /// </summary>
        private static string? NormalizeContentHash(string? hash)
        {
            if (string.IsNullOrWhiteSpace(hash))
                return null;

            string normalized = hash.Trim();

            if (normalized.Length != 64 ||
                normalized.Any(character =>
                    !Uri.IsHexDigit(character)))
            {
                throw new InvalidOperationException(
                    "ContentHashSha256 должен содержать " +
                    "ровно 64 шестнадцатеричных символа.");
            }

            return normalized.ToUpperInvariant();
        }


        // ------------------------------------------------------------
        // ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ
        // ------------------------------------------------------------

        private static string NormalizeFilePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException(
                    "Путь к музыкальному файлу не может быть пустым.",
                    nameof(path));
            }

            return Path.GetFullPath(path);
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
            command.Parameters[name].Value =
                value ?? DBNull.Value;
        }


        private static object? ToNullableLong(uint? value)
        {
            return value.HasValue
                ? (long)value.Value
                : null;
        }


        private static string? FormatDate(
            DateTimeOffset? value)
        {
            return value.HasValue
                ? FormatDate(value.Value)
                : null;
        }


        private static string FormatDate(
            DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString(
                "O",
                CultureInfo.InvariantCulture);
        }


        private static string? ReadNullableString(
            SqliteDataReader reader,
            int index)
        {
            return reader.IsDBNull(index)
                ? null
                : reader.GetString(index);
        }


        private static long? ReadNullableInt64(
            SqliteDataReader reader,
            int index)
        {
            return reader.IsDBNull(index)
                ? null
                : reader.GetInt64(index);
        }


        private static uint? ReadNullableUInt32(
            SqliteDataReader reader,
            int index)
        {
            if (reader.IsDBNull(index))
                return null;

            long value = reader.GetInt64(index);

            if (value < 0 || value > uint.MaxValue)
            {
                throw new InvalidDataException(
                    "Числовое значение выходит за диапазон UInt32.");
            }

            return (uint)value;
        }


        private static ushort? ReadNullableUInt16(
            SqliteDataReader reader,
            int index)
        {
            if (reader.IsDBNull(index))
                return null;

            long value = reader.GetInt64(index);

            if (value < 0 || value > ushort.MaxValue)
            {
                throw new InvalidDataException(
                    "Числовое значение выходит за диапазон UInt16.");
            }

            return (ushort)value;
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

            // Совместимость с возможными пустыми значениями,
            // записанными предыдущей версией репозитория.
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return DateTimeOffset.Parse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None);
        }


        private static IReadOnlyList<string> ReadStringArray(
            string json)
        {
            return JsonSerializer.Deserialize<string[]>(json)
                ?? Array.Empty<string>();
        }
    }


    // ------------------------------------------------------------
    // ОБЩИЙ СИНХРОНИЗАТОР ЗАПИСИ В БАЗУ
    // ------------------------------------------------------------

    /// <summary>
    /// Обеспечивает последовательное выполнение операций записи
    /// для одной и той же базы внутри процесса.
    ///
    /// Остальные репозитории библиотеки используют этот же механизм.
    /// </summary>
    internal static class LibraryWriteCoordinator
    {
        private static readonly ConcurrentDictionary<string, object>
            Locks = new(StringComparer.OrdinalIgnoreCase);


        public static object GetLock(string databasePath)
        {
            if (string.IsNullOrWhiteSpace(databasePath))
            {
                throw new ArgumentException(
                    "Путь к базе не может быть пустым.",
                    nameof(databasePath));
            }

            string normalizedPath =
                Path.GetFullPath(databasePath);

            return Locks.GetOrAdd(
                normalizedPath,
                static _ => new object());
        }
    }
}
