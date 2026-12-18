
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Управляет связями физических композиций с альбомами.
    ///
    /// Один физический TrackRecord может входить в несколько
    /// альбомов и сборников.
    ///
    /// В одном альбоме разные TrackId с одинаковым SHA-256
    /// не должны отображаться как отдельные композиции.
    ///
    /// Если хеши совпали уже после создания связей,
    /// при чтении выбирается один физический представитель
    /// по основному порядку библиотеки.
    ///
    /// Повторное размещение одного и того же TrackId
    /// на разных позициях одного альбома разрешено.
    ///
    /// Класс не зависит от WPF.
    /// </summary>
    public sealed class AlbumTrackRepository
    {
        private readonly LibraryDatabase _database;
        private readonly object _writeLock;


        // ------------------------------------------------------------
        // КОНСТРУКТОР
        // ------------------------------------------------------------

        public AlbumTrackRepository(LibraryDatabase database)
        {
            _database = database ??
                throw new ArgumentNullException(nameof(database));

            _writeLock =
                LibraryWriteCoordinator.GetLock(
                    _database.DatabasePath);
        }


        // ------------------------------------------------------------
        // ПОЛНАЯ ЗАМЕНА СВЯЗЕЙ ОДНОГО АЛЬБОМА
        // ------------------------------------------------------------

        /// <summary>
        /// Полностью заменяет список композиций одного альбома.
        ///
        /// Перед заменой проверяются:
        /// - существование альбома;
        /// - существование всех физических композиций;
        /// - уникальность AlbumTrackId;
        /// - уникальность Position внутри альбома;
        /// - отсутствие разных TrackId с одинаковым SHA-256.
        ///
        /// Один и тот же TrackId разрешается разместить
        /// в альбоме несколько раз на разных позициях.
        ///
        /// Если проверка или запись завершается ошибкой,
        /// вся операция откатывается.
        /// </summary>
        public int ReplaceForAlbum(
            Guid albumId,
            IEnumerable<AlbumTrackRecord> links)
        {
            if (links == null)
            {
                throw new ArgumentNullException(nameof(links));
            }

            AlbumTrackRecord[] records = links.ToArray();

            var replacements =
                new Dictionary<Guid, IReadOnlyList<AlbumTrackRecord>>
                {
                    [albumId] = records
                };

            return ReplaceForAlbums(replacements);
        }


        // ------------------------------------------------------------
        // ПАКЕТНАЯ ПОЛНАЯ ЗАМЕНА СВЯЗЕЙ НЕСКОЛЬКИХ АЛЬБОМОВ
        // ------------------------------------------------------------

        /// <summary>
        /// Полностью заменяет списки композиций нескольких альбомов
        /// в рамках одной транзакции.
        ///
        /// Ключ словаря — AlbumId.
        /// Значение — полный новый список AlbumTrackRecord
        /// для соответствующего альбома.
        ///
        /// Пустой список удаляет все связи указанного альбома,
        /// не удаляя сами AlbumRecord или TrackRecord.
        ///
        /// Все проверки выполняются до удаления существующих связей.
        ///
        /// Повторное размещение одного TrackId разрешено.
        /// Разные TrackId с одинаковым непустым SHA-256
        /// в одном альбоме запрещены.
        ///
        /// Одинаковые хеши в разных альбомах разрешены.
        /// </summary>
        public int ReplaceForAlbums(
            IReadOnlyDictionary<Guid, IReadOnlyList<AlbumTrackRecord>>
                replacements)
        {
            if (replacements == null)
            {
                throw new ArgumentNullException(
                    nameof(replacements));
            }

            if (replacements.Count == 0)
                return 0;

            Dictionary<Guid, AlbumTrackRecord[]> normalized =
                ValidateAndMaterialize(replacements);

            int totalCount = 0;

            checked
            {
                foreach (AlbumTrackRecord[] links in normalized.Values)
                {
                    totalCount += links.Length;
                }
            }

            _database.Initialize();

            lock (_writeLock)
            {
                using SqliteConnection connection =
                    _database.OpenConnection();

                using SqliteTransaction transaction =
                    connection.BeginTransaction();

                // Проверяем существование всех альбомов.
                HashSet<Guid> existingAlbumIds =
                    LoadExistingAlbumIds(
                        connection,
                        transaction,
                        normalized.Keys);

                foreach (Guid albumId in normalized.Keys)
                {
                    if (!existingAlbumIds.Contains(albumId))
                    {
                        throw new InvalidOperationException(
                            "Альбом с AlbumId '" +
                            albumId +
                            "' не найден.");
                    }
                }

                // Получаем хеши всех физических композиций.
                Dictionary<Guid, string?> trackHashes =
                    LoadTrackHashes(
                        connection,
                        transaction,
                        normalized.Values
                            .SelectMany(links => links)
                            .Select(link => link.TrackId)
                            .Distinct());

                // Проверяем физические копии отдельно для каждого альбома.
                ValidateNoDuplicateCopies(
                    normalized,
                    trackHashes);

                // Только после успешной проверки удаляем старые связи.
                using SqliteCommand deleteCommand =
                    connection.CreateCommand();

                deleteCommand.Transaction = transaction;

                deleteCommand.CommandText =
                    """
                    DELETE FROM AlbumTracks
                    WHERE AlbumId = $AlbumId;
                    """;

                AddParameter(
                    deleteCommand,
                    "$AlbumId",
                    SqliteType.Text);

                deleteCommand.Prepare();


                // Готовим вставку новых связей.
                using SqliteCommand insertCommand =
                    connection.CreateCommand();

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

                AddParameter(
                    insertCommand,
                    "$AlbumTrackId",
                    SqliteType.Text);

                AddParameter(
                    insertCommand,
                    "$AlbumId",
                    SqliteType.Text);

                AddParameter(
                    insertCommand,
                    "$TrackId",
                    SqliteType.Text);

                AddParameter(
                    insertCommand,
                    "$Position",
                    SqliteType.Integer);

                AddParameter(
                    insertCommand,
                    "$DiscNumber",
                    SqliteType.Integer);

                AddParameter(
                    insertCommand,
                    "$TrackNumber",
                    SqliteType.Integer);

                AddParameter(
                    insertCommand,
                    "$AddedUtc",
                    SqliteType.Text);

                insertCommand.Prepare();


                // Заменяем связи всех переданных альбомов.
                foreach (var album in normalized)
                {
                    SetParameter(
                        deleteCommand,
                        "$AlbumId",
                        album.Key.ToString("D"));

                    deleteCommand.ExecuteNonQuery();

                    foreach (AlbumTrackRecord link in album.Value)
                    {
                        SetParameter(
                            insertCommand,
                            "$AlbumTrackId",
                            link.AlbumTrackId.ToString("D"));

                        SetParameter(
                            insertCommand,
                            "$AlbumId",
                            link.AlbumId.ToString("D"));

                        SetParameter(
                            insertCommand,
                            "$TrackId",
                            link.TrackId.ToString("D"));

                        SetParameter(
                            insertCommand,
                            "$Position",
                            link.Position);

                        SetParameter(
                            insertCommand,
                            "$DiscNumber",
                            ToNullableLong(link.DiscNumber));

                        SetParameter(
                            insertCommand,
                            "$TrackNumber",
                            ToNullableLong(link.TrackNumber));

                        SetParameter(
                            insertCommand,
                            "$AddedUtc",
                            FormatDate(link.AddedUtc));

                        insertCommand.ExecuteNonQuery();
                    }
                }

                transaction.Commit();
            }

            return totalCount;
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ СОСТАВА АЛЬБОМА
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает связи композиций с указанным альбомом
        /// в порядке Position.
        ///
        /// Если в альбоме оказались разные TrackId
        /// с одинаковым SHA-256, возвращается только один
        /// физический представитель такой группы.
        ///
        /// Представитель выбирается по правилам основного
        /// порядка библиотеки:
        /// 1. FileOrderNumber по убыванию.
        /// 2. FilePath по возрастанию без учёта регистра.
        /// 3. TrackId по возрастанию.
        ///
        /// Все повторные размещения выбранного TrackId
        /// на разных позициях сохраняются.
        ///
        /// Композиции без хеша не объединяются.
        /// </summary>
        public IReadOnlyList<AlbumTrackRecord>
            GetTrackLinksForAlbum(Guid albumId)
        {
            if (albumId == Guid.Empty)
            {
                throw new ArgumentException(
                    "AlbumId не может быть пустым.",
                    nameof(albumId));
            }

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                WITH CandidateTracks AS
                (
                    SELECT DISTINCT
                        T.TrackId,
                        T.FileOrderNumber,
                        T.FilePath,

                        CASE
                            WHEN T.ContentHashSha256 IS NOT NULL
                                 AND TRIM(T.ContentHashSha256) <> ''
                            THEN
                                'HASH:' ||
                                UPPER(TRIM(T.ContentHashSha256))
                            ELSE
                                'TRACK:' || T.TrackId
                        END AS CopyGroup

                    FROM AlbumTracks AlbumLink

                    INNER JOIN Tracks T
                        ON T.TrackId = AlbumLink.TrackId

                    WHERE AlbumLink.AlbumId = $AlbumId
                ),

                RankedTracks AS
                (
                    SELECT
                        TrackId,

                        ROW_NUMBER() OVER
                        (
                            PARTITION BY CopyGroup

                            ORDER BY
                                FileOrderNumber DESC,
                                FilePath COLLATE NOCASE ASC,
                                TrackId ASC
                        ) AS CopyRank

                    FROM CandidateTracks
                ),

                SelectedTracks AS
                (
                    SELECT TrackId
                    FROM RankedTracks
                    WHERE CopyRank = 1
                )

                SELECT
                    AlbumLink.AlbumTrackId,
                    AlbumLink.AlbumId,
                    AlbumLink.TrackId,
                    AlbumLink.Position,
                    AlbumLink.DiscNumber,
                    AlbumLink.TrackNumber,
                    AlbumLink.AddedUtc

                FROM AlbumTracks AlbumLink

                INNER JOIN SelectedTracks Selected
                    ON Selected.TrackId = AlbumLink.TrackId

                WHERE AlbumLink.AlbumId = $AlbumId

                ORDER BY
                    AlbumLink.Position ASC,
                    AlbumLink.AlbumTrackId ASC;
                """;

            command.Parameters.AddWithValue(
                "$AlbumId",
                albumId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            var result = new List<AlbumTrackRecord>();

            while (reader.Read())
            {
                result.Add(ReadAlbumTrack(reader));
            }

            return result;
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ВСЕХ РАЗМЕЩЕНИЙ ФИЗИЧЕСКОЙ КОМПОЗИЦИИ
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает все альбомные связи указанной физической
        /// композиции.
        ///
        /// Если один TrackId несколько раз размещён в одном альбоме,
        /// будут возвращены все его размещения.
        ///
        /// Метод показывает именно связи заданного TrackId
        /// и не скрывает их на основании совпадения хешей
        /// с другими физическими файлами.
        /// </summary>
        public IReadOnlyList<AlbumTrackRecord>
            GetTrackLinksForTrack(Guid trackId)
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
                """
                SELECT
                    AlbumTrackId,
                    AlbumId,
                    TrackId,
                    Position,
                    DiscNumber,
                    TrackNumber,
                    AddedUtc

                FROM AlbumTracks

                WHERE TrackId = $TrackId

                ORDER BY
                    AlbumId COLLATE NOCASE ASC,
                    Position ASC,
                    AlbumTrackId ASC;
                """;

            command.Parameters.AddWithValue(
                "$TrackId",
                trackId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            var result = new List<AlbumTrackRecord>();

            while (reader.Read())
            {
                result.Add(ReadAlbumTrack(reader));
            }

            return result;
        }


        // ------------------------------------------------------------
        // УДАЛЕНИЕ ОДНОГО РАЗМЕЩЕНИЯ
        // ------------------------------------------------------------

        /// <summary>
        /// Удаляет только конкретное размещение композиции
        /// в альбоме по AlbumTrackId.
        ///
        /// Сам TrackRecord, другие размещения этого TrackId
        /// и связи с другими альбомами не удаляются.
        ///
        /// Возвращает true, если связь существовала и была удалена.
        /// </summary>
        public bool RemoveLink(Guid albumTrackId)
        {
            if (albumTrackId == Guid.Empty)
            {
                throw new ArgumentException(
                    "AlbumTrackId не может быть пустым.",
                    nameof(albumTrackId));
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
                    DELETE FROM AlbumTracks
                    WHERE AlbumTrackId = $AlbumTrackId;
                    """;

                command.Parameters.AddWithValue(
                    "$AlbumTrackId",
                    albumTrackId.ToString("D"));

                int affectedRows =
                    command.ExecuteNonQuery();

                transaction.Commit();

                return affectedRows == 1;
            }
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА И ПОДГОТОВКА ПАКЕТА СВЯЗЕЙ
        // ------------------------------------------------------------

        private static Dictionary<Guid, AlbumTrackRecord[]>
            ValidateAndMaterialize(
                IReadOnlyDictionary<Guid,
                    IReadOnlyList<AlbumTrackRecord>> replacements)
        {
            var result =
                new Dictionary<Guid, AlbumTrackRecord[]>();

            var allAlbumTrackIds = new HashSet<Guid>();

            foreach (var album in replacements)
            {
                Guid albumId = album.Key;

                if (albumId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "AlbumId не может быть пустым.");
                }

                if (album.Value == null)
                {
                    throw new InvalidOperationException(
                        "Список связей альбома не может быть null.");
                }

                AlbumTrackRecord[] links =
                    album.Value.ToArray();

                var positions = new HashSet<int>();

                foreach (AlbumTrackRecord link in links)
                {
                    if (link == null)
                    {
                        throw new InvalidOperationException(
                            "Список содержит пустую связь AlbumTrackRecord.");
                    }

                    if (link.AlbumTrackId == Guid.Empty)
                    {
                        throw new InvalidOperationException(
                            "AlbumTrackId не может быть пустым.");
                    }

                    if (!allAlbumTrackIds.Add(link.AlbumTrackId))
                    {
                        throw new InvalidOperationException(
                            "В пакете обнаружен повторяющийся AlbumTrackId.");
                    }

                    if (link.AlbumId != albumId)
                    {
                        throw new InvalidOperationException(
                            "AlbumId связи не совпадает с ключом пакета.");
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
                            "Позиции композиций одного альбома " +
                            "должны быть уникальными.");
                    }
                }

                result.Add(albumId, links);
            }

            return result;
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА СУЩЕСТВОВАНИЯ АЛЬБОМОВ
        // ------------------------------------------------------------

        private static HashSet<Guid> LoadExistingAlbumIds(
            SqliteConnection connection,
            SqliteTransaction transaction,
            IEnumerable<Guid> albumIds)
        {
            Guid[] ids = albumIds
                .Distinct()
                .ToArray();

            var result = new HashSet<Guid>();

            for (int start = 0;
                 start < ids.Length;
                 start += QueryChunkSize)
            {
                Guid[] chunk = ids
                    .Skip(start)
                    .Take(QueryChunkSize)
                    .ToArray();

                using SqliteCommand command =
                    connection.CreateCommand();

                command.Transaction = transaction;

                string parameters =
                    AddGuidParameters(command, chunk);

                command.CommandText =
                    "SELECT AlbumId FROM Albums " +
                    "WHERE AlbumId IN (" +
                    parameters +
                    ");";

                using SqliteDataReader reader =
                    command.ExecuteReader();

                while (reader.Read())
                {
                    result.Add(
                        Guid.Parse(reader.GetString(0)));
                }
            }

            return result;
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

            var result =
                new Dictionary<Guid, string?>();

            for (int start = 0;
                 start < ids.Length;
                 start += QueryChunkSize)
            {
                Guid[] chunk = ids
                    .Skip(start)
                    .Take(QueryChunkSize)
                    .ToArray();

                using SqliteCommand command =
                    connection.CreateCommand();

                command.Transaction = transaction;

                string parameters =
                    AddGuidParameters(command, chunk);

                command.CommandText =
                    """
                    SELECT
                        TrackId,
                        ContentHashSha256
                    FROM Tracks
                    WHERE TrackId IN (
                    """
                    + parameters
                    + ");";

                using SqliteDataReader reader =
                    command.ExecuteReader();

                while (reader.Read())
                {
                    Guid trackId =
                        Guid.Parse(reader.GetString(0));

                    string? hash =
                        reader.IsDBNull(1)
                            ? null
                            : NormalizeStoredHash(
                                reader.GetString(1));

                    result[trackId] = hash;
                }
            }

            // Проверяем, что каждая композиция существует.
            foreach (Guid trackId in ids)
            {
                if (!result.ContainsKey(trackId))
                {
                    throw new InvalidOperationException(
                        "Композиция с TrackId '" +
                        trackId +
                        "' не найдена.");
                }
            }

            return result;
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ФИЗИЧЕСКИХ КОПИЙ ВНУТРИ АЛЬБОМОВ
        // ------------------------------------------------------------

        private static void ValidateNoDuplicateCopies(
            IReadOnlyDictionary<Guid, AlbumTrackRecord[]>
                replacements,
            IReadOnlyDictionary<Guid, string?> trackHashes)
        {
            foreach (var album in replacements)
            {
                var firstTrackByHash =
                    new Dictionary<string, Guid>(
                        StringComparer.Ordinal);

                foreach (AlbumTrackRecord link in album.Value)
                {
                    string? hash =
                        trackHashes[link.TrackId];

                    // Без хеша невозможно подтвердить,
                    // что два физических файла являются копиями.
                    if (string.IsNullOrEmpty(hash))
                        continue;

                    if (firstTrackByHash.TryGetValue(
                        hash,
                        out Guid existingTrackId))
                    {
                        // Повторное размещение того же TrackId
                        // разрешено. Запрещены только разные
                        // физические файлы с одним хешем.
                        if (existingTrackId != link.TrackId)
                        {
                            throw new InvalidOperationException(
                                "В альбоме '" +
                                album.Key +
                                "' обнаружены разные физические файлы " +
                                "с одинаковым SHA-256. " +
                                "Оставьте один TrackId из этой группы.");
                        }
                    }
                    else
                    {
                        firstTrackByHash.Add(
                            hash,
                            link.TrackId);
                    }
                }
            }
        }


        // ------------------------------------------------------------
        // ПАРАМЕТРЫ ДЛЯ ПАКЕТНЫХ SQL-ЗАПРОСОВ
        // ------------------------------------------------------------

        private const int QueryChunkSize = 400;


        private static string AddGuidParameters(
            SqliteCommand command,
            IReadOnlyList<Guid> ids)
        {
            var parameterNames =
                new List<string>(ids.Count);

            for (int i = 0; i < ids.Count; i++)
            {
                string parameterName = "$Id" + i;

                parameterNames.Add(parameterName);

                command.Parameters.AddWithValue(
                    parameterName,
                    ids[i].ToString("D"));
            }

            return string.Join(", ", parameterNames);
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ALBUMTRACKRECORD
        // ------------------------------------------------------------

        private static AlbumTrackRecord ReadAlbumTrack(
            SqliteDataReader reader)
        {
            return new AlbumTrackRecord
            {
                AlbumTrackId =
                    Guid.Parse(reader.GetString(0)),

                AlbumId =
                    Guid.Parse(reader.GetString(1)),

                TrackId =
                    Guid.Parse(reader.GetString(2)),

                Position =
                    ReadRequiredInt32(reader, 3),

                DiscNumber =
                    ReadNullableUInt32(reader, 4),

                TrackNumber =
                    ReadNullableUInt32(reader, 5),

                AddedUtc =
                    DateTimeOffset.Parse(
                        reader.GetString(6),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None)
            };
        }


        private static int ReadRequiredInt32(
            SqliteDataReader reader,
            int index)
        {
            long value = reader.GetInt64(index);

            if (value < 1 || value > int.MaxValue)
            {
                throw new InvalidOperationException(
                    "Позиция композиции в альбоме " +
                    "находится вне допустимого диапазона.");
            }

            return (int)value;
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
                throw new InvalidOperationException(
                    "Номер диска или композиции " +
                    "выходит за диапазон UInt32.");
            }

            return (uint)value;
        }


        // ------------------------------------------------------------
        // НОРМАЛИЗАЦИЯ ХЕША ДЛЯ СРАВНЕНИЯ
        // ------------------------------------------------------------

        private static string? NormalizeStoredHash(string? hash)
        {
            if (string.IsNullOrWhiteSpace(hash))
                return null;

            return hash.Trim().ToUpperInvariant();
        }


        // ------------------------------------------------------------
        // ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ
        // ------------------------------------------------------------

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


        private static string FormatDate(
            DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString(
                "O",
                CultureInfo.InvariantCulture);
        }
    }
}
