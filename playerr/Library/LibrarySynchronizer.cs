using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Содержит прогресс полной синхронизации музыкальной папки.
    /// </summary>
    public sealed class LibrarySynchronizationProgress
    {
        public string Stage { get; }

        public int CompletedFiles { get; }

        public int TotalFiles { get; }

        public string? CurrentFilePath { get; }

        public double Percentage =>
            TotalFiles <= 0
                ? 0
                : Math.Clamp(
                    CompletedFiles * 100.0 / TotalFiles,
                    0.0,
                    100.0);

        internal LibrarySynchronizationProgress(
            string stage,
            int completedFiles = 0,
            int totalFiles = 0,
            string? currentFilePath = null)
        {
            Stage = stage;
            CompletedFiles = completedFiles;
            TotalFiles = totalFiles;
            CurrentFilePath = currentFilePath;
        }
    }


    /// <summary>
    /// Итог полной синхронизации рабочей SQLite-библиотеки.
    /// </summary>
    public sealed class LibrarySynchronizationResult
    {
        public bool Succeeded { get; }

        public bool WasCancelled { get; }

        public string? ErrorMessage { get; }

        public int AddedTrackCount { get; }

        public int UpdatedTrackCount { get; }

        public int RemovedTrackCount { get; }

        public int UnchangedTrackCount { get; }

        public string? BackupPath { get; }

        public DateTimeOffset CompletedUtc { get; }

        public bool HasChanges =>
            AddedTrackCount > 0 ||
            UpdatedTrackCount > 0 ||
            RemovedTrackCount > 0;

        internal LibrarySynchronizationResult(
            bool succeeded,
            bool wasCancelled,
            string? errorMessage,
            int addedTrackCount,
            int updatedTrackCount,
            int removedTrackCount,
            int unchangedTrackCount,
            string? backupPath)
        {
            Succeeded = succeeded;
            WasCancelled = wasCancelled;
            ErrorMessage = errorMessage;
            AddedTrackCount = addedTrackCount;
            UpdatedTrackCount = updatedTrackCount;
            RemovedTrackCount = removedTrackCount;
            UnchangedTrackCount = unchangedTrackCount;
            BackupPath = backupPath;
            CompletedUtc = DateTimeOffset.UtcNow;
        }

        internal static LibrarySynchronizationResult Success(
            int added,
            int updated,
            int removed,
            int unchanged,
            string backupPath)
        {
            return new LibrarySynchronizationResult(
                true,
                false,
                null,
                added,
                updated,
                removed,
                unchanged,
                backupPath);
        }

        internal static LibrarySynchronizationResult Failure(
            string message)
        {
            return new LibrarySynchronizationResult(
                false,
                false,
                message,
                0,
                0,
                0,
                0,
                null);
        }

        internal static LibrarySynchronizationResult Cancelled()
        {
            return new LibrarySynchronizationResult(
                false,
                true,
                null,
                0,
                0,
                0,
                0,
                null);
        }
    }


    /// <summary>
    /// Выполняет полную безопасную синхронизацию исходной музыкальной папки
    /// с SQLite.
    ///
    /// Все изменения сначала выполняются в отдельной копии базы.
    /// Рабочий файл заменяется только после успешного сканирования,
    /// импорта, перестроения каталога и проверки целостности.
    /// При любой ошибке временная копия удаляется, а рабочая база остаётся
    /// в прежнем состоянии.
    /// </summary>
    public sealed class LibrarySynchronizer
    {
        private const int DeleteChunkSize = 400;

        private readonly LibraryDatabase _database;
        private readonly string? _backupDirectory;
        private readonly SemaphoreSlim _synchronizationGate = new(1, 1);

        public LibrarySynchronizer(
            LibraryDatabase database,
            string? backupDirectory = null)
        {
            _database = database ??
                throw new ArgumentNullException(nameof(database));

            _backupDirectory =
                string.IsNullOrWhiteSpace(backupDirectory)
                    ? null
                    : Path.GetFullPath(backupDirectory);
        }


        // ------------------------------------------------------------
        // ПУБЛИЧНЫЙ ЗАПУСК
        // ------------------------------------------------------------

        public async Task<LibrarySynchronizationResult> SynchronizeAsync(
            string rootDirectory,
            bool recursive = true,
            CancellationToken cancellationToken = default,
            IProgress<LibrarySynchronizationProgress>? progress = null)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                return LibrarySynchronizationResult.Failure(
                    "Путь к музыкальной папке не задан.");
            }

            try
            {
                await _synchronizationGate
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return LibrarySynchronizationResult.Cancelled();
            }

            try
            {
                // Сканирование, чтение тегов, импорт и перестроение каталога
                // не должны блокировать интерфейс WPF.
                return await Task.Run(
                    () => SynchronizeCoreAsync(
                        rootDirectory,
                        recursive,
                        cancellationToken,
                        progress),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return LibrarySynchronizationResult.Cancelled();
            }
            catch (Exception exception)
            {
                return LibrarySynchronizationResult.Failure(
                    exception.Message);
            }
            finally
            {
                _synchronizationGate.Release();
            }
        }


        // ------------------------------------------------------------
        // ПОЛНЫЙ ЦИКЛ СИНХРОНИЗАЦИИ
        // ------------------------------------------------------------

        private async Task<LibrarySynchronizationResult> SynchronizeCoreAsync(
            string rootDirectory,
            bool recursive,
            CancellationToken cancellationToken,
            IProgress<LibrarySynchronizationProgress>? progress)
        {
            _database.Initialize();

            string stagingPath =
                CreateStagingDatabasePath();

            LibraryDatabase? stagingDatabase = null;
            SqliteConnection? sourceVersionConnection = null;
            long sourceDataVersion = 0;
            string? backupPath = null;
            bool committed = false;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Сохраняем PRAGMA data_version на том же подключении.
                // Перед заменой проверим, не успела ли другая операция
                // изменить рабочую SQLite во время длительного сканирования.
                sourceVersionConnection =
                    _database.OpenConnection();

                sourceDataVersion =
                    ReadDataVersion(sourceVersionConnection);

                Report(
                    progress,
                    "Подготовка временной копии базы");

                // Все дальнейшие изменения выполняются только в staging DB.
                _database.BackupTo(stagingPath);

                stagingDatabase =
                    new LibraryDatabase(stagingPath);

                stagingDatabase.Initialize();

                cancellationToken.ThrowIfCancellationRequested();

                // ----------------------------------------------------
                // 1. ПОЛНОЕ СКАНИРОВАНИЕ
                // ----------------------------------------------------

                Report(
                    progress,
                    "Проверка музыкальных файлов");

                var scanner =
                    new LibraryScanner(stagingDatabase);

                var scanProgress =
                    new Progress<LibraryScanProgress>(value =>
                    {
                        progress?.Report(
                            new LibrarySynchronizationProgress(
                                "Проверка музыкальных файлов",
                                value.CompletedFiles,
                                value.TotalFiles,
                                value.CurrentFilePath));
                    });

                LibraryScanResult scanResult =
                    await scanner.ScanAsync(
                        rootDirectory,
                        recursive,
                        cancellationToken,
                        scanProgress).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                if (!scanResult.IsComplete)
                {
                    throw new InvalidOperationException(
                        BuildScanFailureMessage(scanResult));
                }

                // ----------------------------------------------------
                // 2. СРАВНЕНИЕ СО СТАРОЙ БАЗОЙ
                // ----------------------------------------------------

                Report(
                    progress,
                    "Сравнение с текущей библиотекой");

                IReadOnlyList<TrackRecord> existingTracks =
                    new TrackRepository(stagingDatabase)
                        .GetTracksOrdered(includeCopies: true);

                var existingById =
                    existingTracks.ToDictionary(
                        track => track.TrackId);

                HashSet<Guid> scannedTrackIds =
                    scanResult.Tracks
                        .Select(track => track.Track.TrackId)
                        .ToHashSet();

                if (existingTracks.Count > 0 &&
                    scanResult.ScannedCount == 0)
                {
                    throw new InvalidOperationException(
                        "Полная проверка не обнаружила ни одного " +
                        "музыкального файла, хотя в базе есть композиции. " +
                        "Чтобы случайная пустая или неверно выбранная папка " +
                        "не очистила медиатеку, синхронизация отменена.");
                }

                Guid[] staleTrackIds =
                    existingTracks
                        .Where(track =>
                            !scannedTrackIds.Contains(track.TrackId))
                        .Select(track => track.TrackId)
                        .ToArray();

                int addedTrackCount =
                    scanResult.Tracks.Count(track => track.IsNew);

                // Сохраняем исходные связи исполнителей отдельно:
                // импортёр может восстановить или исправить ArtistId,
                // даже если отображаемые имена не изменились.
                Dictionary<Guid, string> originalArtistLinkSignatures =
                    ReadTrackArtistSignatures(stagingDatabase);

                int updatedTrackCount = 0;
                int unchangedTrackCount = 0;

                cancellationToken.ThrowIfCancellationRequested();

                // ----------------------------------------------------
                // 3. УДАЛЕНИЕ УСТАРЕВШИХ ЗАПИСЕЙ ВО ВРЕМЕННОЙ БАЗЕ
                // ----------------------------------------------------

                Report(
                    progress,
                    "Подготовка удалённых и перемещённых композиций");

                DeleteTracks(
                    stagingDatabase,
                    staleTrackIds,
                    cancellationToken);

                // Удаление выполняется до импорта новых файлов.
                // Поэтому новый физический файл может занять путь удалённой
                // композиции, не наследуя её TrackId и связи.

                // ----------------------------------------------------
                // 4. ИМПОРТ НОВЫХ И ИЗМЕНЁННЫХ ФАЙЛОВ
                // ----------------------------------------------------

                cancellationToken.ThrowIfCancellationRequested();

                Report(
                    progress,
                    "Обновление метаданных и связей");

                LibraryImportResult importResult =
                    new LibraryImporter(stagingDatabase)
                        .Import(
                            scanResult,
                            cancellationToken);

                if (importResult.ImportedTrackCount !=
                    scanResult.ScannedCount)
                {
                    throw new InvalidOperationException(
                        "Импортёр обработал не все найденные файлы. " +
                        "Сохранение всей синхронизации отменено.");
                }

                if (importResult.HasIssues)
                {
                    throw new InvalidOperationException(
                        BuildImportFailureMessage(importResult));
                }

                // Сравниваем с фактически сохранёнными после применения
                // пользовательских переопределений метаданными, а не с
                // сырыми тегами. Это исключает ложные обновления при каждом
                // запуске для треков с подтверждёнными переопределениями.
                IReadOnlyList<TrackRecord> importedTracks =
                    new TrackRepository(stagingDatabase)
                        .GetTracksOrdered(includeCopies: true);

                var importedById =
                    importedTracks.ToDictionary(
                        track => track.TrackId);

                Dictionary<Guid, string> importedArtistLinkSignatures =
                    ReadTrackArtistSignatures(stagingDatabase);

                var updatedTrackIds =
                    new HashSet<Guid>();

                foreach (LibraryScannedTrack scannedTrack
                    in scanResult.Tracks)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (scannedTrack.IsNew)
                        continue;

                    Guid trackId =
                        scannedTrack.Track.TrackId;

                    if (!existingById.TryGetValue(
                            trackId,
                            out TrackRecord? existingTrack) ||
                        !importedById.TryGetValue(
                            trackId,
                            out TrackRecord? importedTrack))
                    {
                        throw new InvalidOperationException(
                            "После импорта не удалось найти прежнюю " +
                            "или обновлённую запись TrackId " +
                            trackId.ToString("D") +
                            ". Синхронизация отменена.");
                    }

                    if (HasTrackChanged(
                        existingTrack,
                        importedTrack))
                    {
                        updatedTrackIds.Add(trackId);
                    }

                    originalArtistLinkSignatures.TryGetValue(
                        trackId,
                        out string? originalLinks);

                    importedArtistLinkSignatures.TryGetValue(
                        trackId,
                        out string? importedLinks);

                    if (!string.Equals(
                        originalLinks ?? string.Empty,
                        importedLinks ?? string.Empty,
                        StringComparison.Ordinal))
                    {
                        updatedTrackIds.Add(trackId);
                    }
                }

                updatedTrackCount =
                    updatedTrackIds.Count;

                unchangedTrackCount =
                    scanResult.ScannedCount -
                    addedTrackCount -
                    updatedTrackCount;

                if (unchangedTrackCount < 0)
                {
                    throw new InvalidOperationException(
                        "Результат сравнения музыкальной библиотеки " +
                        "содержит противоречивые количества композиций.");
                }

                cancellationToken.ThrowIfCancellationRequested();

                // ----------------------------------------------------
                // 5. ПЕРЕСТРОЕНИЕ КАТАЛОГА АЛЬБОМОВ
                // ----------------------------------------------------

                Report(
                    progress,
                    "Обновление каталога альбомов");

                var albumBuilder =
                    new LibraryAlbumBuilder(stagingDatabase);

                LibraryAlbumBuildPreview preview =
                    albumBuilder.BuildPreview();

                if (preview.SourceTrackCount > 0 &&
                    preview.CandidateAlbumCount == 0)
                {
                    throw new InvalidOperationException(
                        "Не удалось сформировать ни одного кандидата альбома, " +
                        "хотя в библиотеке есть композиции. " +
                        "Синхронизация отменена.");
                }

                if (preview.BlockedAlbumCount > 0 ||
                    preview.BlockingIssueCount > 0)
                {
                    string details =
                        string.Join(
                            Environment.NewLine,
                            preview.Issues
                                .Where(issue => issue.IsBlocking)
                                .Take(8)
                                .Select(issue =>
                                    issue.Stage + ": " + issue.Message));

                    throw new InvalidOperationException(
                        "Перестроение каталога содержит " +
                        preview.BlockedAlbumCount +
                        " заблокированных альбомов и " +
                        preview.BlockingIssueCount +
                        " блокирующих сообщений." +
                        Environment.NewLine +
                        Environment.NewLine +
                        details);
                }

                AlbumCatalogSaveResult saveResult =
                    new AlbumCatalogRepository(stagingDatabase)
                        .Save(preview);

                if (saveResult.AlbumCount !=
                    preview.CandidateAlbumCount)
                {
                    throw new InvalidOperationException(
                        "Количество сохранённых альбомов не совпадает " +
                        "с количеством подготовленных кандидатов.");
                }

                DeleteStaleAlbums(
                    stagingDatabase,
                    preview.Albums.Select(
                        album => album.Album.AlbumId).ToArray());

                var metadataRepository =
                    new LibraryMetadataRepository(stagingDatabase);

                metadataRepository.SetAlbumCatalogVersion(
                    LibraryMetadataRepository.CurrentAlbumCatalogVersion);

                metadataRepository.SetLastSuccessfulSyncUtc(
                    DateTimeOffset.UtcNow);

                cancellationToken.ThrowIfCancellationRequested();

                // ----------------------------------------------------
                // 6. ПРОВЕРКА ЦЕЛОСТНОСТИ ВРЕМЕННОЙ БАЗЫ
                // ----------------------------------------------------

                Report(
                    progress,
                    "Проверка целостности обновлённой базы");

                ValidateDatabase(stagingDatabase);

                // Закрываем WAL временной базы до переноса основного файла.
                using (stagingDatabase.AcquireExclusiveAccess())
                {
                    stagingDatabase.CheckpointWal();
                    SqliteConnection.ClearAllPools();
                    DeleteSqliteSidecars(stagingPath);
                }

                cancellationToken.ThrowIfCancellationRequested();

                // ----------------------------------------------------
                // 7. РЕЗЕРВНАЯ КОПИЯ И АТОМАРНАЯ ЗАМЕНА
                // ----------------------------------------------------

                Report(
                    progress,
                    "Сохранение обновлённой библиотеки");

                // Финальная проверка будет выполнена под эксклюзивным
                // доступом к рабочей базе непосредственно перед заменой.
                Report(
                    progress,
                    "Подготовка резервной копии и финальная проверка");

                string completedBackupPath =
                    CreateBackupPath();

                backupPath = completedBackupPath;

                // Репозитории используют тот же lock для всех операций записи.
                // Поэтому после проверки data_version никакая запись приложения
                // не сможет вклиниться между проверкой и заменой рабочей базы.
                lock (LibraryWriteCoordinator.GetLock(
                    _database.DatabasePath))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    long currentDataVersion =
                        ReadDataVersion(sourceVersionConnection!);

                    if (currentDataVersion != sourceDataVersion)
                    {
                        throw new InvalidOperationException(
                            "Рабочая музыкальная база изменилась во время " +
                            "синхронизации. Подготовленная копия не будет " +
                            "установлена поверх новых данных. Повторите проверку.");
                    }

                    // Закрываем контрольное подключение до эксклюзивного
                    // доступа. После этого все репозитории ждут завершения
                    // короткой атомарной замены.
                    sourceVersionConnection.Dispose();
                    sourceVersionConnection = null;

                    using (_database.AcquireExclusiveAccess())
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        // Резервная копия создаётся непосредственно перед
                        // заменой, когда все подключения рабочей базы закрыты.
                        _database.BackupTo(completedBackupPath);

                        cancellationToken.ThrowIfCancellationRequested();

                        _database.CheckpointWal();
                        SqliteConnection.ClearAllPools();
                        DeleteSqliteSidecars(_database.DatabasePath);

                        // Проверяем папку ещё раз уже после всех длительных
                        // операций подготовки и непосредственно перед заменой.
                        // На время проверки все подключения к SQLite закрыты.
                        ValidateSourceSnapshotStillCurrent(
                            rootDirectory,
                            recursive,
                            scanResult,
                            cancellationToken);

                        // Отмена до атомарной подмены всё ещё безопасна:
                        // рабочая база пока содержит прежние данные.
                        cancellationToken.ThrowIfCancellationRequested();

                        // staging и рабочая база лежат на одном томе.
                        // File.Replace заменяет файл атомарно; до этого момента
                        // рабочая база не изменялась.
                        File.Replace(
                            stagingPath,
                            _database.DatabasePath,
                            destinationBackupFileName: null,
                            ignoreMetadataErrors: true);

                        committed = true;
                    }
                }

                Report(
                    progress,
                    "Синхронизация завершена",
                    scanResult.ScannedCount,
                    scanResult.ScannedCount);

                return LibrarySynchronizationResult.Success(
                    addedTrackCount,
                    updatedTrackCount,
                    staleTrackIds.Length,
                    unchangedTrackCount,
                    completedBackupPath);
            }
            finally
            {
                sourceVersionConnection?.Dispose();

                if (!committed)
                {
                    SqliteConnection.ClearAllPools();

                    try
                    {
                        DeleteSqliteFiles(stagingPath);
                    }
                    catch
                    {
                        // Ошибка очистки временных файлов не должна
                        // скрывать исходную причину отмены синхронизации.
                    }

                    if (backupPath != null)
                    {
                        try
                        {
                            DeleteSqliteFiles(backupPath);
                        }
                        catch
                        {
                            // Неиспользованная резервная копия удаляется
                            // по возможности. Рабочая БД не затронута.
                        }
                    }
                }
            }
        }


        private static long ReadDataVersion(
            SqliteConnection connection)
        {
            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                "PRAGMA data_version;";

            object? result =
                command.ExecuteScalar();

            if (result == null ||
                result == DBNull.Value)
            {
                throw new InvalidDataException(
                    "SQLite не вернула версию данных рабочей базы.");
            }

            return Convert.ToInt64(
                result,
                CultureInfo.InvariantCulture);
        }


        // ------------------------------------------------------------
        // СОЗДАНИЕ ПУТЕЙ ВРЕМЕННОЙ БАЗЫ И РЕЗЕРВНОЙ КОПИИ
        // ------------------------------------------------------------

        private string CreateStagingDatabasePath()
        {
            string? directory =
                Path.GetDirectoryName(_database.DatabasePath);

            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new InvalidOperationException(
                    "Не удалось определить папку рабочей базы.");
            }

            Directory.CreateDirectory(directory);

            return Path.Combine(
                directory,
                "playerr-sync-" +
                Guid.NewGuid().ToString("N") +
                ".sqlite3");
        }


        private string CreateBackupPath()
        {
            string directory;

            if (!string.IsNullOrWhiteSpace(_backupDirectory))
            {
                directory = _backupDirectory;
            }
            else
            {
                string localAppData =
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData);

                if (string.IsNullOrWhiteSpace(localAppData))
                {
                    throw new InvalidOperationException(
                        "Не удалось определить папку LocalApplicationData " +
                        "для резервной копии базы.");
                }

                directory =
                    Path.Combine(
                        localAppData,
                        "playerr",
                        "Backups");
            }

            Directory.CreateDirectory(directory);

            string timestamp =
                DateTime.UtcNow.ToString(
                    "yyyyMMdd-HHmmss",
                    CultureInfo.InvariantCulture);

            return Path.Combine(
                directory,
                "playerr-library-before-sync-" +
                timestamp +
                "-" +
                Guid.NewGuid().ToString("N").Substring(0, 8) +
                ".sqlite3");
        }


        // ------------------------------------------------------------
        // УДАЛЕНИЕ УСТАРЕВШИХ КОМПОЗИЦИЙ
        // ------------------------------------------------------------

        private static void DeleteTracks(
            LibraryDatabase database,
            IReadOnlyList<Guid> trackIds,
            CancellationToken cancellationToken)
        {
            if (trackIds.Count == 0)
                return;

            database.Initialize();

            using SqliteConnection connection =
                database.OpenConnection();

            using SqliteTransaction transaction =
                connection.BeginTransaction();

            for (int start = 0;
                 start < trackIds.Count;
                 start += DeleteChunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Guid[] chunk =
                    trackIds
                        .Skip(start)
                        .Take(DeleteChunkSize)
                        .ToArray();

                using SqliteCommand command =
                    connection.CreateCommand();

                command.Transaction = transaction;

                var parameterNames =
                    new List<string>(chunk.Length);

                for (int i = 0; i < chunk.Length; i++)
                {
                    string parameterName =
                        "$track" + i.ToString(
                            CultureInfo.InvariantCulture);

                    parameterNames.Add(parameterName);

                    command.Parameters.AddWithValue(
                        parameterName,
                        chunk[i].ToString("D"));
                }

                command.CommandText =
                    "DELETE FROM Tracks WHERE TrackId IN (" +
                    string.Join(", ", parameterNames) +
                    ");";

                int deleted =
                    command.ExecuteNonQuery();

                if (deleted != chunk.Length)
                {
                    throw new InvalidOperationException(
                        "Количество удалённых устаревших композиций " +
                        "не совпадает с подготовленным количеством.");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }


        // ------------------------------------------------------------
        // ПОВТОРНАЯ ПРОВЕРКА ИСХОДНОЙ ПАПКИ
        // ------------------------------------------------------------

        private static void ValidateSourceSnapshotStillCurrent(
            string rootDirectory,
            bool recursive,
            LibraryScanResult scanResult,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            LibraryFileDiscoveryResult finalDiscovery =
                new LibraryFileDiscovery().Discover(
                    rootDirectory,
                    recursive,
                    cancellationToken);

            if (finalDiscovery.Errors.Count > 0)
            {
                string details =
                    string.Join(
                        Environment.NewLine,
                        finalDiscovery.Errors
                            .Take(8)
                            .Select(error =>
                                error.Path + " — " + error.Message));

                throw new InvalidOperationException(
                    "При контрольной проверке обнаружены ошибки доступа " +
                    "к музыкальной папке. Рабочая база не изменена." +
                    Environment.NewLine +
                    Environment.NewLine +
                    details);
            }

            var scannedByPath =
                scanResult.Tracks.ToDictionary(
                    item => Path.GetFullPath(item.Track.FilePath),
                    item => item,
                    StringComparer.OrdinalIgnoreCase);

            if (finalDiscovery.Files.Count != scannedByPath.Count)
            {
                throw new IOException(
                    "Состав музыкальной папки изменился во время синхронизации. " +
                    "Рабочая база не изменена. Повторите проверку.");
            }

            foreach (DiscoveredAudioFile currentFile
                in finalDiscovery.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string currentPath =
                    Path.GetFullPath(currentFile.FilePath);

                if (!scannedByPath.TryGetValue(
                    currentPath,
                    out LibraryScannedTrack? scanned))
                {
                    throw new IOException(
                        "Во время синхронизации появился или переместился файл: " +
                        currentFile.FilePath +
                        ". Рабочая база не изменена.");
                }

                TrackRecord scannedTrack =
                    scanned.Track;

                if (!string.Equals(
                        scannedTrack.PhysicalFileIdentity,
                        currentFile.PhysicalFileIdentity,
                        StringComparison.OrdinalIgnoreCase) ||
                    scannedTrack.FileSizeBytes != currentFile.FileSizeBytes ||
                    scannedTrack.FileLastWriteTimeUtc?.UtcDateTime !=
                        currentFile.FileLastWriteTimeUtc.UtcDateTime)
                {
                    throw new IOException(
                        "Файл изменился после чтения. Рабочая база не изменена:\n" +
                        currentFile.FilePath);
                }
            }
        }


        // ------------------------------------------------------------
        // УДАЛЕНИЕ АЛЬБОМОВ, КОТОРЫЕ БОЛЬШЕ НЕ ПРИСУТСТВУЮТ В ПАПКЕ
        // ------------------------------------------------------------

        private static void DeleteStaleAlbums(
            LibraryDatabase database,
            IReadOnlyCollection<Guid> retainedAlbumIds)
        {
            database.Initialize();

            using SqliteConnection connection =
                database.OpenConnection();

            using SqliteTransaction transaction =
                connection.BeginTransaction();

            using (SqliteCommand createCommand =
                connection.CreateCommand())
            {
                createCommand.Transaction = transaction;
                createCommand.CommandText =
                    """
                    CREATE TEMP TABLE SyncRetainedAlbumIds
                    (
                        AlbumId TEXT NOT NULL PRIMARY KEY
                    );
                    """;

                createCommand.ExecuteNonQuery();
            }

            using (SqliteCommand insertCommand =
                connection.CreateCommand())
            {
                insertCommand.Transaction = transaction;
                insertCommand.CommandText =
                    """
                    INSERT INTO SyncRetainedAlbumIds (AlbumId)
                    VALUES ($AlbumId);
                    """;

                insertCommand.Parameters.Add(
                    "$AlbumId",
                    SqliteType.Text);

                insertCommand.Prepare();

                foreach (Guid albumId in retainedAlbumIds)
                {
                    insertCommand.Parameters["$AlbumId"].Value =
                        albumId.ToString("D");

                    insertCommand.ExecuteNonQuery();
                }
            }

            using (SqliteCommand deleteCommand =
                connection.CreateCommand())
            {
                deleteCommand.Transaction = transaction;
                deleteCommand.CommandText =
                    """
                    DELETE FROM Albums
                    WHERE NOT EXISTS
                    (
                        SELECT 1
                        FROM SyncRetainedAlbumIds Retained
                        WHERE Retained.AlbumId = Albums.AlbumId
                    );
                    """;

                deleteCommand.ExecuteNonQuery();
            }

            using (SqliteCommand dropCommand =
                connection.CreateCommand())
            {
                dropCommand.Transaction = transaction;
                dropCommand.CommandText =
                    "DROP TABLE SyncRetainedAlbumIds;";

                dropCommand.ExecuteNonQuery();
            }

            transaction.Commit();
        }


        // ------------------------------------------------------------
        // СРАВНЕНИЕ МЕТАДАННЫХ ФИЗИЧЕСКОЙ КОМПОЗИЦИИ
        // ------------------------------------------------------------

        private static Dictionary<Guid, string>
            ReadTrackArtistSignatures(
                LibraryDatabase database)
        {
            database.Initialize();

            var linksByTrack =
                new Dictionary<Guid, List<string>>();

            using SqliteConnection connection =
                database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    TrackId,
                    ArtistId,
                    Position,
                    CreditName
                FROM TrackArtists
                ORDER BY
                    TrackId,
                    Position;
                """;

            using SqliteDataReader reader =
                command.ExecuteReader();

            while (reader.Read())
            {
                Guid trackId =
                    Guid.Parse(reader.GetString(0));

                string artistId =
                    reader.GetString(1);

                int position =
                    reader.GetInt32(2);

                string creditName =
                    reader.IsDBNull(3)
                        ? string.Empty
                        : reader.GetString(3);

                if (!linksByTrack.TryGetValue(
                    trackId,
                    out List<string>? signatures))
                {
                    signatures = new List<string>();
                    linksByTrack.Add(trackId, signatures);
                }

                signatures.Add(
                    position.ToString(CultureInfo.InvariantCulture) +
                    "\u001F" +
                    artistId +
                    "\u001F" +
                    creditName);
            }

            return linksByTrack.ToDictionary(
                pair => pair.Key,
                pair => string.Join("\u001E", pair.Value));
        }


        private static bool HasTrackChanged(
            TrackRecord existing,
            TrackRecord scanned)
        {
            return
                !string.Equals(
                    existing.FilePath,
                    scanned.FilePath,
                    StringComparison.OrdinalIgnoreCase) ||
                existing.FileOrderNumber != scanned.FileOrderNumber ||
                existing.FileSizeBytes != scanned.FileSizeBytes ||
                existing.FileLastWriteTimeUtc != scanned.FileLastWriteTimeUtc ||
                !string.Equals(
                    existing.PhysicalFileIdentity,
                    scanned.PhysicalFileIdentity,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(
                    existing.ContentHashSha256,
                    scanned.ContentHashSha256,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(
                    existing.Title,
                    scanned.Title,
                    StringComparison.Ordinal) ||
                !EqualStrings(existing.ArtistNames, scanned.ArtistNames) ||
                !string.Equals(
                    existing.AlbumTitle,
                    scanned.AlbumTitle,
                    StringComparison.Ordinal) ||
                !EqualStrings(
                    existing.AlbumArtistNames,
                    scanned.AlbumArtistNames) ||
                existing.Year != scanned.Year ||
                !EqualStrings(existing.GenreNames, scanned.GenreNames) ||
                !EqualStrings(existing.ComposerNames, scanned.ComposerNames) ||
                !string.Equals(
                    existing.Comment,
                    scanned.Comment,
                    StringComparison.Ordinal) ||
                existing.TagTrackNumber != scanned.TagTrackNumber ||
                existing.TagTrackCount != scanned.TagTrackCount ||
                existing.DiscNumber != scanned.DiscNumber ||
                existing.DiscCount != scanned.DiscCount ||
                existing.Duration != scanned.Duration ||
                existing.BitrateKbps != scanned.BitrateKbps ||
                existing.SampleRateHz != scanned.SampleRateHz ||
                existing.Channels != scanned.Channels;
        }


        private static bool EqualStrings(
            IReadOnlyList<string> left,
            IReadOnlyList<string> right)
        {
            return left.SequenceEqual(
                right,
                StringComparer.OrdinalIgnoreCase);
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА SQLITE
        // ------------------------------------------------------------

        private static void ValidateDatabase(
            LibraryDatabase database)
        {
            database.Initialize();

            using SqliteConnection connection =
                database.OpenConnection();

            using (SqliteCommand quickCheck =
                connection.CreateCommand())
            {
                quickCheck.CommandText =
                    "PRAGMA quick_check;";

                using SqliteDataReader reader =
                    quickCheck.ExecuteReader();

                bool foundResult = false;

                while (reader.Read())
                {
                    foundResult = true;

                    string result =
                        reader.GetString(0);

                    if (!string.Equals(
                        result,
                        "ok",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            "Проверка целостности SQLite завершилась ошибкой: " +
                            result);
                    }
                }

                if (!foundResult)
                {
                    throw new InvalidDataException(
                        "SQLite не вернула результат quick_check.");
                }
            }

            using (SqliteCommand foreignKeyCheck =
                connection.CreateCommand())
            {
                foreignKeyCheck.CommandText =
                    "PRAGMA foreign_key_check;";

                using SqliteDataReader reader =
                    foreignKeyCheck.ExecuteReader();

                if (reader.Read())
                {
                    string tableName =
                        reader.IsDBNull(0)
                            ? "неизвестная таблица"
                            : reader.GetString(0);

                    throw new InvalidDataException(
                        "После синхронизации обнаружено нарушение " +
                        "внешнего ключа в таблице '" +
                        tableName +
                        "'.");
                }
            }
        }


        // ------------------------------------------------------------
        // СООБЩЕНИЯ ОБ ОШИБКАХ
        // ------------------------------------------------------------

        private static string BuildScanFailureMessage(
            LibraryScanResult scanResult)
        {
            string details =
                string.Join(
                    Environment.NewLine,
                    scanResult.Issues
                        .Take(10)
                        .Select(issue =>
                            (string.IsNullOrWhiteSpace(issue.FilePath)
                                ? string.Empty
                                : issue.FilePath + " — ") +
                            issue.Stage +
                            ": " +
                            issue.Message));

            return
                "Полная проверка музыкальной папки завершилась с ошибками. " +
                "Рабочая база не изменена." +
                (string.IsNullOrWhiteSpace(details)
                    ? string.Empty
                    : Environment.NewLine +
                      Environment.NewLine +
                      details);
        }


        private static string BuildImportFailureMessage(
            LibraryImportResult importResult)
        {
            string details =
                string.Join(
                    Environment.NewLine,
                    importResult.Issues
                        .Take(10)
                        .Select(issue =>
                            issue.FilePath +
                            " — " +
                            issue.Stage +
                            ": " +
                            issue.Message));

            return
                "При подготовке связей библиотеки обнаружены ошибки. " +
                "Рабочая база не изменена." +
                (string.IsNullOrWhiteSpace(details)
                    ? string.Empty
                    : Environment.NewLine +
                      Environment.NewLine +
                      details);
        }


        // ------------------------------------------------------------
        // ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ
        // ------------------------------------------------------------

        private static void Report(
            IProgress<LibrarySynchronizationProgress>? progress,
            string stage,
            int completed = 0,
            int total = 0,
            string? currentFilePath = null)
        {
            try
            {
                progress?.Report(
                    new LibrarySynchronizationProgress(
                        stage,
                        completed,
                        total,
                        currentFilePath));
            }
            catch
            {
                // Ошибка визуального обработчика прогресса не должна
                // менять результат или откатывать синхронизацию.
            }
        }


        private static void DeleteSqliteSidecars(string databasePath)
        {
            TryDeleteFile(databasePath + "-wal");
            TryDeleteFile(databasePath + "-shm");
            TryDeleteFile(databasePath + "-journal");
        }


        private static void DeleteSqliteFiles(string databasePath)
        {
            DeleteSqliteSidecars(databasePath);
            TryDeleteFile(databasePath);
        }


        private static void TryDeleteFile(string path)
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
