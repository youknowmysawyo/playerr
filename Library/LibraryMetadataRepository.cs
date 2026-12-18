
using System;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Хранит служебные версии и параметры музыкальной библиотеки.
    /// </summary>
    public sealed class LibraryMetadataRepository
    {
        public const int CurrentAlbumCatalogVersion = 2;

        private const string AlbumCatalogVersionKey =
            "AlbumCatalogVersion";

        private readonly LibraryDatabase _database;
        private readonly object _writeLock;


        public LibraryMetadataRepository(
            LibraryDatabase database)
        {
            _database = database ??
                throw new ArgumentNullException(nameof(database));

            _writeLock =
                LibraryWriteCoordinator.GetLock(
                    _database.DatabasePath);
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ВЕРСИИ КАТАЛОГА
        // ------------------------------------------------------------

        public int GetAlbumCatalogVersion()
        {
            _database.Initialize();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT MetadataValue
                FROM LibraryMetadata
                WHERE MetadataKey = $MetadataKey
                LIMIT 1;
                """;

            command.Parameters.AddWithValue(
                "$MetadataKey",
                AlbumCatalogVersionKey);

            object? result =
                command.ExecuteScalar();

            if (result == null || result == DBNull.Value)
                return 0;

            string value =
                Convert.ToString(
                    result,
                    CultureInfo.InvariantCulture) ?? string.Empty;

            if (!int.TryParse(
                value,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int version) ||
                version < 0)
            {
                throw new InvalidDataException(
                    "В базе данных сохранена некорректная " +
                    "версия каталога альбомов.");
            }

            return version;
        }


        // ------------------------------------------------------------
        // СОХРАНЕНИЕ ВЕРСИИ КАТАЛОГА
        // ------------------------------------------------------------

        public void SetAlbumCatalogVersion(int version)
        {
            if (version < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(version));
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
                    INSERT INTO LibraryMetadata
                    (
                        MetadataKey,
                        MetadataValue
                    )
                    VALUES
                    (
                        $MetadataKey,
                        $MetadataValue
                    )
                    ON CONFLICT(MetadataKey)
                    DO UPDATE SET
                        MetadataValue = excluded.MetadataValue;
                    """;

                command.Parameters.AddWithValue(
                    "$MetadataKey",
                    AlbumCatalogVersionKey);

                command.Parameters.AddWithValue(
                    "$MetadataValue",
                    version.ToString(
                        CultureInfo.InvariantCulture));

                command.ExecuteNonQuery();

                transaction.Commit();
            }
        }
    }
}
