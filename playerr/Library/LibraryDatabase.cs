
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Управляет подключением к SQLite и инициализацией
    /// музыкальной библиотеки.
    ///
    /// Не зависит от WPF и не выполняет сканирование
    /// музыкальных файлов самостоятельно.
    /// </summary>
    public sealed class LibraryDatabase
    {
        // ------------------------------------------------------------
        // ВЕРСИЯ СХЕМЫ БАЗЫ
        // ------------------------------------------------------------

        private const int CurrentSchemaVersion = 8;

        private readonly string _connectionString;
        private readonly string _migrationBackupDirectory;
        private readonly object _initializationLock;

        private volatile bool _isInitialized;

        // Все объекты LibraryDatabase для одного физического файла
        // используют общее состояние доступа. Это важно, поскольку
        // интерфейс создаёт несколько экземпляров repositories/database.
        private sealed class DatabaseAccessState
        {
            public object SyncRoot { get; } = new();

            public object InitializationLock { get; } = new();

            public SemaphoreSlim ExclusiveMutex { get; } = new(1, 1);

            public int ActiveConnections;

            public bool ExclusiveAccessRequested;

            public bool ExclusiveAccessHeld;
        }

        private static readonly ConcurrentDictionary<string, DatabaseAccessState>
            SharedAccessStates =
                new(StringComparer.OrdinalIgnoreCase);

        private readonly DatabaseAccessState _accessState;


        // ------------------------------------------------------------
        // ПУТЬ К БАЗЕ
        // ------------------------------------------------------------

        public string DatabasePath { get; }


        public LibraryDatabase()
            : this(GetDefaultDatabasePath(), null)
        {
        }


        public LibraryDatabase(string databasePath)
            : this(databasePath, null)
        {
        }


        public LibraryDatabase(
            string databasePath,
            string? migrationBackupDirectory)
        {
            if (string.IsNullOrWhiteSpace(databasePath))
            {
                throw new ArgumentException(
                    "Путь к базе данных не может быть пустым.",
                    nameof(databasePath));
            }

            DatabasePath = Path.GetFullPath(databasePath);

            _migrationBackupDirectory =
                string.IsNullOrWhiteSpace(migrationBackupDirectory)
                    ? GetDefaultMigrationBackupDirectory()
                    : Path.GetFullPath(migrationBackupDirectory);

            _accessState =
                SharedAccessStates.GetOrAdd(
                    DatabasePath,
                    _ => new DatabaseAccessState());

            _initializationLock =
                _accessState.InitializationLock;

            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = true
            };

            _connectionString = builder.ToString();
        }


        private static string GetDefaultMigrationBackupDirectory()
        {
            string localAppData =
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData);

            if (string.IsNullOrWhiteSpace(localAppData))
            {
                throw new InvalidOperationException(
                    "Не удалось определить папку LocalApplicationData " +
                    "для резервной копии миграции SQLite.");
            }

            return Path.Combine(
                localAppData,
                "playerr",
                "Backups");
        }


        public static string GetDefaultDatabasePath()
        {
            string localAppData =
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData);

            if (string.IsNullOrWhiteSpace(localAppData))
            {
                throw new InvalidOperationException(
                    "Не удалось определить папку LocalApplicationData.");
            }

            return Path.Combine(
                localAppData,
                "playerr",
                "Library",
                "playerr-library.sqlite3");
        }


        // ------------------------------------------------------------
        // ИНИЦИАЛИЗАЦИЯ
        // ------------------------------------------------------------

        /// <summary>
        /// Создаёт каталог базы данных, если он отсутствует,
        /// включает необходимые режимы SQLite и создаёт
        /// или обновляет схему.
        ///
        /// Миграции выполняются последовательно.
        /// Повторный вызов не пересоздаёт существующую базу
        /// и не удаляет сохранённые данные.
        /// </summary>
        public void Initialize()
        {
            if (_isInitialized)
                return;

            lock (_initializationLock)
            {
                if (_isInitialized)
                    return;

                string? directory =
                    Path.GetDirectoryName(DatabasePath);

                if (string.IsNullOrWhiteSpace(directory))
                {
                    throw new InvalidOperationException(
                        "Не удалось определить папку базы данных.");
                }

                Directory.CreateDirectory(directory);

                using SqliteConnection connection =
                    OpenTrackedConnectionCore();

                // WAL позволяет читать базу параллельно
                // с последовательной записью.
                ExecuteScalar(
                    connection,
                    "PRAGMA journal_mode = WAL;");

                object? versionResult =
                    ExecuteScalar(
                        connection,
                        "PRAGMA user_version;");

                int schemaVersion =
                    Convert.ToInt32(versionResult);

                if (schemaVersion > CurrentSchemaVersion)
                {
                    throw new NotSupportedException(
                        $"Версия базы данных {schemaVersion} " +
                        $"новее поддерживаемой версии " +
                        $"{CurrentSchemaVersion}.");
                }

                // До первой миграции существующей базы создаём полную
                // резервную копию. Этот этап выполняется при штатной
                // загрузке библиотеки, ещё до запуска синхронизации.
                //
                // Если резервирование не удалось, миграции не начинаются:
                // существующая схема и данные остаются без изменений.
                if (schemaVersion > 0 &&
                    schemaVersion < CurrentSchemaVersion)
                {
                    CreatePreMigrationBackup(schemaVersion);
                }

                // Новая база сначала получает исходную схему v1.
                if (schemaVersion == 0)
                {
                    CreateSchemaV1(connection);
                    schemaVersion = 1;
                }

                // Последовательно выполняем недостающие миграции.
                while (schemaVersion < CurrentSchemaVersion)
                {
                    switch (schemaVersion)
                    {
                        case 1:
                            MigrateSchemaV1ToV2(connection);
                            schemaVersion = 2;
                            break;

                        case 2:
                            MigrateSchemaV2ToV3(connection);
                            schemaVersion = 3;
                            break;

                        case 3:
                            MigrateSchemaV3ToV4(connection);
                            schemaVersion = 4;
                            break;

                        case 4:
                            MigrateSchemaV4ToV5(connection);
                            schemaVersion = 5;
                            break;

                        case 5:
                            MigrateSchemaV5ToV6(connection);
                            schemaVersion = 6;
                            break;

                        case 6:
                            MigrateSchemaV6ToV7(connection);
                            schemaVersion = 7;
                            break;

                        case 7:
                            MigrateSchemaV7ToV8(connection);
                            schemaVersion = 8;
                            break;

                        default:
                            throw new NotSupportedException(
                                $"Для обновления схемы с версии " +
                                $"{schemaVersion} миграция не реализована.");
                    }
                }

                _isInitialized = true;
            }
        }


        // ------------------------------------------------------------
        // ОТКРЫТИЕ ПОДКЛЮЧЕНИЯ
        // ------------------------------------------------------------

        /// <summary>
        /// Открывает новое подключение к уже инициализированной базе.
        ///
        /// Вызывающий код обязан закрыть подключение
        /// через using или Dispose.
        /// </summary>
        public SqliteConnection OpenConnection()
        {
            if (!_isInitialized)
            {
                throw new InvalidOperationException(
                    "Сначала необходимо вызвать Initialize().");
            }

            return OpenTrackedConnectionCore();
        }


        private SqliteConnection OpenTrackedConnectionCore()
        {
            lock (_accessState.SyncRoot)
            {
                while (_accessState.ExclusiveAccessRequested ||
                       _accessState.ExclusiveAccessHeld)
                {
                    Monitor.Wait(_accessState.SyncRoot);
                }

                _accessState.ActiveConnections++;
            }

            try
            {
                SqliteConnection connection =
                    OpenConnectionCore();

                var lease =
                    new ConnectionAccessLease(this);

                connection.StateChange += (_, args) =>
                {
                    if (args.CurrentState == ConnectionState.Closed)
                        lease.Dispose();
                };

                return connection;
            }
            catch
            {
                ReleaseActiveConnection();
                throw;
            }
        }


        /// <summary>
        /// Запрещает открытие новых подключений и ждёт закрытия
        /// всех существующих. Используется только при атомарной
        /// замене файла рабочей базы.
        /// </summary>
        internal IDisposable AcquireExclusiveAccess()
        {
            _accessState.ExclusiveMutex.Wait();

            try
            {
                lock (_accessState.SyncRoot)
                {
                    _accessState.ExclusiveAccessRequested = true;

                    while (_accessState.ActiveConnections > 0)
                    {
                        Monitor.Wait(_accessState.SyncRoot);
                    }

                    _accessState.ExclusiveAccessHeld = true;
                }

                return new ExclusiveAccessLease(this);
            }
            catch
            {
                lock (_accessState.SyncRoot)
                {
                    _accessState.ExclusiveAccessRequested = false;
                    _accessState.ExclusiveAccessHeld = false;
                    Monitor.PulseAll(_accessState.SyncRoot);
                }

                _accessState.ExclusiveMutex.Release();
                throw;
            }
        }


        /// <summary>
        /// Завершает WAL-журнал перед заменой основного файла.
        /// Вызывается только при удержании AcquireExclusiveAccess().
        /// </summary>
        internal void CheckpointWal()
        {
            using SqliteConnection connection =
                OpenConnectionCore();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                "PRAGMA wal_checkpoint(TRUNCATE);";

            using SqliteDataReader reader =
                command.ExecuteReader();

            if (!reader.Read())
            {
                throw new InvalidOperationException(
                    "SQLite не вернула результат контрольной точки WAL.");
            }

            long busy = reader.GetInt64(0);

            if (busy != 0)
            {
                throw new IOException(
                    "Не удалось безопасно завершить WAL-журнал SQLite. " +
                    "Замена рабочей базы отменена.");
            }
        }


        /// <summary>
        /// Создаёт согласованную SQLite-копию текущей базы.
        /// Операция не меняет исходную базу.
        /// </summary>
        internal void BackupTo(string destinationPath)
        {
            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                throw new ArgumentException(
                    "Путь резервной копии не может быть пустым.",
                    nameof(destinationPath));
            }

            string normalizedDestination =
                Path.GetFullPath(destinationPath);

            if (string.Equals(
                normalizedDestination,
                DatabasePath,
                StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "Резервная копия не может совпадать с рабочей базой.",
                    nameof(destinationPath));
            }

            string? directory =
                Path.GetDirectoryName(normalizedDestination);

            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new InvalidOperationException(
                    "Не удалось определить папку резервной копии.");
            }

            Directory.CreateDirectory(directory);

            if (File.Exists(normalizedDestination))
            {
                throw new IOException(
                    "Файл резервной копии уже существует.");
            }

            var destinationBuilder =
                new SqliteConnectionStringBuilder
                {
                    DataSource = normalizedDestination,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false
                };

            using SqliteConnection source =
                OpenConnectionCore();

            using SqliteConnection destination =
                new SqliteConnection(
                    destinationBuilder.ToString());

            destination.Open();

            source.BackupDatabase(destination);
        }


        private void CreatePreMigrationBackup(int currentSchemaVersion)
        {
            Directory.CreateDirectory(_migrationBackupDirectory);

            string fileName =
                "playerr-before-schema-v" +
                currentSchemaVersion.ToString() +
                "-migration-" +
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff") +
                "-" +
                Guid.NewGuid().ToString("N") +
                ".sqlite3";

            string backupPath =
                Path.Combine(
                    _migrationBackupDirectory,
                    fileName);

            // BackupTo использует SQLite Backup API: копируется согласованное
            // состояние базы, включая незаписанные страницы WAL.
            // Рабочая БД открыта только как источник этой операции.
            BackupTo(backupPath);
        }


        private void ReleaseActiveConnection()
        {
            lock (_accessState.SyncRoot)
            {
                if (_accessState.ActiveConnections > 0)
                    _accessState.ActiveConnections--;

                Monitor.PulseAll(_accessState.SyncRoot);
            }
        }


        private void ReleaseExclusiveAccess()
        {
            lock (_accessState.SyncRoot)
            {
                _accessState.ExclusiveAccessHeld = false;
                _accessState.ExclusiveAccessRequested = false;

                Monitor.PulseAll(_accessState.SyncRoot);
            }

            _accessState.ExclusiveMutex.Release();
        }


        private sealed class ConnectionAccessLease : IDisposable
        {
            private LibraryDatabase? _owner;

            public ConnectionAccessLease(LibraryDatabase owner)
            {
                _owner = owner;
            }

            public void Dispose()
            {
                LibraryDatabase? owner =
                    Interlocked.Exchange(ref _owner, null);

                owner?.ReleaseActiveConnection();
            }
        }


        private sealed class ExclusiveAccessLease : IDisposable
        {
            private LibraryDatabase? _owner;

            public ExclusiveAccessLease(LibraryDatabase owner)
            {
                _owner = owner;
            }

            public void Dispose()
            {
                LibraryDatabase? owner =
                    Interlocked.Exchange(ref _owner, null);

                owner?.ReleaseExclusiveAccess();
            }
        }


        private SqliteConnection OpenConnectionCore()
        {
            var connection =
                new SqliteConnection(_connectionString);

            try
            {
                connection.Open();

                ExecuteNonQuery(
                    connection,
                    "PRAGMA foreign_keys = ON;");

                ExecuteNonQuery(
                    connection,
                    "PRAGMA busy_timeout = 5000;");

                ExecuteNonQuery(
                    connection,
                    "PRAGMA synchronous = NORMAL;");

                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }


        // ------------------------------------------------------------
        // СОЗДАНИЕ ПЕРВОЙ ВЕРСИИ СХЕМЫ
        // ------------------------------------------------------------

        /// <summary>
        /// Создаёт исходную схему.
        ///
        /// После этого новая база проходит те же миграции,
        /// что и существующая база предыдущей версии.
        /// </summary>
        private static void CreateSchemaV1(
            SqliteConnection connection)
        {
            using SqliteTransaction transaction =
                connection.BeginTransaction();

            using SqliteCommand command =
                connection.CreateCommand();

            command.Transaction = transaction;
            command.CommandText = SchemaV1Sql;

            command.ExecuteNonQuery();

            using SqliteCommand versionCommand =
                connection.CreateCommand();

            versionCommand.Transaction = transaction;
            versionCommand.CommandText =
                "PRAGMA user_version = 1;";

            versionCommand.ExecuteNonQuery();

            transaction.Commit();
        }


        // ------------------------------------------------------------
        // МИГРАЦИЯ СХЕМЫ V1 -> V2
        // ------------------------------------------------------------

        /// <summary>
        /// Добавляет нормализованные имена исполнителей
        /// и таблицу подтверждённых псевдонимов.
        ///
        /// Вся миграция выполняется одной транзакцией.
        /// При ошибке изменения схемы и данных откатываются.
        /// </summary>
        private static void MigrateSchemaV1ToV2(
            SqliteConnection connection)
        {
            using SqliteTransaction transaction =
                connection.BeginTransaction();

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.Transaction = transaction;

                command.CommandText =
                    """
                    ALTER TABLE Artists
                    ADD COLUMN NormalizedName TEXT NOT NULL DEFAULT '';
                    """;

                command.ExecuteNonQuery();
            }

            var existingArtists =
                new List<(string ArtistId, string Name)>();

            using (SqliteCommand selectCommand =
                connection.CreateCommand())
            {
                selectCommand.Transaction = transaction;

                selectCommand.CommandText =
                    """
                    SELECT ArtistId, Name
                    FROM Artists;
                    """;

                using SqliteDataReader reader =
                    selectCommand.ExecuteReader();

                while (reader.Read())
                {
                    existingArtists.Add(
                        (
                            reader.GetString(0),
                            reader.GetString(1)
                        ));
                }
            }

            using (SqliteCommand updateCommand =
                connection.CreateCommand())
            {
                updateCommand.Transaction = transaction;

                updateCommand.CommandText =
                    """
                    UPDATE Artists
                    SET NormalizedName = $NormalizedName
                    WHERE ArtistId = $ArtistId;
                    """;

                updateCommand.Parameters.Add(
                    "$NormalizedName",
                    SqliteType.Text);

                updateCommand.Parameters.Add(
                    "$ArtistId",
                    SqliteType.Text);

                updateCommand.Prepare();

                foreach (var artist in existingArtists)
                {
                    updateCommand.Parameters[
                        "$NormalizedName"].Value =
                        ArtistNameNormalizer.Normalize(
                            artist.Name);

                    updateCommand.Parameters[
                        "$ArtistId"].Value =
                        artist.ArtistId;

                    updateCommand.ExecuteNonQuery();
                }
            }

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.Transaction = transaction;

                command.CommandText =
                    """
                    CREATE TABLE ArtistAliases
                    (
                        ArtistAliasId TEXT NOT NULL PRIMARY KEY,

                        ArtistId TEXT NOT NULL,

                        Name TEXT NOT NULL,

                        NormalizedName TEXT NOT NULL,

                        AddedUtc TEXT NOT NULL,

                        FOREIGN KEY (ArtistId)
                            REFERENCES Artists (ArtistId)
                            ON DELETE CASCADE,

                        UNIQUE (ArtistId, NormalizedName)
                    );


                    CREATE INDEX IX_Artists_NormalizedName
                        ON Artists
                        (
                            NormalizedName COLLATE NOCASE
                        );


                    CREATE INDEX IX_ArtistAliases_NormalizedName
                        ON ArtistAliases
                        (
                            NormalizedName COLLATE NOCASE,
                            ArtistId
                        );
                    """;

                command.ExecuteNonQuery();
            }

            using (SqliteCommand versionCommand =
                connection.CreateCommand())
            {
                versionCommand.Transaction = transaction;

                versionCommand.CommandText =
                    "PRAGMA user_version = 2;";

                versionCommand.ExecuteNonQuery();
            }

            transaction.Commit();
        }


        // ------------------------------------------------------------
        // МИГРАЦИЯ СХЕМЫ V2 -> V3
        // ------------------------------------------------------------

        /// <summary>
        /// Добавляет SHA-256 полного содержимого физического файла
        /// в таблицу Tracks.
        ///
        /// Хеш необязательный: старые записи получают NULL.
        ///
        /// Существующие TrackId, метаданные и связи не изменяются.
        /// </summary>
        private static void MigrateSchemaV2ToV3(
            SqliteConnection connection)
        {
            using SqliteTransaction transaction =
                connection.BeginTransaction();

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.Transaction = transaction;

                command.CommandText =
                    """
                    ALTER TABLE Tracks
                    ADD COLUMN ContentHashSha256 TEXT;
                    """;

                command.ExecuteNonQuery();
            }

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.Transaction = transaction;

                command.CommandText =
                    """
                    CREATE INDEX IX_Tracks_ContentHashSha256
                    ON Tracks (ContentHashSha256)
                    WHERE ContentHashSha256 IS NOT NULL
                      AND ContentHashSha256 <> '';
                    """;

                command.ExecuteNonQuery();
            }

            using (SqliteCommand versionCommand =
                connection.CreateCommand())
            {
                versionCommand.Transaction = transaction;

                versionCommand.CommandText =
                    "PRAGMA user_version = 3;";

                versionCommand.ExecuteNonQuery();
            }

            transaction.Commit();
        }


        // ------------------------------------------------------------
        // МИГРАЦИЯ СХЕМЫ V3 -> V4
        // ------------------------------------------------------------

        /// <summary>
        /// Добавляет в Tracks поле AlbumArtistNamesJson.
        ///
        /// Оно хранит исходный список исполнителей альбома,
        /// прочитанный из тегов конкретного физического файла.
        ///
        /// Старые записи получают пустой JSON-массив [].
        ///
        /// TrackId, существующие метаданные, хеши и связи
        /// не изменяются.
        /// </summary>
        private static void MigrateSchemaV3ToV4(
            SqliteConnection connection)
        {
            using SqliteTransaction transaction =
                connection.BeginTransaction();

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.Transaction = transaction;

                command.CommandText =
                    """
                    ALTER TABLE Tracks
                    ADD COLUMN AlbumArtistNamesJson
                        TEXT NOT NULL DEFAULT '[]';
                    """;

                command.ExecuteNonQuery();
            }

            using (SqliteCommand versionCommand =
                connection.CreateCommand())
            {
                versionCommand.Transaction = transaction;

                versionCommand.CommandText =
                    "PRAGMA user_version = 4;";

                versionCommand.ExecuteNonQuery();
            }

            transaction.Commit();
        }


        // ------------------------------------------------------------
        // МИГРАЦИЯ СХЕМЫ V4 -> V5
        // ------------------------------------------------------------

        /// <summary>
        /// Создаёт таблицу пользовательских переопределений
        /// метаданных физических композиций.
        ///
        /// Исходные теги и значения Tracks не изменяются.
        ///
        /// Переопределения привязаны к TrackId
        /// и удаляются автоматически при удалении композиции.
        /// </summary>
        private static void MigrateSchemaV4ToV5(
            SqliteConnection connection)
        {
            using SqliteTransaction transaction =
                connection.BeginTransaction();

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.Transaction = transaction;

                command.CommandText =
                    """
                    CREATE TABLE TrackMetadataOverrides
                    (
                        TrackId TEXT NOT NULL PRIMARY KEY,

                        HasTitleOverride INTEGER NOT NULL DEFAULT 0
                            CHECK (HasTitleOverride IN (0, 1)),

                        TitleOverride TEXT,

                        HasArtistNamesOverride INTEGER NOT NULL DEFAULT 0
                            CHECK (HasArtistNamesOverride IN (0, 1)),

                        ArtistNamesOverrideJson TEXT NOT NULL DEFAULT '[]',

                        HasAlbumTitleOverride INTEGER NOT NULL DEFAULT 0
                            CHECK (HasAlbumTitleOverride IN (0, 1)),

                        AlbumTitleOverride TEXT,

                        HasAlbumArtistNamesOverride INTEGER NOT NULL DEFAULT 0
                            CHECK (HasAlbumArtistNamesOverride IN (0, 1)),

                        AlbumArtistNamesOverrideJson
                            TEXT NOT NULL DEFAULT '[]',

                        AddedUtc TEXT NOT NULL,

                        LastUpdatedUtc TEXT NOT NULL,

                        FOREIGN KEY (TrackId)
                            REFERENCES Tracks (TrackId)
                            ON DELETE CASCADE,

                        CHECK (
                            HasTitleOverride = 0
                            OR TitleOverride IS NOT NULL
                        )
                    );


                    CREATE INDEX IX_TrackMetadataOverrides_LastUpdatedUtc
                        ON TrackMetadataOverrides (LastUpdatedUtc);
                    """;

                command.ExecuteNonQuery();
            }

            using (SqliteCommand versionCommand =
                connection.CreateCommand())
            {
                versionCommand.Transaction = transaction;

                versionCommand.CommandText =
                    "PRAGMA user_version = 5;";

                versionCommand.ExecuteNonQuery();
            }

            transaction.Commit();
        }


        // ------------------------------------------------------------
        // МИГРАЦИЯ СХЕМЫ V5 -> V6
        // ------------------------------------------------------------

        /// <summary>
        /// Добавляет в Albums максимальный числовой префикс
        /// FileOrderNumber среди всех физических файлов альбома.
        ///
        /// Поле nullable, поскольку существующие записи до
        /// перестроения каталога ещё не имеют рассчитанного значения.
        ///
        /// Физические Tracks, AlbumId и связи каталога не изменяются.
        /// </summary>
        private static void MigrateSchemaV5ToV6(
            SqliteConnection connection)
        {
            using SqliteTransaction transaction =
                connection.BeginTransaction();

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.Transaction = transaction;

                command.CommandText =
                    """
                    ALTER TABLE Albums
                    ADD COLUMN MaxPhysicalFileOrderNumber
                        INTEGER
                        CHECK (
                            MaxPhysicalFileOrderNumber IS NULL
                            OR MaxPhysicalFileOrderNumber >= 0
                        );
                    """;

                command.ExecuteNonQuery();
            }

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.Transaction = transaction;

                command.CommandText =
                    """
                    CREATE INDEX IX_Albums_MaxPhysicalFileOrderNumber
                    ON Albums
                    (
                        MaxPhysicalFileOrderNumber DESC,
                        AlbumId ASC
                    );
                    """;

                command.ExecuteNonQuery();
            }

            using (SqliteCommand versionCommand =
                connection.CreateCommand())
            {
                versionCommand.Transaction = transaction;

                versionCommand.CommandText =
                    "PRAGMA user_version = 6;";

                versionCommand.ExecuteNonQuery();
            }

            transaction.Commit();
        }


        // ------------------------------------------------------------
        // МИГРАЦИЯ СХЕМЫ V6 -> V7
        // ------------------------------------------------------------

        /// <summary>
        /// Создаёт таблицу служебных параметров библиотеки.
        ///
        /// AlbumCatalogVersion хранит версию правил,
        /// по которым был последний раз построен и сохранён
        /// каталог альбомов.
        ///
        /// Начальное значение 0 означает, что каталог
        /// ещё не пересобирался по новой версии правил.
        ///
        /// Таблица не содержит музыкальных записей
        /// и не изменяет существующие TrackId, AlbumId
        /// или связи каталога.
        /// </summary>
        private static void MigrateSchemaV6ToV7(
            SqliteConnection connection)
        {
            using SqliteTransaction transaction =
                connection.BeginTransaction();

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.Transaction = transaction;

                command.CommandText =
                    """
                    CREATE TABLE LibraryMetadata
                    (
                        MetadataKey TEXT NOT NULL PRIMARY KEY,

                        MetadataValue TEXT NOT NULL
                    );


                    INSERT INTO LibraryMetadata
                    (
                        MetadataKey,
                        MetadataValue
                    )
                    VALUES
                    (
                        'AlbumCatalogVersion',
                        '0'
                    );
                    """;

                command.ExecuteNonQuery();
            }

            using (SqliteCommand versionCommand =
                connection.CreateCommand())
            {
                versionCommand.Transaction = transaction;

                versionCommand.CommandText =
                    "PRAGMA user_version = 7;";

                versionCommand.ExecuteNonQuery();
            }

            transaction.Commit();
        }


        // ------------------------------------------------------------
        // МИГРАЦИЯ СХЕМЫ V7 -> V8
        // ------------------------------------------------------------

        /// <summary>
        /// Добавляет устойчивую идентичность физического файла.
        ///
        /// Значение не зависит от имени, пути и FileOrderNumber,
        /// поэтому TrackId можно сохранить при переименовании
        /// и перенумерации файла.
        /// </summary>
        private static void MigrateSchemaV7ToV8(
            SqliteConnection connection)
        {
            using SqliteTransaction transaction =
                connection.BeginTransaction();

            using (SqliteCommand command =
                connection.CreateCommand())
            {
                command.Transaction = transaction;

                command.CommandText =
                    """
                    ALTER TABLE Tracks
                    ADD COLUMN PhysicalFileIdentity TEXT;
                    """;

                command.ExecuteNonQuery();
            }

            using (SqliteCommand versionCommand =
                connection.CreateCommand())
            {
                versionCommand.Transaction = transaction;

                versionCommand.CommandText =
                    "PRAGMA user_version = 8;";

                versionCommand.ExecuteNonQuery();
            }

            transaction.Commit();
        }


        // ------------------------------------------------------------
        // SQL-СХЕМА V1
        // ------------------------------------------------------------

        private const string SchemaV1Sql =
            """
            CREATE TABLE Artists
            (
                ArtistId TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                SortName TEXT,
                Disambiguation TEXT,
                MusicBrainzArtistId TEXT,
                AddedUtc TEXT NOT NULL,
                LastUpdatedUtc TEXT
            );


            CREATE TABLE Tracks
            (
                TrackId TEXT NOT NULL PRIMARY KEY,

                FilePath TEXT NOT NULL COLLATE NOCASE UNIQUE,
                FileOrderNumber INTEGER,
                FileSizeBytes INTEGER,
                FileLastWriteTimeUtc TEXT,

                IsAvailable INTEGER NOT NULL DEFAULT 1
                    CHECK (IsAvailable IN (0, 1)),

                Title TEXT NOT NULL DEFAULT '',
                AlbumTitle TEXT,

                Year INTEGER,

                GenreNamesJson TEXT NOT NULL DEFAULT '[]',
                ComposerNamesJson TEXT NOT NULL DEFAULT '[]',

                Comment TEXT,

                TagTrackNumber INTEGER,
                TagTrackCount INTEGER,
                DiscNumber INTEGER,
                DiscCount INTEGER,

                DurationTicks INTEGER,
                BitrateKbps INTEGER,
                SampleRateHz INTEGER,
                Channels INTEGER,

                AddedUtc TEXT NOT NULL,
                LastScannedUtc TEXT,
                LastScanError TEXT,

                CHECK (
                    FileOrderNumber IS NULL OR
                    FileOrderNumber >= 0
                ),

                CHECK (
                    FileSizeBytes IS NULL OR
                    FileSizeBytes >= 0
                ),

                CHECK (
                    DurationTicks IS NULL OR
                    DurationTicks >= 0
                )
            );


            CREATE TABLE Albums
            (
                AlbumId TEXT NOT NULL PRIMARY KEY,

                Title TEXT NOT NULL,
                SortTitle TEXT,

                Year INTEGER,
                EditionDescription TEXT,
                ReleaseCountry TEXT,

                RecordLabel TEXT,
                CatalogNumber TEXT,
                Barcode TEXT,

                IsCompilation INTEGER NOT NULL DEFAULT 0
                    CHECK (IsCompilation IN (0, 1)),

                MusicBrainzReleaseId TEXT,
                MusicBrainzReleaseGroupId TEXT,

                Comment TEXT,

                AddedUtc TEXT NOT NULL,
                LastUpdatedUtc TEXT
            );


            CREATE TABLE TrackArtists
            (
                TrackArtistId TEXT NOT NULL PRIMARY KEY,

                TrackId TEXT NOT NULL,
                ArtistId TEXT NOT NULL,

                Position INTEGER NOT NULL CHECK (Position >= 1),
                CreditName TEXT,

                FOREIGN KEY (TrackId)
                    REFERENCES Tracks (TrackId)
                    ON DELETE CASCADE,

                FOREIGN KEY (ArtistId)
                    REFERENCES Artists (ArtistId)
                    ON DELETE RESTRICT,

                UNIQUE (TrackId, Position)
            );


            CREATE TABLE AlbumArtists
            (
                AlbumArtistId TEXT NOT NULL PRIMARY KEY,

                AlbumId TEXT NOT NULL,
                ArtistId TEXT NOT NULL,

                Position INTEGER NOT NULL CHECK (Position >= 1),
                CreditName TEXT,

                FOREIGN KEY (AlbumId)
                    REFERENCES Albums (AlbumId)
                    ON DELETE CASCADE,

                FOREIGN KEY (ArtistId)
                    REFERENCES Artists (ArtistId)
                    ON DELETE RESTRICT,

                UNIQUE (AlbumId, Position)
            );


            CREATE TABLE AlbumTracks
            (
                AlbumTrackId TEXT NOT NULL PRIMARY KEY,

                AlbumId TEXT NOT NULL,
                TrackId TEXT NOT NULL,

                Position INTEGER NOT NULL CHECK (Position >= 1),

                DiscNumber INTEGER,
                TrackNumber INTEGER,

                AddedUtc TEXT NOT NULL,

                FOREIGN KEY (AlbumId)
                    REFERENCES Albums (AlbumId)
                    ON DELETE CASCADE,

                FOREIGN KEY (TrackId)
                    REFERENCES Tracks (TrackId)
                    ON DELETE CASCADE,

                UNIQUE (AlbumId, Position)
            );


            CREATE TABLE Lyrics
            (
                LyricsId TEXT NOT NULL PRIMARY KEY,

                TrackId TEXT NOT NULL,

                Text TEXT NOT NULL DEFAULT '',

                Format INTEGER NOT NULL DEFAULT 0
                    CHECK (Format BETWEEN 0 AND 4),

                LanguageCode TEXT,

                IsPrimary INTEGER NOT NULL DEFAULT 0
                    CHECK (IsPrimary IN (0, 1)),

                IsInstrumental INTEGER NOT NULL DEFAULT 0
                    CHECK (IsInstrumental IN (0, 1)),

                Source INTEGER NOT NULL DEFAULT 0
                    CHECK (Source BETWEEN 0 AND 4),

                SourceReference TEXT,

                AddedUtc TEXT NOT NULL,
                LastUpdatedUtc TEXT,

                FOREIGN KEY (TrackId)
                    REFERENCES Tracks (TrackId)
                    ON DELETE CASCADE
            );


            CREATE TABLE AlbumArtwork
            (
                ArtworkId TEXT NOT NULL PRIMARY KEY,

                AlbumId TEXT NOT NULL,
                SourceTrackId TEXT,

                ArtworkType INTEGER NOT NULL DEFAULT 0
                    CHECK (ArtworkType BETWEEN 0 AND 5),

                MimeType TEXT,

                PixelWidth INTEGER,
                PixelHeight INTEGER,

                ContentHashSha256 TEXT,
                OriginalFileName TEXT,

                CacheFilePath TEXT NOT NULL DEFAULT '',
                ThumbnailFilePath TEXT,

                IsAvailable INTEGER NOT NULL DEFAULT 1
                    CHECK (IsAvailable IN (0, 1)),

                Source INTEGER NOT NULL DEFAULT 0
                    CHECK (Source BETWEEN 0 AND 5),

                SourceReference TEXT,

                IsPrimary INTEGER NOT NULL DEFAULT 0
                    CHECK (IsPrimary IN (0, 1)),

                AddedUtc TEXT NOT NULL,
                LastVerifiedUtc TEXT,

                FOREIGN KEY (AlbumId)
                    REFERENCES Albums (AlbumId)
                    ON DELETE CASCADE,

                FOREIGN KEY (SourceTrackId)
                    REFERENCES Tracks (TrackId)
                    ON DELETE SET NULL,

                CHECK (
                    PixelWidth IS NULL OR PixelWidth > 0
                ),

                CHECK (
                    PixelHeight IS NULL OR PixelHeight > 0
                )
            );


            CREATE INDEX IX_Tracks_FileOrder
                ON Tracks
                (
                    FileOrderNumber DESC,
                    FilePath COLLATE NOCASE ASC,
                    TrackId ASC
                );


            CREATE INDEX IX_Tracks_Title
                ON Tracks (Title COLLATE NOCASE);


            CREATE INDEX IX_TrackArtists_Track
                ON TrackArtists (TrackId, Position);


            CREATE INDEX IX_TrackArtists_Artist
                ON TrackArtists (ArtistId, TrackId);


            CREATE INDEX IX_Albums_Title
                ON Albums (Title COLLATE NOCASE);


            CREATE INDEX IX_AlbumArtists_Album
                ON AlbumArtists (AlbumId, Position);


            CREATE INDEX IX_AlbumArtists_Artist
                ON AlbumArtists (ArtistId, AlbumId);


            CREATE INDEX IX_AlbumTracks_Album
                ON AlbumTracks (AlbumId, Position);


            CREATE INDEX IX_AlbumTracks_Track
                ON AlbumTracks (TrackId, AlbumId);


            CREATE INDEX IX_Lyrics_Track
                ON Lyrics (TrackId);


            CREATE UNIQUE INDEX IX_Lyrics_OnePrimaryPerTrack
                ON Lyrics (TrackId)
                WHERE IsPrimary = 1;


            CREATE INDEX IX_AlbumArtwork_Album
                ON AlbumArtwork (AlbumId, ArtworkType);


            CREATE INDEX IX_AlbumArtwork_ContentHash
                ON AlbumArtwork (ContentHashSha256);


            CREATE UNIQUE INDEX IX_AlbumArtwork_OnePrimaryFrontCover
                ON AlbumArtwork (AlbumId)
                WHERE IsPrimary = 1 AND ArtworkType = 1;
            """;


        // ------------------------------------------------------------
        // ВСПОМОГАТЕЛЬНЫЕ SQL-МЕТОДЫ
        // ------------------------------------------------------------

        private static object? ExecuteScalar(
            SqliteConnection connection,
            string sql)
        {
            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText = sql;

            return command.ExecuteScalar();
        }


        private static void ExecuteNonQuery(
            SqliteConnection connection,
            string sql)
        {
            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText = sql;

            command.ExecuteNonQuery();
        }
    }
}
