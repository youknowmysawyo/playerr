
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Обеспечивает чтение и запись альбомов музыкальной библиотеки.
    ///
    /// Основные операции записи выполняются пакетами
    /// в одной транзакции.
    ///
    /// Идентичность альбома определяется по AlbumId.
    /// Разные издания одного альбома сохраняются отдельно.
    ///
    /// Класс не зависит от WPF и не блокирует UI самостоятельно.
    /// </summary>
    public sealed class AlbumRepository
    {
        private readonly LibraryDatabase _database;
        private readonly object _writeLock;


        // ------------------------------------------------------------
        // КОНСТРУКТОР
        // ------------------------------------------------------------

        public AlbumRepository(LibraryDatabase database)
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
        /// Добавляет или обновляет несколько альбомов
        /// в рамках одной транзакции.
        ///
        /// Существующий AlbumId сохраняется.
        ///
        /// Разные издания с одинаковыми названиями
        /// остаются отдельными записями.
        ///
        /// При обновлении существующей записи AddedUtc сохраняется.
        /// </summary>
        public int UpsertMany(IEnumerable<AlbumRecord> albums)
        {
            if (albums == null)
                throw new ArgumentNullException(nameof(albums));

            AlbumRecord[] records = albums.ToArray();

            ValidateAlbums(records);

            if (records.Length == 0)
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
                command.CommandText = AlbumUpsertSql;

                PrepareAlbumParameters(command);
                command.Prepare();

                foreach (AlbumRecord album in records)
                {
                    SetAlbumParameters(command, album);
                    command.ExecuteNonQuery();
                }

                transaction.Commit();
            }

            return records.Length;
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ВСЕХ АЛЬБОМОВ
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает полный каталог альбомов.
        ///
        /// Альбомы с одной уникальной композицией также
        /// возвращаются, поскольку они должны сохраняться
        /// в каталоге и учитываться при повторном построении.
        ///
        /// Основной порядок:
        /// 1. MaxPhysicalFileOrderNumber по убыванию;
        /// 2. название с учётом SortTitle;
        /// 3. Title;
        /// 4. AlbumId.
        ///
        /// Пагинация позволяет получать большой каталог
        /// отдельными порциями.
        /// </summary>
        public IReadOnlyList<AlbumRecord> GetAlbumsOrdered(
            int? limit = null,
            int offset = 0)
        {
            ValidatePagination(limit, offset);

            if (limit == 0)
                return Array.Empty<AlbumRecord>();

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                BuildAlbumSelectSql(limit, offset);

            AddPaginationParameters(
                command,
                limit,
                offset);

            using SqliteDataReader reader =
                command.ExecuteReader();

            return ReadAlbums(reader);
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ АЛЬБОМОВ ДЛЯ ОСНОВНОГО СПИСКА
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает только альбомы, содержащие
        /// не менее двух уникальных композиций.
        ///
        /// Уникальность здесь обеспечивается построителем:
        /// каждая уникальная композиция представлена одной
        /// записью AlbumTracks.
        ///
        /// Этот метод предназначен для интерфейса.
        /// Для восстановления существующих AlbumId
        /// необходимо использовать GetAlbumsOrdered().
        /// </summary>
        public IReadOnlyList<AlbumRecord>
            GetAlbumsForDisplayOrdered(
                int? limit = null,
                int offset = 0)
        {
            ValidatePagination(limit, offset);

            if (limit == 0)
                return Array.Empty<AlbumRecord>();

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                BuildAlbumSelectSql(
                    limit,
                    offset,
                    onlyAlbumsWithTwoTracks: true);

            AddPaginationParameters(
                command,
                limit,
                offset);

            using SqliteDataReader reader =
                command.ExecuteReader();

            return ReadAlbums(reader);
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ АЛЬБОМА ПО ИДЕНТИФИКАТОРУ
        // ------------------------------------------------------------

        public AlbumRecord? GetAlbumById(Guid albumId)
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
                AlbumSelectSql
                + "\n"
                + """
                  WHERE AlbumId = $AlbumId
                  LIMIT 1;
                  """;

            command.Parameters.AddWithValue(
                "$AlbumId",
                albumId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            return reader.Read()
                ? ReadAlbum(reader)
                : null;
        }


        // ------------------------------------------------------------
        // ПОИСК ПО MUSICBRAINZ RELEASE ID
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает все альбомы с указанным MusicBrainz Release ID.
        ///
        /// Возвращается список, а не одна запись:
        /// репозиторий не предполагает, что внешний идентификатор
        /// всегда присутствует только у одного локального AlbumId.
        /// </summary>
        public IReadOnlyList<AlbumRecord>
            FindAlbumsByMusicBrainzReleaseId(
                string musicBrainzReleaseId)
        {
            return FindAlbumsByExactField(
                "MusicBrainzReleaseId",
                musicBrainzReleaseId,
                ignoreCase: true);
        }


        // ------------------------------------------------------------
        // ПОИСК ПО MUSICBRAINZ RELEASE GROUP ID
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает все издания одной группы выпусков.
        ///
        /// У разных изданий одного альбома могут совпадать
        /// ReleaseGroupId, но отличаться ReleaseId и AlbumId.
        /// </summary>
        public IReadOnlyList<AlbumRecord>
            FindAlbumsByMusicBrainzReleaseGroupId(
                string musicBrainzReleaseGroupId)
        {
            return FindAlbumsByExactField(
                "MusicBrainzReleaseGroupId",
                musicBrainzReleaseGroupId,
                ignoreCase: true);
        }


        // ------------------------------------------------------------
        // ПОИСК ПО ШТРИХКОДУ
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает все альбомы с указанным штрихкодом.
        ///
        /// Совпадение штрихкода не приводит к объединению записей.
        /// </summary>
        public IReadOnlyList<AlbumRecord> FindAlbumsByBarcode(
            string barcode)
        {
            return FindAlbumsByExactField(
                "Barcode",
                barcode,
                ignoreCase: false);
        }


        // ------------------------------------------------------------
        // ПОИСК ПО КАТАЛОЖНОМУ НОМЕРУ
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает все альбомы с указанным каталожным номером.
        ///
        /// Одинаковые номера могут встречаться у разных лейблов,
        /// поэтому поиск может вернуть несколько результатов.
        /// </summary>
        public IReadOnlyList<AlbumRecord>
            FindAlbumsByCatalogNumber(string catalogNumber)
        {
            return FindAlbumsByExactField(
                "CatalogNumber",
                catalogNumber,
                ignoreCase: true);
        }


        // ------------------------------------------------------------
        // КОЛИЧЕСТВО АЛЬБОМОВ
        // ------------------------------------------------------------

        public long GetAlbumCount()
        {
            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                "SELECT COUNT(*) FROM Albums;";

            return Convert.ToInt64(
                command.ExecuteScalar(),
                CultureInfo.InvariantCulture);
        }


        // ------------------------------------------------------------
        // SQL: СОХРАНЕНИЕ АЛЬБОМОВ
        // ------------------------------------------------------------

        private const string AlbumUpsertSql =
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
                LastUpdatedUtc,
                MaxPhysicalFileOrderNumber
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
                $LastUpdatedUtc,
                $MaxPhysicalFileOrderNumber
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
                MusicBrainzReleaseGroupId =
                    excluded.MusicBrainzReleaseGroupId,
                Comment = excluded.Comment,
                LastUpdatedUtc = excluded.LastUpdatedUtc,
                MaxPhysicalFileOrderNumber =
                    excluded.MaxPhysicalFileOrderNumber;
            """;


        private static void PrepareAlbumParameters(
            SqliteCommand command)
        {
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
            AddParameter(
                command,
                "$MaxPhysicalFileOrderNumber",
                SqliteType.Integer);
        }


        private static void SetAlbumParameters(
            SqliteCommand command,
            AlbumRecord album)
        {
            SetParameter(
                command,
                "$AlbumId",
                album.AlbumId.ToString("D"));

            SetParameter(
                command,
                "$Title",
                album.Title.Trim());

            SetParameter(
                command,
                "$SortTitle",
                NormalizeOptionalText(album.SortTitle));

            SetParameter(
                command,
                "$Year",
                album.Year.HasValue
                    ? (long)album.Year.Value
                    : null);

            SetParameter(
                command,
                "$EditionDescription",
                NormalizeOptionalText(album.EditionDescription));

            SetParameter(
                command,
                "$ReleaseCountry",
                NormalizeOptionalText(album.ReleaseCountry));

            SetParameter(
                command,
                "$RecordLabel",
                NormalizeOptionalText(album.RecordLabel));

            SetParameter(
                command,
                "$CatalogNumber",
                NormalizeOptionalText(album.CatalogNumber));

            SetParameter(
                command,
                "$Barcode",
                NormalizeOptionalText(album.Barcode));

            SetParameter(
                command,
                "$IsCompilation",
                album.IsCompilation ? 1 : 0);

            SetParameter(
                command,
                "$MusicBrainzReleaseId",
                NormalizeOptionalText(album.MusicBrainzReleaseId));

            SetParameter(
                command,
                "$MusicBrainzReleaseGroupId",
                NormalizeOptionalText(album.MusicBrainzReleaseGroupId));

            SetParameter(
                command,
                "$Comment",
                NormalizeOptionalText(album.Comment));

            SetParameter(
                command,
                "$AddedUtc",
                FormatDate(album.AddedUtc));

            SetParameter(
                command,
                "$LastUpdatedUtc",
                FormatDate(album.LastUpdatedUtc));

            SetParameter(
                command,
                "$MaxPhysicalFileOrderNumber",
                album.MaxPhysicalFileOrderNumber);
        }


        // ------------------------------------------------------------
        // ПОИСК ПО ТОЧНОМУ ЗНАЧЕНИЮ ПОЛЯ
        // ------------------------------------------------------------

        /// <summary>
        /// Ищет совпадения по одному из заранее определённых
        /// столбцов Albums.
        ///
        /// Название столбца передаётся только из внутренних
        /// методов репозитория, а не от внешнего пользователя.
        /// </summary>
        private IReadOnlyList<AlbumRecord> FindAlbumsByExactField(
            string columnName,
            string value,
            bool ignoreCase)
        {
            if (string.IsNullOrWhiteSpace(value))
                return Array.Empty<AlbumRecord>();

            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            string comparison = ignoreCase
                ? " COLLATE NOCASE"
                : string.Empty;

            // Разделитель строки перед WHERE обязателен.
            command.CommandText =
                AlbumSelectSql
                + "\nWHERE "
                + columnName
                + " = $Value"
                + comparison
                + "\n"
                + AlbumOrderSql
                + ";";

            command.Parameters.AddWithValue(
                "$Value",
                value.Trim());

            using SqliteDataReader reader =
                command.ExecuteReader();

            return ReadAlbums(reader);
        }


        // ------------------------------------------------------------
        // ПОСТРОЕНИЕ ЗАПРОСА ЧТЕНИЯ
        // ------------------------------------------------------------

        private static string BuildAlbumSelectSql(
            int? limit,
            int offset,
            bool onlyAlbumsWithTwoTracks = false)
        {
            // Отдельный перевод строки предотвращает склеивание
            // последней строки SELECT с ORDER BY.
            string sql =
                AlbumSelectSql
                + "\n";

            if (onlyAlbumsWithTwoTracks)
            {
                sql +=
                    """
                    WHERE
                    (
                        SELECT COUNT(*)
                        FROM AlbumTracks AS AlbumLink
                        WHERE AlbumLink.AlbumId = Albums.AlbumId
                    ) >= 2

                    """;
            }

            sql += AlbumOrderSql;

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


        private const string AlbumSelectSql =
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
                Comment,
                AddedUtc,
                LastUpdatedUtc,
                MaxPhysicalFileOrderNumber
            FROM Albums
            """;


        private const string AlbumOrderSql =
            """
            ORDER BY
                MaxPhysicalFileOrderNumber DESC,
                COALESCE(
                    NULLIF(TRIM(SortTitle), ''),
                    Title
                ) COLLATE NOCASE ASC,
                Title COLLATE NOCASE ASC,
                AlbumId ASC
            """;


        // ------------------------------------------------------------
        // СБОРКА РЕЗУЛЬТАТОВ ЧТЕНИЯ
        // ------------------------------------------------------------

        private static IReadOnlyList<AlbumRecord> ReadAlbums(
            SqliteDataReader reader)
        {
            var result = new List<AlbumRecord>();

            while (reader.Read())
            {
                result.Add(ReadAlbum(reader));
            }

            return result;
        }


        private static AlbumRecord ReadAlbum(
            SqliteDataReader reader)
        {
            return new AlbumRecord
            {
                AlbumId =
                    Guid.Parse(reader.GetString(0)),

                Title =
                    reader.GetString(1),

                SortTitle =
                    ReadNullableString(reader, 2),

                Year =
                    ReadNullableUInt32(reader, 3),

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
                    ReadNullableString(reader, 12),

                AddedUtc =
                    ReadRequiredDate(reader, 13),

                LastUpdatedUtc =
                    ReadNullableDate(reader, 14),

                MaxPhysicalFileOrderNumber =
                    ReadNullableInt64(reader, 15)
            };
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ПАКЕТА АЛЬБОМОВ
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
                        "В одном пакете обнаружен повторяющийся AlbumId.");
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

                if (album.MaxPhysicalFileOrderNumber < 0)
                {
                    throw new InvalidOperationException(
                        "MaxPhysicalFileOrderNumber не может быть отрицательным.");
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


        private static string? NormalizeOptionalText(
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
                    "Год альбома выходит за диапазон UInt32.");
            }

            return (uint)value;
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
