
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Обеспечивает чтение и запись пользовательских
    /// переопределений метаданных физических композиций.
    ///
    /// Исходные музыкальные теги в Tracks не изменяет.
    ///
    /// Все пакетные операции записи выполняются
    /// в одной транзакции.
    /// </summary>
    public sealed class TrackMetadataOverrideRepository
    {
        private const int QueryChunkSize = 400;

        private readonly LibraryDatabase _database;

        private readonly object _writeLock;


        // ------------------------------------------------------------
        // КОНСТРУКТОР
        // ------------------------------------------------------------

        public TrackMetadataOverrideRepository(
            LibraryDatabase database)
        {
            _database = database ??
                throw new ArgumentNullException(nameof(database));

            _writeLock =
                LibraryWriteCoordinator.GetLock(
                    _database.DatabasePath);
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ОДНОГО ПЕРЕОПРЕДЕЛЕНИЯ
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает пользовательские переопределения композиции.
        ///
        /// Если переопределения отсутствуют, возвращает null.
        /// </summary>
        public TrackMetadataOverrideRecord? GetByTrackId(
            Guid trackId)
        {
            if (trackId == Guid.Empty)
            {
                throw new ArgumentException(
                    "TrackId не может быть пустым.",
                    nameof(trackId));
            }

            IReadOnlyDictionary<Guid, TrackMetadataOverrideRecord>
                records =
                    GetByTrackIds(new[] { trackId });

            return records.TryGetValue(
                trackId,
                out TrackMetadataOverrideRecord? record)
                    ? record
                    : null;
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ НЕСКОЛЬКИХ ПЕРЕОПРЕДЕЛЕНИЙ
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает существующие переопределения
        /// для указанных TrackId.
        ///
        /// Отсутствующие записи в результат не включаются.
        ///
        /// Запросы выполняются небольшими пакетами,
        /// чтобы не превышать лимит SQL-параметров.
        /// </summary>
        public IReadOnlyDictionary<Guid, TrackMetadataOverrideRecord>
            GetByTrackIds(
                IEnumerable<Guid> trackIds)
        {
            if (trackIds == null)
            {
                throw new ArgumentNullException(
                    nameof(trackIds));
            }

            Guid[] ids =
                trackIds
                    .Distinct()
                    .ToArray();

            foreach (Guid trackId in ids)
            {
                if (trackId == Guid.Empty)
                {
                    throw new ArgumentException(
                        "TrackId не может быть пустым.",
                        nameof(trackIds));
                }
            }

            var result =
                new Dictionary<Guid, TrackMetadataOverrideRecord>();

            if (ids.Length == 0)
                return result;

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            for (int start = 0;
                 start < ids.Length;
                 start += QueryChunkSize)
            {
                Guid[] chunk =
                    ids
                        .Skip(start)
                        .Take(QueryChunkSize)
                        .ToArray();

                using SqliteCommand command =
                    connection.CreateCommand();

                var parameterNames =
                    new List<string>(chunk.Length);

                for (int i = 0; i < chunk.Length; i++)
                {
                    string parameterName =
                        "$TrackId" + i;

                    parameterNames.Add(parameterName);

                    command.Parameters.AddWithValue(
                        parameterName,
                        chunk[i].ToString("D"));
                }

                command.CommandText =
                    """
                    SELECT
                        TrackId,

                        HasTitleOverride,
                        TitleOverride,

                        HasArtistNamesOverride,
                        ArtistNamesOverrideJson,

                        HasAlbumTitleOverride,
                        AlbumTitleOverride,

                        HasAlbumArtistNamesOverride,
                        AlbumArtistNamesOverrideJson,

                        AddedUtc,
                        LastUpdatedUtc

                    FROM TrackMetadataOverrides

                    WHERE TrackId IN (
                    """
                    + string.Join(", ", parameterNames)
                    + ");";

                using SqliteDataReader reader =
                    command.ExecuteReader();

                while (reader.Read())
                {
                    TrackMetadataOverrideRecord record =
                        ReadRecord(reader);

                    result.Add(
                        record.TrackId,
                        record);
                }
            }

            return result;
        }


        // ------------------------------------------------------------
        // ПАКЕТНОЕ СОХРАНЕНИЕ
        // ------------------------------------------------------------

        /// <summary>
        /// Добавляет или полностью заменяет пользовательские
        /// переопределения нескольких композиций.
        ///
        /// Переданная запись является полным состоянием
        /// переопределений для указанного TrackId:
        /// поля с Has...Override = false очищаются.
        ///
        /// При обновлении существующей записи AddedUtc сохраняется.
        /// LastUpdatedUtc устанавливается из переданной записи.
        ///
        /// Если хотя бы один TrackId не существует
        /// в Tracks, вся транзакция откатывается
        /// благодаря внешнему ключу SQLite.
        /// </summary>
        public int UpsertMany(
            IEnumerable<TrackMetadataOverrideRecord> records)
        {
            if (records == null)
            {
                throw new ArgumentNullException(
                    nameof(records));
            }

            TrackMetadataOverrideRecord[] items =
                records.ToArray();

            ValidateRecords(items);

            if (items.Length == 0)
                return 0;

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
                    INSERT INTO TrackMetadataOverrides
                    (
                        TrackId,

                        HasTitleOverride,
                        TitleOverride,

                        HasArtistNamesOverride,
                        ArtistNamesOverrideJson,

                        HasAlbumTitleOverride,
                        AlbumTitleOverride,

                        HasAlbumArtistNamesOverride,
                        AlbumArtistNamesOverrideJson,

                        AddedUtc,
                        LastUpdatedUtc
                    )
                    VALUES
                    (
                        $TrackId,

                        $HasTitleOverride,
                        $TitleOverride,

                        $HasArtistNamesOverride,
                        $ArtistNamesOverrideJson,

                        $HasAlbumTitleOverride,
                        $AlbumTitleOverride,

                        $HasAlbumArtistNamesOverride,
                        $AlbumArtistNamesOverrideJson,

                        $AddedUtc,
                        $LastUpdatedUtc
                    )
                    ON CONFLICT(TrackId)
                    DO UPDATE SET
                        HasTitleOverride =
                            excluded.HasTitleOverride,

                        TitleOverride =
                            excluded.TitleOverride,

                        HasArtistNamesOverride =
                            excluded.HasArtistNamesOverride,

                        ArtistNamesOverrideJson =
                            excluded.ArtistNamesOverrideJson,

                        HasAlbumTitleOverride =
                            excluded.HasAlbumTitleOverride,

                        AlbumTitleOverride =
                            excluded.AlbumTitleOverride,

                        HasAlbumArtistNamesOverride =
                            excluded.HasAlbumArtistNamesOverride,

                        AlbumArtistNamesOverrideJson =
                            excluded.AlbumArtistNamesOverrideJson,

                        LastUpdatedUtc =
                            excluded.LastUpdatedUtc;
                    """;

                PrepareParameters(command);

                command.Prepare();

                foreach (TrackMetadataOverrideRecord record in items)
                {
                    SetRecordParameters(
                        command,
                        record);

                    command.ExecuteNonQuery();
                }

                transaction.Commit();
            }

            return items.Length;
        }


        // ------------------------------------------------------------
        // УДАЛЕНИЕ ПЕРЕОПРЕДЕЛЕНИЙ
        // ------------------------------------------------------------

        /// <summary>
        /// Удаляет пользовательские переопределения
        /// для переданных TrackId.
        ///
        /// Самостоятельные композиции и связи исполнителей
        /// не изменяются.
        /// </summary>
        public int DeleteMany(
            IEnumerable<Guid> trackIds)
        {
            if (trackIds == null)
            {
                throw new ArgumentNullException(
                    nameof(trackIds));
            }

            Guid[] ids =
                trackIds
                    .Distinct()
                    .ToArray();

            foreach (Guid trackId in ids)
            {
                if (trackId == Guid.Empty)
                {
                    throw new ArgumentException(
                        "TrackId не может быть пустым.",
                        nameof(trackIds));
                }
            }

            if (ids.Length == 0)
                return 0;

            _database.Initialize();

            int deletedCount = 0;

            lock (_writeLock)
            {
                using SqliteConnection connection =
                    _database.OpenConnection();

                using SqliteTransaction transaction =
                    connection.BeginTransaction();

                for (int start = 0;
                     start < ids.Length;
                     start += QueryChunkSize)
                {
                    Guid[] chunk =
                        ids
                            .Skip(start)
                            .Take(QueryChunkSize)
                            .ToArray();

                    using SqliteCommand command =
                        connection.CreateCommand();

                    command.Transaction = transaction;

                    var parameterNames =
                        new List<string>(chunk.Length);

                    for (int i = 0; i < chunk.Length; i++)
                    {
                        string parameterName =
                            "$TrackId" + i;

                        parameterNames.Add(parameterName);

                        command.Parameters.AddWithValue(
                            parameterName,
                            chunk[i].ToString("D"));
                    }

                    command.CommandText =
                        """
                        DELETE FROM TrackMetadataOverrides
                        WHERE TrackId IN (
                        """
                        + string.Join(", ", parameterNames)
                        + ");";

                    deletedCount +=
                        command.ExecuteNonQuery();
                }

                transaction.Commit();
            }

            return deletedCount;
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ПЕРЕД СОХРАНЕНИЕМ
        // ------------------------------------------------------------

        private static void ValidateRecords(
            IReadOnlyCollection<TrackMetadataOverrideRecord> records)
        {
            var trackIds =
                new HashSet<Guid>();

            foreach (TrackMetadataOverrideRecord record in records)
            {
                if (record == null)
                {
                    throw new InvalidOperationException(
                        "Пакет содержит пустую запись переопределения.");
                }

                if (record.TrackId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "TrackId переопределения не может быть пустым.");
                }

                if (!trackIds.Add(record.TrackId))
                {
                    throw new InvalidOperationException(
                        "В одном пакете обнаружен повторяющийся TrackId.");
                }

                if (record.HasTitleOverride &&
                    record.TitleOverride == null)
                {
                    throw new InvalidOperationException(
                        "При HasTitleOverride = true " +
                        "TitleOverride не может быть null.");
                }

                if (record.ArtistNamesOverride == null)
                {
                    throw new InvalidOperationException(
                        "ArtistNamesOverride не может быть null.");
                }

                if (record.AlbumArtistNamesOverride == null)
                {
                    throw new InvalidOperationException(
                        "AlbumArtistNamesOverride не может быть null.");
                }

                ValidateNames(
                    record.ArtistNamesOverride,
                    nameof(record.ArtistNamesOverride));

                ValidateNames(
                    record.AlbumArtistNamesOverride,
                    nameof(record.AlbumArtistNamesOverride));

                if (record.AddedUtc == default)
                {
                    throw new InvalidOperationException(
                        "AddedUtc не может быть пустой датой.");
                }

                if (record.LastUpdatedUtc == default)
                {
                    throw new InvalidOperationException(
                        "LastUpdatedUtc не может быть пустой датой.");
                }
            }
        }


        private static void ValidateNames(
            IReadOnlyList<string> names,
            string propertyName)
        {
            foreach (string? name in names)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    throw new InvalidOperationException(
                        $"{propertyName} содержит пустое имя исполнителя.");
                }
            }
        }


        // ------------------------------------------------------------
        // ПОДГОТОВКА SQL-ПАРАМЕТРОВ
        // ------------------------------------------------------------

        private static void PrepareParameters(
            SqliteCommand command)
        {
            AddParameter(command, "$TrackId", SqliteType.Text);

            AddParameter(command, "$HasTitleOverride", SqliteType.Integer);
            AddParameter(command, "$TitleOverride", SqliteType.Text);

            AddParameter(command, "$HasArtistNamesOverride", SqliteType.Integer);
            AddParameter(command, "$ArtistNamesOverrideJson", SqliteType.Text);

            AddParameter(command, "$HasAlbumTitleOverride", SqliteType.Integer);
            AddParameter(command, "$AlbumTitleOverride", SqliteType.Text);

            AddParameter(command, "$HasAlbumArtistNamesOverride", SqliteType.Integer);
            AddParameter(command, "$AlbumArtistNamesOverrideJson", SqliteType.Text);

            AddParameter(command, "$AddedUtc", SqliteType.Text);
            AddParameter(command, "$LastUpdatedUtc", SqliteType.Text);
        }


        // ------------------------------------------------------------
        // ЗАПОЛНЕНИЕ SQL-ПАРАМЕТРОВ
        // ------------------------------------------------------------

        private static void SetRecordParameters(
            SqliteCommand command,
            TrackMetadataOverrideRecord record)
        {
            SetParameter(
                command,
                "$TrackId",
                record.TrackId.ToString("D"));

            SetParameter(
                command,
                "$HasTitleOverride",
                record.HasTitleOverride ? 1 : 0);

            SetParameter(
                command,
                "$TitleOverride",
                record.HasTitleOverride
                    ? record.TitleOverride
                    : null);

            SetParameter(
                command,
                "$HasArtistNamesOverride",
                record.HasArtistNamesOverride ? 1 : 0);

            SetParameter(
                command,
                "$ArtistNamesOverrideJson",
                record.HasArtistNamesOverride
                    ? JsonSerializer.Serialize(
                        record.ArtistNamesOverride)
                    : "[]");

            SetParameter(
                command,
                "$HasAlbumTitleOverride",
                record.HasAlbumTitleOverride ? 1 : 0);

            SetParameter(
                command,
                "$AlbumTitleOverride",
                record.HasAlbumTitleOverride
                    ? record.AlbumTitleOverride
                    : null);

            SetParameter(
                command,
                "$HasAlbumArtistNamesOverride",
                record.HasAlbumArtistNamesOverride ? 1 : 0);

            SetParameter(
                command,
                "$AlbumArtistNamesOverrideJson",
                record.HasAlbumArtistNamesOverride
                    ? JsonSerializer.Serialize(
                        record.AlbumArtistNamesOverride)
                    : "[]");

            SetParameter(
                command,
                "$AddedUtc",
                FormatDate(record.AddedUtc));

            SetParameter(
                command,
                "$LastUpdatedUtc",
                FormatDate(record.LastUpdatedUtc));
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ЗАПИСИ
        // ------------------------------------------------------------

        private static TrackMetadataOverrideRecord ReadRecord(
            SqliteDataReader reader)
        {
            return new TrackMetadataOverrideRecord
            {
                TrackId =
                    Guid.Parse(reader.GetString(0)),

                HasTitleOverride =
                    reader.GetInt64(1) != 0,

                TitleOverride =
                    ReadNullableString(reader, 2),

                HasArtistNamesOverride =
                    reader.GetInt64(3) != 0,

                ArtistNamesOverride =
                    ReadStringArray(reader.GetString(4)),

                HasAlbumTitleOverride =
                    reader.GetInt64(5) != 0,

                AlbumTitleOverride =
                    ReadNullableString(reader, 6),

                HasAlbumArtistNamesOverride =
                    reader.GetInt64(7) != 0,

                AlbumArtistNamesOverride =
                    ReadStringArray(reader.GetString(8)),

                AddedUtc =
                    ReadRequiredDate(reader, 9),

                LastUpdatedUtc =
                    ReadRequiredDate(reader, 10)
            };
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


        private static string FormatDate(
            DateTimeOffset value)
        {
            return value
                .ToUniversalTime()
                .ToString(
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


        private static DateTimeOffset ReadRequiredDate(
            SqliteDataReader reader,
            int index)
        {
            return DateTimeOffset.Parse(
                reader.GetString(index),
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
}
