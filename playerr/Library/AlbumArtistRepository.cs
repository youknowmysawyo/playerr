
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Обеспечивает чтение и изменение связей
    /// между альбомами и исполнителями.
    ///
    /// Связи сохраняют порядок исполнителей и CreditName.
    ///
    /// Замена связей не удаляет сами альбомы
    /// или записи исполнителей.
    ///
    /// Все операции записи выполняются транзакционно.
    /// </summary>
    public sealed class AlbumArtistRepository
    {
        private readonly LibraryDatabase _database;
        private readonly object _writeLock;


        // ------------------------------------------------------------
        // КОНСТРУКТОР
        // ------------------------------------------------------------

        public AlbumArtistRepository(LibraryDatabase database)
        {
            _database = database ??
                throw new ArgumentNullException(nameof(database));

            _writeLock =
                LibraryWriteCoordinator.GetLock(
                    _database.DatabasePath);
        }


        // ------------------------------------------------------------
        // ЗАМЕНА ИСПОЛНИТЕЛЕЙ ОДНОГО АЛЬБОМА
        // ------------------------------------------------------------

        /// <summary>
        /// Полностью заменяет список исполнителей альбома.
        ///
        /// Пустой список удаляет только связи этого альбома
        /// с исполнителями.
        ///
        /// Все записи должны иметь указанный AlbumId.
        /// </summary>
        public int ReplaceForAlbum(
            Guid albumId,
            IEnumerable<AlbumArtistRecord> artistLinks)
        {
            if (albumId == Guid.Empty)
            {
                throw new ArgumentException(
                    "AlbumId не может быть пустым.",
                    nameof(albumId));
            }

            if (artistLinks == null)
            {
                throw new ArgumentNullException(
                    nameof(artistLinks));
            }

            AlbumArtistRecord[] records =
                artistLinks.ToArray();

            var replacements =
                new Dictionary<Guid, IReadOnlyList<AlbumArtistRecord>>
                {
                    [albumId] = records
                };

            return ReplaceForAlbums(replacements);
        }


        // ------------------------------------------------------------
        // ПАКЕТНАЯ ЗАМЕНА СВЯЗЕЙ НЕСКОЛЬКИХ АЛЬБОМОВ
        // ------------------------------------------------------------

        /// <summary>
        /// Полностью заменяет списки исполнителей нескольких альбомов
        /// в рамках одной транзакции.
        ///
        /// Ключ словаря — AlbumId.
        /// Значение — полный новый список связей этого альбома.
        ///
        /// Пустой список удаляет все связи указанного альбома.
        ///
        /// Если хотя бы одна связь некорректна или SQLite отклоняет
        /// операцию, изменения всего пакета откатываются.
        /// </summary>
        public int ReplaceForAlbums(
            IReadOnlyDictionary<Guid, IReadOnlyList<AlbumArtistRecord>>
                replacements)
        {
            if (replacements == null)
            {
                throw new ArgumentNullException(
                    nameof(replacements));
            }

            ValidateReplacements(
                replacements,
                out int totalLinks);

            if (replacements.Count == 0)
                return 0;

            _database.Initialize();

            lock (_writeLock)
            {
                using SqliteConnection connection =
                    _database.OpenConnection();

                using SqliteTransaction transaction =
                    connection.BeginTransaction();

                // Удаляем только старые связи альбомов.
                using SqliteCommand deleteCommand =
                    connection.CreateCommand();

                deleteCommand.Transaction = transaction;

                deleteCommand.CommandText =
                    """
                    DELETE FROM AlbumArtists
                    WHERE AlbumId = $AlbumId;
                    """;

                deleteCommand.Parameters.Add(
                    "$AlbumId",
                    SqliteType.Text);

                deleteCommand.Prepare();


                // Создаём новые связи.
                using SqliteCommand insertCommand =
                    connection.CreateCommand();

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

                insertCommand.Parameters.Add(
                    "$AlbumArtistId",
                    SqliteType.Text);

                insertCommand.Parameters.Add(
                    "$AlbumId",
                    SqliteType.Text);

                insertCommand.Parameters.Add(
                    "$ArtistId",
                    SqliteType.Text);

                insertCommand.Parameters.Add(
                    "$Position",
                    SqliteType.Integer);

                insertCommand.Parameters.Add(
                    "$CreditName",
                    SqliteType.Text);

                insertCommand.Prepare();


                // Каждый альбом обрабатывается отдельно,
                // но все изменения входят в одну транзакцию.
                foreach (var group in replacements)
                {
                    Guid albumId = group.Key;

                    deleteCommand.Parameters[
                        "$AlbumId"].Value =
                        albumId.ToString("D");

                    deleteCommand.ExecuteNonQuery();

                    foreach (AlbumArtistRecord link in group.Value)
                    {
                        insertCommand.Parameters[
                            "$AlbumArtistId"].Value =
                            link.AlbumArtistId.ToString("D");

                        insertCommand.Parameters[
                            "$AlbumId"].Value =
                            link.AlbumId.ToString("D");

                        insertCommand.Parameters[
                            "$ArtistId"].Value =
                            link.ArtistId.ToString("D");

                        insertCommand.Parameters[
                            "$Position"].Value =
                            link.Position;

                        insertCommand.Parameters[
                            "$CreditName"].Value =
                            NormalizeOptionalText(link.CreditName)
                            ?? (object)DBNull.Value;

                        insertCommand.ExecuteNonQuery();
                    }
                }

                transaction.Commit();
            }

            return totalLinks;
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ИСПОЛНИТЕЛЕЙ АЛЬБОМА
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает связи альбома с исполнителями
        /// в порядке Position по возрастанию.
        ///
        /// Сохраняет AlbumArtistId, ArtistId и исходный CreditName.
        ///
        /// Если у альбома нет исполнителей, возвращает пустой список.
        /// </summary>
        public IReadOnlyList<AlbumArtistRecord>
            GetArtistLinksForAlbum(Guid albumId)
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
                SELECT
                    AlbumArtistId,
                    AlbumId,
                    ArtistId,
                    Position,
                    CreditName

                FROM AlbumArtists

                WHERE AlbumId = $AlbumId

                ORDER BY
                    Position ASC,
                    AlbumArtistId ASC;
                """;

            command.Parameters.AddWithValue(
                "$AlbumId",
                albumId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            return ReadLinks(reader);
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ АЛЬБОМОВ ИСПОЛНИТЕЛЯ
        // ------------------------------------------------------------

        /// <summary>
        /// Возвращает все связи указанного исполнителя с альбомами.
        ///
        /// Один исполнитель может входить в несколько альбомов,
        /// включая разные издания одного и того же выпуска.
        ///
        /// Сами альбомы не дублируются и не объединяются.
        /// </summary>
        public IReadOnlyList<AlbumArtistRecord>
            GetAlbumLinksForArtist(Guid artistId)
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
                    AlbumArtistId,
                    AlbumId,
                    ArtistId,
                    Position,
                    CreditName

                FROM AlbumArtists

                WHERE ArtistId = $ArtistId

                ORDER BY
                    AlbumId ASC,
                    Position ASC,
                    AlbumArtistId ASC;
                """;

            command.Parameters.AddWithValue(
                "$ArtistId",
                artistId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            return ReadLinks(reader);
        }


        // ------------------------------------------------------------
        // УДАЛЕНИЕ ОДНОЙ СВЯЗИ
        // ------------------------------------------------------------

        /// <summary>
        /// Удаляет только конкретную связь альбома с исполнителем.
        ///
        /// Альбом и исполнитель остаются в библиотеке.
        ///
        /// Возвращает true, если связь существовала и была удалена.
        /// </summary>
        public bool RemoveLink(Guid albumArtistId)
        {
            if (albumArtistId == Guid.Empty)
            {
                throw new ArgumentException(
                    "AlbumArtistId не может быть пустым.",
                    nameof(albumArtistId));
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
                    DELETE FROM AlbumArtists
                    WHERE AlbumArtistId = $AlbumArtistId;
                    """;

                command.Parameters.AddWithValue(
                    "$AlbumArtistId",
                    albumArtistId.ToString("D"));

                int affectedRows =
                    command.ExecuteNonQuery();

                transaction.Commit();

                return affectedRows > 0;
            }
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ЗАМЕНЯЕМЫХ СВЯЗЕЙ
        // ------------------------------------------------------------

        private static void ValidateReplacements(
            IReadOnlyDictionary<Guid, IReadOnlyList<AlbumArtistRecord>>
                replacements,
            out int totalLinks)
        {
            totalLinks = 0;

            var allLinkIds = new HashSet<Guid>();

            foreach (var group in replacements)
            {
                Guid albumId = group.Key;

                if (albumId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "AlbumId в пакете замен не может быть пустым.");
                }

                if (group.Value == null)
                {
                    throw new InvalidOperationException(
                        "Список связей альбома не может быть null.");
                }

                var positions = new HashSet<int>();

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
                            "AlbumId связи не совпадает с ключом пакета.");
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
                            "Позиции исполнителей одного альбома " +
                            "должны быть уникальными.");
                    }

                    totalLinks++;
                }
            }
        }


        // ------------------------------------------------------------
        // СБОРКА РЕЗУЛЬТАТОВ ЧТЕНИЯ
        // ------------------------------------------------------------

        private static IReadOnlyList<AlbumArtistRecord> ReadLinks(
            SqliteDataReader reader)
        {
            var result = new List<AlbumArtistRecord>();

            while (reader.Read())
            {
                result.Add(new AlbumArtistRecord
                {
                    AlbumArtistId =
                        Guid.Parse(reader.GetString(0)),

                    AlbumId =
                        Guid.Parse(reader.GetString(1)),

                    ArtistId =
                        Guid.Parse(reader.GetString(2)),

                    Position =
                        checked((int)reader.GetInt64(3)),

                    CreditName =
                        ReadNullableString(reader, 4)
                });
            }

            return result;
        }


        // ------------------------------------------------------------
        // ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ
        // ------------------------------------------------------------

        private static string? NormalizeOptionalText(
            string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return value.Trim();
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
