using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using playerr.Library;

namespace LibrarySyncDiagnostics
{
    /// <summary>
    /// Выполняет полную проверку синхронизации на независимых копиях
    /// настоящей музыкальной папки и SQLite-библиотеки.
    ///
    /// Исходные данные открываются только для чтения. Все изменения,
    /// резервные копии и временные файлы находятся в отдельной папке %TEMP%.
    /// </summary>
    internal static class RealLibraryCopyDiagnostics
    {
        private const string SourceMusicDirectory =
            @"C:\Users\Владос\Music\меня спасает только музыка v2";

        private const long RequiredFreeSpaceMarginBytes =
            256L * 1024L * 1024L;

        private const int ExpectedDatabaseSchemaVersion = 8;
        private const string DiagnosticBuildId =
            "REAL-COPY-MIGRATION-BACKUP-2026-12-22-R1";

        private static readonly HashSet<string> SupportedAudioExtensions =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ".mp3",
                ".flac",
                ".wav",
                ".wave",
                ".m4a",
                ".m4b",
                ".mp4",
                ".aac",
                ".ogg",
                ".oga",
                ".opus",
                ".wma",
                ".aif",
                ".aiff",
                ".ape",
                ".wv",
                ".tta",
                ".dsf",
                ".dff",
                ".mpc"
            };


        public static string Run()
        {
            Window window = CreateProgressWindow(
                out TextBlock statusText,
                out ProgressBar progressBar);

            var frame = new DispatcherFrame();
            bool allowWindowClose = false;
            object progressLock = new();

            ProgressSnapshot latestProgress =
                new(
                    "Подготовка изолированной проверки…",
                    null);

            var timer = new DispatcherTimer(
                DispatcherPriority.Background,
                window.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };

            timer.Tick += (_, _) =>
            {
                ProgressSnapshot snapshot;

                lock (progressLock)
                {
                    snapshot = latestProgress;
                }

                statusText.Text = snapshot.Message;

                if (snapshot.Percentage.HasValue)
                {
                    progressBar.IsIndeterminate = false;
                    progressBar.Value =
                        Math.Clamp(
                            snapshot.Percentage.Value,
                            0.0,
                            100.0);
                }
                else
                {
                    progressBar.IsIndeterminate = true;
                }
            };

            window.Closing += (_, eventArgs) =>
            {
                if (!allowWindowClose)
                    eventArgs.Cancel = true;
            };

            window.Show();
            timer.Start();

            Task<string> operation = Task.Run(
                () => Execute((message, percentage) =>
                {
                    lock (progressLock)
                    {
                        latestProgress =
                            new ProgressSnapshot(
                                message,
                                percentage);
                    }
                }));

            _ = operation.ContinueWith(
                _ => window.Dispatcher.BeginInvoke(
                    new Action(() =>
                    {
                        timer.Stop();
                        allowWindowClose = true;
                        window.Close();
                        frame.Continue = false;
                    })),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            Dispatcher.PushFrame(frame);

            return operation.GetAwaiter().GetResult();
        }


        private static string Execute(
            Action<string, double?> reportProgress)
        {
            string sourceMusicRoot =
                Path.GetFullPath(SourceMusicDirectory);

            string sourceDatabasePath =
                Path.GetFullPath(
                    LibraryDatabase.GetDefaultDatabasePath());

            Ensure(
                Directory.Exists(sourceMusicRoot),
                "Не найдена исходная музыкальная папка:" +
                Environment.NewLine +
                sourceMusicRoot);

            Ensure(
                File.Exists(sourceDatabasePath),
                "Не найдена рабочая SQLite-база:" +
                Environment.NewLine +
                sourceDatabasePath);

            EnsurePlayerIsClosed();
            EnsureNoOtherDiagnosticsRunning();
            CleanupAbandonedTemporaryDirectories();

            reportProgress(
                "Проверка исходной папки и оценка необходимого места…",
                null);

            FileSnapshot[] originalFolderSnapshot =
                BuildFolderSnapshot(sourceMusicRoot);

            Ensure(
                originalFolderSnapshot.Length > 0,
                "Исходная музыкальная папка не содержит файлов.");

            long musicBytes =
                originalFolderSnapshot.Sum(file => file.Length);

            long databaseBytes =
                GetDatabaseFilesSize(sourceDatabasePath);

            long requiredBytes =
                checked(
                    musicBytes +
                    databaseBytes * 3 +
                    RequiredFreeSpaceMarginBytes);

            string temporaryRoot =
                Path.Combine(
                    Path.GetTempPath(),
                    "playerr-real-library-sync-" +
                    Guid.NewGuid().ToString("N"));

            string copiedMusicRoot =
                Path.Combine(temporaryRoot, "Music");

            string copiedDatabasePath =
                Path.Combine(temporaryRoot, "library-copy.sqlite3");

            string backupDirectory =
                Path.Combine(temporaryRoot, "Backups");

            string migrationBackupDirectory =
                Path.Combine(temporaryRoot, "MigrationBackups");

            Directory.CreateDirectory(temporaryRoot);

            try
            {
                DriveInfo destinationDrive =
                    new DriveInfo(
                        Path.GetPathRoot(temporaryRoot) ??
                        throw new IOException(
                            "Не удалось определить диск временной папки."));

                long availableBytes =
                    destinationDrive.AvailableFreeSpace;

                Ensure(
                    availableBytes >= requiredBytes,
                    "Недостаточно свободного места для безопасной " +
                    "изолированной проверки." +
                    Environment.NewLine +
                    "Ориентировочно требуется: " +
                    FormatBytes(requiredBytes) +
                    Environment.NewLine +
                    "Свободно на диске: " +
                    FormatBytes(availableBytes) +
                    Environment.NewLine +
                    "Исходные файлы и рабочая SQLite не изменялись.");

                reportProgress(
                    "Создание согласованной копии SQLite в %TEMP%…",
                    2);

                string[] originalDatabaseSnapshot =
                    CreateReadOnlyDatabaseSnapshot(
                        sourceDatabasePath);

                BackupDatabaseReadOnly(
                    sourceDatabasePath,
                    copiedDatabasePath);

                int originalSchemaVersion =
                    ReadDatabaseSchemaVersion(copiedDatabasePath);

                var copiedDatabase =
                    new LibraryDatabase(
                        copiedDatabasePath,
                        migrationBackupDirectory);

                copiedDatabase.Initialize();

                int migratedSchemaVersion =
                    ReadDatabaseSchemaVersion(copiedDatabasePath);

                Ensure(
                    migratedSchemaVersion ==
                        ExpectedDatabaseSchemaVersion,
                    "Копия SQLite не перешла на ожидаемую версию схемы v" +
                    ExpectedDatabaseSchemaVersion.ToString(
                        CultureInfo.InvariantCulture) +
                    ".");

                string migrationBackupStatus;

                if (originalSchemaVersion > 0 &&
                    originalSchemaVersion < ExpectedDatabaseSchemaVersion)
                {
                    string[] migrationBackups =
                        Directory.Exists(migrationBackupDirectory)
                            ? Directory.GetFiles(
                                migrationBackupDirectory,
                                "*.sqlite3",
                                SearchOption.TopDirectoryOnly)
                            : Array.Empty<string>();

                    Ensure(
                        migrationBackups.Length == 1,
                        "Перед миграцией копии SQLite не была создана " +
                        "отдельная резервная копия.");

                    int backupSchemaVersion =
                        ReadDatabaseSchemaVersion(migrationBackups[0]);

                    Ensure(
                        backupSchemaVersion == originalSchemaVersion,
                        "Резервная копия миграции не сохранила исходную " +
                        "версию схемы SQLite.");

                    string backupRoot =
                        EnsureTrailingSeparator(migrationBackupDirectory);

                    Ensure(
                        Path.GetFullPath(migrationBackups[0]).StartsWith(
                            backupRoot,
                            StringComparison.OrdinalIgnoreCase),
                        "Резервная копия миграции создана за пределами " +
                        "временной папки диагностики.");

                    migrationBackupStatus =
                        "создана и проверена (исходная схема v" +
                        backupSchemaVersion.ToString(
                            CultureInfo.InvariantCulture) +
                        ")";
                }
                else
                {
                    migrationBackupStatus =
                        "не требовалась: исходная база уже имела схему v" +
                        originalSchemaVersion.ToString(
                            CultureInfo.InvariantCulture);
                }

                IReadOnlyList<TrackRecord> originalDatabaseTracks =
                    new TrackRepository(copiedDatabase)
                        .GetTracksOrdered(includeCopies: true);

                int originalDatabaseTrackCount =
                    originalDatabaseTracks.Count;

                reportProgress(
                    "Предварительная проверка исходной музыкальной папки…",
                    5);

                var scanner = new LibraryScanner(copiedDatabase);

                var sourceScanProgress =
                    new InlineProgress<LibraryScanProgress>(value =>
                    {
                        double percentage =
                            value.TotalFiles <= 0
                                ? 5
                                : 5 + value.Percentage * 0.20;

                        reportProgress(
                            "Предварительная проверка исходной папки: " +
                            value.CompletedFiles.ToString(
                                CultureInfo.InvariantCulture) +
                            " из " +
                            value.TotalFiles.ToString(
                                CultureInfo.InvariantCulture),
                            percentage);
                    });

                LibraryScanResult sourceScan =
                    scanner.ScanAsync(
                        sourceMusicRoot,
                        recursive: true,
                        cancellationToken: CancellationToken.None,
                        progress: sourceScanProgress)
                    .GetAwaiter()
                    .GetResult();

                EnsureComplete(sourceScan);

                Ensure(
                    sourceScan.ScannedCount > 0,
                    "Предварительная проверка не обнаружила музыкальных файлов.");

                Ensure(
                    originalDatabaseTrackCount == 0 ||
                    sourceScan.ExistingTrackCount > 0,
                    "Не удалось сопоставить ни одну композицию с исходными " +
                    "TrackId. Испытание остановлено, чтобы не принять " +
                    "полную замену всех идентификаторов за успешную синхронизацию.");

                EnsureFolderSnapshotUnchanged(
                    sourceMusicRoot,
                    originalFolderSnapshot,
                    "во время предварительной проверки");

                reportProgress(
                    "Копирование музыкальных файлов в независимую папку…",
                    28);

                CopyFolder(
                    sourceMusicRoot,
                    copiedMusicRoot,
                    originalFolderSnapshot,
                    reportProgress);

                EnsureFolderSnapshotUnchanged(
                    sourceMusicRoot,
                    originalFolderSnapshot,
                    "во время копирования");

                reportProgress(
                    "Проверка содержимого копии и подготовка физических идентификаторов…",
                    49);

                var sourceScanByPath =
                    sourceScan.Tracks.ToDictionary(
                        item => NormalizePath(item.Track.FilePath),
                        StringComparer.OrdinalIgnoreCase);

                FileSnapshot[] audioFiles =
                    originalFolderSnapshot
                        .Where(file => IsSupportedAudioFile(file.RelativePath))
                        .ToArray();

                Ensure(
                    audioFiles.Length == sourceScan.ScannedCount,
                    "Количество музыкальных файлов в копии не совпало " +
                    "с количеством файлов, обработанных сканером.");

                var copiedIdentities =
                    new List<RebasedTrackIdentity>();

                var originalTracksById =
                    originalDatabaseTracks.ToDictionary(
                        track => track.TrackId);

                var unchangedContentTrackIds =
                    new HashSet<Guid>();

                for (int index = 0; index < audioFiles.Length; index++)
                {
                    FileSnapshot file = audioFiles[index];

                    string sourcePath =
                        Path.Combine(
                            sourceMusicRoot,
                            file.RelativePath);

                    string copiedPath =
                        Path.Combine(
                            copiedMusicRoot,
                            file.RelativePath);

                    string normalizedSourcePath =
                        NormalizePath(sourcePath);

                    Ensure(
                        sourceScanByPath.TryGetValue(
                            normalizedSourcePath,
                            out LibraryScannedTrack? scanned),
                        "Сканер не вернул музыкальный файл:" +
                        Environment.NewLine +
                        sourcePath);

                    Ensure(
                        !string.IsNullOrWhiteSpace(
                            scanned!.Track.ContentHashSha256),
                        "Для музыкального файла не получен SHA-256:" +
                        Environment.NewLine +
                        sourcePath);

                    string copiedHash =
                        CalculateSha256(copiedPath);

                    Ensure(
                        string.Equals(
                            copiedHash,
                            scanned.Track.ContentHashSha256,
                            StringComparison.OrdinalIgnoreCase),
                        "Содержимое скопированного файла отличается " +
                        "от результата предварительной проверки:" +
                        Environment.NewLine +
                        sourcePath);

                    if (!scanned.IsNew)
                    {
                        Ensure(
                            originalTracksById.TryGetValue(
                                scanned.Track.TrackId,
                                out TrackRecord? originalTrack),
                            "Сканер сопоставил файл с TrackId, которого " +
                            "нет в копии исходной SQLite.");

                        string copiedPhysicalIdentity =
                            ReadPhysicalFileIdentity(copiedPath);

                        copiedIdentities.Add(
                            new RebasedTrackIdentity(
                                scanned.Track.TrackId,
                                copiedPath,
                                copiedPhysicalIdentity));

                        if (!string.IsNullOrWhiteSpace(
                                originalTrack!.ContentHashSha256) &&
                            string.Equals(
                                originalTrack.ContentHashSha256,
                                scanned.Track.ContentHashSha256,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            unchangedContentTrackIds.Add(
                                scanned.Track.TrackId);
                        }
                    }

                    if (index % 25 == 0 ||
                        index == audioFiles.Length - 1)
                    {
                        double percentage =
                            49 +
                            (index + 1) * 11.0 /
                            Math.Max(1, audioFiles.Length);

                        reportProgress(
                            "Проверка копий музыкальных файлов: " +
                            (index + 1).ToString(
                                CultureInfo.InvariantCulture) +
                            " из " +
                            audioFiles.Length.ToString(
                                CultureInfo.InvariantCulture),
                            percentage);
                    }
                }

                Ensure(
                    copiedIdentities.Count == sourceScan.ExistingTrackCount,
                    "Не все существующие TrackId удалось переназначить " +
                    "на копии физических файлов.");

                Ensure(
                    copiedIdentities
                        .Select(item => item.TrackId)
                        .Distinct()
                        .Count() == copiedIdentities.Count,
                    "Один TrackId сопоставлен нескольким физическим файлам.");

                EnsureFolderSnapshotUnchanged(
                    sourceMusicRoot,
                    originalFolderSnapshot,
                    "после проверки копии");

                RebaseCopiedDatabase(
                    copiedDatabase,
                    copiedIdentities);

                HashSet<Guid> preservedTrackIds =
                    sourceScan.Tracks
                        .Where(item => !item.IsNew)
                        .Select(item => item.Track.TrackId)
                        .ToHashSet();

                Ensure(
                    preservedTrackIds.Count == sourceScan.ExistingTrackCount,
                    "Не удалось однозначно определить прежние TrackId.");

                Dictionary<Guid, string> trackCoreBefore =
                    CaptureTrackCoreSignatures(
                        copiedDatabase,
                        unchangedContentTrackIds);

                Dictionary<Guid, string> trackRelationsBefore =
                    CaptureTrackRelatedSignatures(
                        copiedDatabase,
                        unchangedContentTrackIds);

                Dictionary<Guid, string> stableAlbumRelationsBefore =
                    CaptureStableAlbumRelatedSignatures(
                        copiedDatabase,
                        unchangedContentTrackIds);

                reportProgress(
                    "Запуск полной синхронизации только на копиях…",
                    61);

                var synchronizer =
                    new LibrarySynchronizer(
                        copiedDatabase,
                        backupDirectory);

                int synchronizationPass = 1;

                var synchronizationProgress =
                    new InlineProgress<LibrarySynchronizationProgress>(value =>
                    {
                        int currentPass =
                            Volatile.Read(ref synchronizationPass);

                        double percentage =
                            currentPass == 1
                                ? (value.TotalFiles > 0
                                    ? 61 + value.Percentage * 0.28
                                    : 61)
                                : (value.TotalFiles > 0
                                    ? 96 + value.Percentage * 0.04
                                    : 96);

                        string message =
                            value.Stage;

                        if (value.TotalFiles > 0)
                        {
                            message +=
                                " — " +
                                value.CompletedFiles.ToString(
                                    CultureInfo.InvariantCulture) +
                                " из " +
                                value.TotalFiles.ToString(
                                    CultureInfo.InvariantCulture);
                        }

                        reportProgress(message, percentage);
                    });

                LibrarySynchronizationResult firstResult =
                    synchronizer.SynchronizeAsync(
                        copiedMusicRoot,
                        recursive: true,
                        cancellationToken: CancellationToken.None,
                        progress: synchronizationProgress)
                    .GetAwaiter()
                    .GetResult();

                Ensure(
                    firstResult.Succeeded,
                    "Полная синхронизация копии не завершилась успешно:" +
                    Environment.NewLine +
                    (firstResult.ErrorMessage ??
                     "Причина не указана."));

                reportProgress(
                    "Первый проход завершён. Проверка результатов SQLite…",
                    90);

                int expectedRemoved =
                    originalDatabaseTrackCount -
                    sourceScan.ExistingTrackCount;

                Ensure(
                    firstResult.AddedTrackCount ==
                        sourceScan.NewTrackCount,
                    "Количество добавленных треков не совпало " +
                    "с результатом предварительной проверки.");

                Ensure(
                    firstResult.RemovedTrackCount == expectedRemoved,
                    "Количество удалённых устаревших записей не совпало " +
                    "с результатом предварительной проверки.");

                reportProgress(
                    "Подсчёт сохранённых композиций и проверка TrackId…",
                    91);

                IReadOnlyList<TrackRecord> tracksAfterFirstSync =
                    new TrackRepository(copiedDatabase)
                        .GetTracksOrdered(includeCopies: true);

                Ensure(
                    tracksAfterFirstSync.Count == sourceScan.ScannedCount,
                    "Количество записей в SQLite-копии не совпало " +
                    "с количеством музыкальных файлов.");

                var tracksAfterFirstById =
                    tracksAfterFirstSync.ToDictionary(
                        track => track.TrackId);

                foreach (Guid trackId in preservedTrackIds)
                {
                    Ensure(
                        tracksAfterFirstById.ContainsKey(trackId),
                        "Потерян прежний TrackId существующей композиции: " +
                        trackId.ToString("D"));
                }

                reportProgress(
                    "Проверка путей и физических идентификаторов копий…",
                    92);

                string copiedRootWithSeparator =
                    EnsureTrailingSeparator(copiedMusicRoot);

                var expectedCopiedIdentities =
                    copiedIdentities.ToDictionary(
                        item => item.TrackId,
                        item => item.PhysicalFileIdentity);

                for (int index = 0;
                     index < tracksAfterFirstSync.Count;
                     index++)
                {
                    TrackRecord track = tracksAfterFirstSync[index];
                    string fullPath = Path.GetFullPath(track.FilePath);

                    Ensure(
                        fullPath.StartsWith(
                            copiedRootWithSeparator,
                            StringComparison.OrdinalIgnoreCase),
                        "После синхронизации в копии остался путь " +
                        "за пределами временной музыкальной папки:" +
                        Environment.NewLine +
                        track.FilePath);

                    Ensure(
                        File.Exists(fullPath),
                        "Временная SQLite содержит путь к отсутствующему файлу:" +
                        Environment.NewLine +
                        fullPath);

                    if (expectedCopiedIdentities.TryGetValue(
                            track.TrackId,
                            out string? expectedIdentity))
                    {
                        Ensure(
                            string.Equals(
                                expectedIdentity,
                                track.PhysicalFileIdentity,
                                StringComparison.OrdinalIgnoreCase),
                            "PhysicalFileIdentity изменился после синхронизации " +
                            "для скопированного файла:" +
                            Environment.NewLine +
                            fullPath);
                    }
                    else
                    {
                        string actualIdentity =
                            ReadPhysicalFileIdentity(fullPath);

                        Ensure(
                            string.Equals(
                                actualIdentity,
                                track.PhysicalFileIdentity,
                                StringComparison.OrdinalIgnoreCase),
                            "PhysicalFileIdentity нового файла не совпадает " +
                            "с его физическим идентификатором:" +
                            Environment.NewLine +
                            fullPath);
                    }

                    if (index % 50 == 0 ||
                        index == tracksAfterFirstSync.Count - 1)
                    {
                        double percentage =
                            92 +
                            (index + 1) * 0.8 /
                            Math.Max(1, tracksAfterFirstSync.Count);

                        reportProgress(
                            "Проверка файлов: " +
                            (index + 1).ToString(
                                CultureInfo.InvariantCulture) +
                            " из " +
                            tracksAfterFirstSync.Count.ToString(
                                CultureInfo.InvariantCulture),
                            percentage);
                    }
                }

                reportProgress(
                    "Сравнение метаданных и связей композиций…",
                    93);

                Dictionary<Guid, string> trackCoreAfter =
                    CaptureTrackCoreSignatures(
                        copiedDatabase,
                        unchangedContentTrackIds);

                reportProgress(
                    "Проверка связей с исполнителями, текстов и переопределений…",
                    93.5);

                Dictionary<Guid, string> trackRelationsAfter =
                    CaptureTrackRelatedSignatures(
                        copiedDatabase,
                        unchangedContentTrackIds);

                reportProgress(
                    "Проверка стабильных связей альбомного каталога…",
                    94);

                Dictionary<Guid, string> stableAlbumRelationsAfter =
                    CaptureStableAlbumRelatedSignatures(
                        copiedDatabase,
                        unchangedContentTrackIds);

                reportProgress(
                    "Сравнение результатов проверки данных…",
                    94.5);

                EnsureSignaturesEqual(
                    trackCoreBefore,
                    trackCoreAfter,
                    unchangedContentTrackIds,
                    "метаданные существующих композиций");

                EnsureSignaturesEqual(
                    trackRelationsBefore,
                    trackRelationsAfter,
                    unchangedContentTrackIds,
                    "связи композиций с исполнителями и другие связи TrackId");

                HashSet<Guid> stableAlbumIds =
                    stableAlbumRelationsBefore.Keys
                        .Intersect(stableAlbumRelationsAfter.Keys)
                        .ToHashSet();

                EnsureSignaturesEqual(
                    stableAlbumRelationsBefore,
                    stableAlbumRelationsAfter,
                    stableAlbumIds,
                    "каталог альбомов и связи AlbumArtists / AlbumTracks / AlbumArtwork");

                reportProgress(
                    "Проверка целостности и резервной копии SQLite…",
                    95);

                ValidateDatabase(copiedDatabase);

                EnsureBackupIsIsolated(
                    firstResult.BackupPath,
                    backupDirectory);

                Interlocked.Exchange(ref synchronizationPass, 2);

                reportProgress(
                    "Первый проход и проверки завершены. Начинается повторная синхронизация…",
                    96);

                LibrarySynchronizationResult secondResult =
                    synchronizer.SynchronizeAsync(
                        copiedMusicRoot,
                        recursive: true,
                        cancellationToken: CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();

                Ensure(
                    secondResult.Succeeded,
                    "Повторная синхронизация копии не завершилась успешно:" +
                    Environment.NewLine +
                    (secondResult.ErrorMessage ??
                     "Причина не указана."));

                Ensure(
                    secondResult.AddedTrackCount == 0 &&
                    secondResult.UpdatedTrackCount == 0 &&
                    secondResult.RemovedTrackCount == 0 &&
                    secondResult.UnchangedTrackCount ==
                        tracksAfterFirstSync.Count,
                    "Повторная синхронизация изменила библиотеку, " +
                    "хотя исходные файлы не менялись.");

                IReadOnlyList<TrackRecord> tracksAfterSecondSync =
                    new TrackRepository(copiedDatabase)
                        .GetTracksOrdered(includeCopies: true);

                Ensure(
                    tracksAfterSecondSync.Count ==
                        tracksAfterFirstSync.Count,
                    "Количество записей изменилось после повторной синхронизации.");

                Ensure(
                    tracksAfterSecondSync
                        .Select(track => track.TrackId)
                        .ToHashSet()
                        .SetEquals(
                            tracksAfterFirstSync.Select(
                                track => track.TrackId)),
                    "TrackId изменились после повторной синхронизации.");

                reportProgress(
                    "Повторный проход завершён. Контрольная проверка базы…",
                    99);

                ValidateDatabase(copiedDatabase);

                EnsureFolderSnapshotUnchanged(
                    sourceMusicRoot,
                    originalFolderSnapshot,
                    "после завершения синхронизации копии");

                string[] originalDatabaseSnapshotAfter =
                    CreateReadOnlyDatabaseSnapshot(
                        sourceDatabasePath);

                Ensure(
                    originalDatabaseSnapshot
                        .SequenceEqual(originalDatabaseSnapshotAfter),
                    "Содержимое исходной рабочей SQLite изменилось " +
                    "во время изолированной диагностики.");

                reportProgress(
                    "Изолированная проверка успешно завершена. Очистка копий…",
                    100);

                return
                    "Версия диагностики: " +
                    DiagnosticBuildId +
                    "; схема SQLite: v" +
                    originalSchemaVersion.ToString(
                        CultureInfo.InvariantCulture) +
                    " → v" +
                    migratedSchemaVersion.ToString(
                        CultureInfo.InvariantCulture) +
                    "; резервная копия до миграции: " +
                    migrationBackupStatus +
                    "; скопировано файлов: " +
                    originalFolderSnapshot.Length.ToString(
                        CultureInfo.InvariantCulture) +
                    "; музыкальных файлов: " +
                    sourceScan.ScannedCount.ToString(
                        CultureInfo.InvariantCulture) +
                    "; сохранено прежних TrackId: " +
                    preservedTrackIds.Count.ToString(
                        CultureInfo.InvariantCulture) +
                    "; добавлено: " +
                    firstResult.AddedTrackCount.ToString(
                        CultureInfo.InvariantCulture) +
                    "; обновлено: " +
                    firstResult.UpdatedTrackCount.ToString(
                        CultureInfo.InvariantCulture) +
                    "; удалено: " +
                    firstResult.RemovedTrackCount.ToString(
                        CultureInfo.InvariantCulture) +
                    "; повторная синхронизация: без изменений.";
            }
            finally
            {
                SqliteConnection.ClearAllPools();

                try
                {
                    DeleteTemporaryDirectory(temporaryRoot);
                }
                catch (Exception exception)
                {
                    throw new IOException(
                        "Проверка завершилась, но временную папку " +
                        "не удалось полностью удалить:" +
                        Environment.NewLine +
                        temporaryRoot +
                        Environment.NewLine +
                        exception.Message,
                        exception);
                }
            }
        }


        private static Window CreateProgressWindow(
            out TextBlock statusText,
            out ProgressBar progressBar)
        {
            statusText = new TextBlock
            {
                Text = "Подготовка изолированной проверки…",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 16),
                FontSize = 14,
                Foreground = Brushes.White
            };

            progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Height = 18,
                IsIndeterminate = true
            };

            var panel = new StackPanel
            {
                Margin = new Thickness(24),
                Children =
                {
                    statusText,
                    progressBar
                }
            };

            return new Window
            {
                Title = "Проверка копии музыкальной библиотеки",
                Width = 560,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = true,
                Background = new SolidColorBrush(
                    Color.FromRgb(32, 32, 35)),
                Content = panel
            };
        }


        private static void EnsureNoOtherDiagnosticsRunning()
        {
            Process[] processes =
                Process.GetProcessesByName("LibrarySyncDiagnostics");

            try
            {
                int activeCount =
                    processes.Count(process =>
                    {
                        try
                        {
                            return !process.HasExited;
                        }
                        catch
                        {
                            return false;
                        }
                    });

                Ensure(
                    activeCount <= 1,
                    "Уже запущен другой экземпляр LibrarySyncDiagnostics. " +
                    "Закрой его перед повторной проверкой.");
            }
            finally
            {
                foreach (Process process in processes)
                    process.Dispose();
            }
        }


        private static void CleanupAbandonedTemporaryDirectories()
        {
            string temporaryRoot = Path.GetTempPath();

            string[] abandonedDirectories =
                Directory.GetDirectories(
                    temporaryRoot,
                    "playerr-real-library-sync-*",
                    SearchOption.TopDirectoryOnly);

            foreach (string directory in abandonedDirectories)
            {
                try
                {
                    SqliteConnection.ClearAllPools();
                    DeleteTemporaryDirectory(directory);
                }
                catch (Exception exception)
                {
                    throw new IOException(
                        "Не удалось очистить временные данные " +
                        "предыдущего прерванного запуска диагностики:" +
                        Environment.NewLine +
                        directory +
                        Environment.NewLine +
                        exception.Message,
                        exception);
                }
            }
        }


        private static void EnsurePlayerIsClosed()
        {
            Process[] processes =
                Process.GetProcessesByName("playerr");

            try
            {
                if (processes.Any(process =>
                {
                    try
                    {
                        return !process.HasExited;
                    }
                    catch
                    {
                        return false;
                    }
                }))
                {
                    throw new InvalidOperationException(
                        "Перед изолированной проверкой полностью закрой " +
                        "приложение playerr. Рабочая библиотека не должна " +
                        "использоваться одновременно с созданием её копии.");
                }
            }
            finally
            {
                foreach (Process process in processes)
                    process.Dispose();
            }
        }


        private static FileSnapshot[] BuildFolderSnapshot(
            string rootDirectory)
        {
            if (!Directory.Exists(rootDirectory))
            {
                throw new DirectoryNotFoundException(
                    "Музыкальная папка не найдена: " +
                    rootDirectory);
            }

            FileAttributes rootAttributes =
                File.GetAttributes(rootDirectory);

            if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException(
                    "Корневая музыкальная папка является перенаправленной. " +
                    "Копирование отменено.");
            }

            var files = new List<FileSnapshot>();
            var directories = new Stack<string>();
            directories.Push(rootDirectory);

            while (directories.Count > 0)
            {
                string currentDirectory = directories.Pop();

                foreach (string directory
                    in Directory.EnumerateDirectories(currentDirectory))
                {
                    FileAttributes attributes =
                        File.GetAttributes(directory);

                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new IOException(
                            "В музыкальной папке обнаружена перенаправленная " +
                            "вложенная папка. Безопасное копирование отменено:" +
                            Environment.NewLine +
                            directory);
                    }

                    directories.Push(directory);
                }

                foreach (string filePath
                    in Directory.EnumerateFiles(currentDirectory))
                {
                    FileAttributes attributes =
                        File.GetAttributes(filePath);

                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new IOException(
                            "В музыкальной папке обнаружен файл-ссылка. " +
                            "Безопасное копирование отменено:" +
                            Environment.NewLine +
                            filePath);
                    }

                    var info = new FileInfo(filePath);

                    files.Add(
                        new FileSnapshot(
                            Path.GetRelativePath(
                                rootDirectory,
                                filePath),
                            info.Length,
                            info.LastWriteTimeUtc));
                }
            }

            return files
                .OrderBy(
                    file => file.RelativePath,
                    StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }


        private static void CopyFolder(
            string sourceRoot,
            string destinationRoot,
            IReadOnlyList<FileSnapshot> files,
            Action<string, double?> reportProgress)
        {
            Directory.CreateDirectory(destinationRoot);

            for (int index = 0; index < files.Count; index++)
            {
                FileSnapshot file = files[index];

                string sourcePath =
                    Path.Combine(
                        sourceRoot,
                        file.RelativePath);

                string destinationPath =
                    Path.Combine(
                        destinationRoot,
                        file.RelativePath);

                string? destinationDirectory =
                    Path.GetDirectoryName(destinationPath);

                if (string.IsNullOrWhiteSpace(destinationDirectory))
                {
                    throw new IOException(
                        "Не удалось определить папку для файла копии:" +
                        Environment.NewLine +
                        destinationPath);
                }

                Directory.CreateDirectory(destinationDirectory);

                File.Copy(
                    sourcePath,
                    destinationPath,
                    overwrite: false);

                File.SetLastWriteTimeUtc(
                    destinationPath,
                    file.LastWriteTimeUtc);

                var copiedInfo = new FileInfo(destinationPath);

                Ensure(
                    copiedInfo.Length == file.Length,
                    "Размер скопированного файла не совпадает с оригиналом:" +
                    Environment.NewLine +
                    sourcePath);

                if (index % 25 == 0 ||
                    index == files.Count - 1)
                {
                    double percentage =
                        28 +
                        (index + 1) * 20.0 /
                        Math.Max(1, files.Count);

                    reportProgress(
                        "Копирование файлов: " +
                        (index + 1).ToString(
                            CultureInfo.InvariantCulture) +
                        " из " +
                        files.Count.ToString(
                            CultureInfo.InvariantCulture),
                        percentage);
                }
            }
        }


        private static void EnsureFolderSnapshotUnchanged(
            string sourceRoot,
            IReadOnlyList<FileSnapshot> expected,
            string stage)
        {
            FileSnapshot[] current =
                BuildFolderSnapshot(sourceRoot);

            Ensure(
                SnapshotsEqual(expected, current),
                "Содержимое, размеры или даты файлов исходной музыкальной " +
                "папки изменились " +
                stage +
                ". Изолированная проверка отменена.");
        }


        private static bool SnapshotsEqual(
            IReadOnlyList<FileSnapshot> left,
            IReadOnlyList<FileSnapshot> right)
        {
            if (left.Count != right.Count)
                return false;

            for (int index = 0; index < left.Count; index++)
            {
                if (!string.Equals(
                        left[index].RelativePath,
                        right[index].RelativePath,
                        StringComparison.OrdinalIgnoreCase) ||
                    left[index].Length != right[index].Length ||
                    left[index].LastWriteTimeUtc !=
                        right[index].LastWriteTimeUtc)
                {
                    return false;
                }
            }

            return true;
        }


        private static bool IsSupportedAudioFile(string path)
        {
            return SupportedAudioExtensions.Contains(
                Path.GetExtension(path));
        }


        private static void RebaseCopiedDatabase(
            LibraryDatabase database,
            IReadOnlyList<RebasedTrackIdentity> identities)
        {
            if (identities.Count == 0)
                return;

            using SqliteConnection connection =
                database.OpenConnection();

            using SqliteTransaction transaction =
                connection.BeginTransaction();

            using SqliteCommand command =
                connection.CreateCommand();

            command.Transaction = transaction;
            command.CommandText =
                """
                UPDATE Tracks
                SET FilePath = $FilePath,
                    PhysicalFileIdentity = $PhysicalFileIdentity
                WHERE TrackId = $TrackId;
                """;

            command.Parameters.Add(
                new SqliteParameter("$FilePath", SqliteType.Text));

            command.Parameters.Add(
                new SqliteParameter(
                    "$PhysicalFileIdentity",
                    SqliteType.Text));

            command.Parameters.Add(
                new SqliteParameter("$TrackId", SqliteType.Text));

            command.Prepare();

            foreach (RebasedTrackIdentity identity in identities)
            {
                command.Parameters["$FilePath"].Value =
                    identity.FilePath;

                command.Parameters["$PhysicalFileIdentity"].Value =
                    identity.PhysicalFileIdentity;

                command.Parameters["$TrackId"].Value =
                    identity.TrackId.ToString("D");

                Ensure(
                    command.ExecuteNonQuery() == 1,
                    "Не удалось переназначить физический идентификатор " +
                    "временной записи TrackId " +
                    identity.TrackId.ToString("D"));
            }

            transaction.Commit();
        }


        private static void BackupDatabaseReadOnly(
            string sourcePath,
            string destinationPath)
        {
            var sourceBuilder =
                new SqliteConnectionStringBuilder
                {
                    DataSource = sourcePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false
                };

            var destinationBuilder =
                new SqliteConnectionStringBuilder
                {
                    DataSource = destinationPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false
                };

            using var source =
                new SqliteConnection(
                    sourceBuilder.ToString());

            using var destination =
                new SqliteConnection(
                    destinationBuilder.ToString());

            source.Open();
            destination.Open();

            using (SqliteCommand queryOnly =
                source.CreateCommand())
            {
                queryOnly.CommandText = "PRAGMA query_only = ON;";
                queryOnly.ExecuteNonQuery();
            }

            source.BackupDatabase(destination);
        }


        private static int ReadDatabaseSchemaVersion(
            string databasePath)
        {
            using SqliteConnection connection =
                OpenReadOnlyConnection(databasePath);

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText = "PRAGMA user_version;";

            return Convert.ToInt32(
                command.ExecuteScalar(),
                CultureInfo.InvariantCulture);
        }


        private static SqliteConnection OpenReadOnlyConnection(
            string databasePath)
        {
            var builder =
                new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false
                };

            var connection =
                new SqliteConnection(builder.ToString());

            connection.Open();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText = "PRAGMA query_only = ON;";
            command.ExecuteNonQuery();

            return connection;
        }


        private static string[] CreateReadOnlyDatabaseSnapshot(
            string databasePath)
        {
            using SqliteConnection connection =
                OpenReadOnlyConnection(databasePath);

            return CreateDatabaseSnapshot(connection);
        }


        private static string[] CreateDatabaseSnapshot(
            SqliteConnection connection)
        {
            var snapshots = new List<string>();
            List<string> tableNames = ReadTableNames(connection);

            foreach (string tableName in tableNames)
            {
                string[] columns =
                    ReadColumnNames(connection, tableName);

                string orderBy =
                    columns.Length == 0
                        ? string.Empty
                        : " ORDER BY " +
                          string.Join(
                              ", ",
                              columns.Select(QuoteIdentifier));

                using SqliteCommand command =
                    connection.CreateCommand();

                command.CommandText =
                    "SELECT * FROM " +
                    QuoteIdentifier(tableName) +
                    orderBy +
                    ";";

                using SqliteDataReader reader =
                    command.ExecuteReader();

                var tableSnapshot = new StringBuilder();

                tableSnapshot
                    .Append(tableName.Length)
                    .Append(':')
                    .Append(tableName)
                    .Append('|');

                while (reader.Read())
                {
                    AppendSerializedRow(
                        tableSnapshot,
                        reader);

                    tableSnapshot.AppendLine();
                }

                snapshots.Add(tableSnapshot.ToString());
            }

            return snapshots.ToArray();
        }


        private static List<string> ReadTableNames(
            SqliteConnection connection)
        {
            var tableNames = new List<string>();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT name
                FROM sqlite_master
                WHERE type = 'table'
                  AND name NOT LIKE 'sqlite_%'
                ORDER BY name;
                """;

            using SqliteDataReader reader =
                command.ExecuteReader();

            while (reader.Read())
                tableNames.Add(reader.GetString(0));

            return tableNames;
        }


        private static string[] ReadColumnNames(
            SqliteConnection connection,
            string tableName)
        {
            var columns = new List<string>();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                "PRAGMA table_info(" +
                QuoteIdentifier(tableName) +
                ");";

            using SqliteDataReader reader =
                command.ExecuteReader();

            while (reader.Read())
                columns.Add(reader.GetString(1));

            return columns.ToArray();
        }


        private static Dictionary<Guid, string> CaptureTrackCoreSignatures(
            LibraryDatabase database,
            IReadOnlySet<Guid> trackIds)
        {
            var result =
                trackIds.ToDictionary(
                    id => id,
                    _ => new List<string>());

            if (trackIds.Count == 0)
            {
                return result.ToDictionary(
                    pair => pair.Key,
                    _ => string.Empty);
            }

            using SqliteConnection connection =
                database.OpenConnection();

            string[] columns =
                ReadColumnNames(connection, "Tracks");

            var ignoredColumns =
                new HashSet<string>(
                    new[]
                    {
                        "TrackId",
                        "FilePath",
                        "FileOrderNumber",
                        "FileLastWriteTimeUtc",
                        "PhysicalFileIdentity",
                        "IsAvailable",
                        "LastScannedUtc",
                        "LastScanError"
                    },
                    StringComparer.OrdinalIgnoreCase);

            string[] selectedColumns =
                columns
                    .Where(column => !ignoredColumns.Contains(column))
                    .ToArray();

            string selectColumns =
                string.Join(
                    ", ",
                    new[] { QuoteIdentifier("TrackId") }
                        .Concat(
                            selectedColumns.Select(QuoteIdentifier)));

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                "SELECT " +
                selectColumns +
                " FROM Tracks ORDER BY TrackId;";

            using SqliteDataReader reader =
                command.ExecuteReader();

            while (reader.Read())
            {
                if (!Guid.TryParse(
                    Convert.ToString(
                        reader.GetValue(0),
                        CultureInfo.InvariantCulture),
                    out Guid trackId) ||
                    !trackIds.Contains(trackId))
                {
                    continue;
                }

                var signature = new StringBuilder();

                for (int index = 1; index < reader.FieldCount; index++)
                {
                    AppendSerializedValue(
                        signature,
                        reader.GetValue(index));
                }

                result[trackId].Add(signature.ToString());
            }

            return result.ToDictionary(
                pair => pair.Key,
                pair => string.Join(
                    Environment.NewLine,
                    pair.Value.OrderBy(
                        value => value,
                        StringComparer.Ordinal)));
        }


        private static Dictionary<Guid, string> CaptureTrackRelatedSignatures(
            LibraryDatabase database,
            IReadOnlySet<Guid> trackIds)
        {
            var rowsByTrack =
                trackIds.ToDictionary(
                    id => id,
                    _ => new List<string>());

            if (trackIds.Count == 0)
            {
                return rowsByTrack.ToDictionary(
                    pair => pair.Key,
                    _ => string.Empty);
            }

            using SqliteConnection connection =
                database.OpenConnection();

            foreach (string tableName in ReadTableNames(connection))
            {
                if (string.Equals(
                        tableName,
                        "Tracks",
                        StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(
                        tableName,
                        "AlbumTracks",
                        StringComparison.OrdinalIgnoreCase))
                {
                    // Каталог альбомов штатно перестраивается при синхронизации.
                    // Сравнение AlbumTracks отдельно выполняется синтетическими
                    // тестами с точной проверкой AlbumTrackId и AlbumId.
                    continue;
                }

                string[] columns =
                    ReadColumnNames(connection, tableName);

                int trackIdIndex =
                    Array.FindIndex(
                        columns,
                        column => string.Equals(
                            column,
                            "TrackId",
                            StringComparison.OrdinalIgnoreCase));

                if (trackIdIndex < 0)
                    continue;

                string orderBy =
                    " ORDER BY " +
                    string.Join(
                        ", ",
                        columns.Select(QuoteIdentifier));

                using SqliteCommand command =
                    connection.CreateCommand();

                command.CommandText =
                    "SELECT * FROM " +
                    QuoteIdentifier(tableName) +
                    orderBy +
                    ";";

                using SqliteDataReader reader =
                    command.ExecuteReader();

                while (reader.Read())
                {
                    if (!Guid.TryParse(
                        Convert.ToString(
                            reader.GetValue(trackIdIndex),
                            CultureInfo.InvariantCulture),
                        out Guid trackId) ||
                        !rowsByTrack.TryGetValue(
                            trackId,
                            out List<string>? signatures))
                    {
                        continue;
                    }

                    var row = new StringBuilder();
                    row.Append(tableName).Append('|');
                    AppendSerializedRow(row, reader);
                    signatures.Add(row.ToString());
                }
            }

            return rowsByTrack.ToDictionary(
                pair => pair.Key,
                pair => string.Join(
                    Environment.NewLine,
                    pair.Value.OrderBy(
                        value => value,
                        StringComparer.Ordinal)));
        }


        private static Dictionary<Guid, string> CaptureStableAlbumRelatedSignatures(
            LibraryDatabase database,
            IReadOnlySet<Guid> unchangedTrackIds)
        {
            using SqliteConnection connection =
                database.OpenConnection();

            string[] albumTrackColumns =
                ReadColumnNames(connection, "AlbumTracks");

            int albumTrackIdIndex =
                Array.FindIndex(
                    albumTrackColumns,
                    column => string.Equals(
                        column,
                        "TrackId",
                        StringComparison.OrdinalIgnoreCase));

            int albumIdIndex =
                Array.FindIndex(
                    albumTrackColumns,
                    column => string.Equals(
                        column,
                        "AlbumId",
                        StringComparison.OrdinalIgnoreCase));

            Ensure(
                albumTrackIdIndex >= 0 && albumIdIndex >= 0,
                "В таблице AlbumTracks отсутствуют TrackId или AlbumId.");

            var tracksByAlbum =
                new Dictionary<Guid, HashSet<Guid>>();

            using (SqliteCommand linksCommand =
                connection.CreateCommand())
            {
                linksCommand.CommandText =
                    "SELECT AlbumId, TrackId FROM AlbumTracks;";

                using SqliteDataReader reader =
                    linksCommand.ExecuteReader();

                while (reader.Read())
                {
                    if (!Guid.TryParse(
                            Convert.ToString(
                                reader.GetValue(0),
                                CultureInfo.InvariantCulture),
                            out Guid albumId) ||
                        !Guid.TryParse(
                            Convert.ToString(
                                reader.GetValue(1),
                                CultureInfo.InvariantCulture),
                            out Guid trackId))
                    {
                        continue;
                    }

                    if (!tracksByAlbum.TryGetValue(
                            albumId,
                            out HashSet<Guid>? albumTrackIds))
                    {
                        albumTrackIds = new HashSet<Guid>();
                        tracksByAlbum.Add(albumId, albumTrackIds);
                    }

                    albumTrackIds.Add(trackId);
                }
            }

            HashSet<Guid> stableAlbumIds =
                tracksByAlbum
                    .Where(pair =>
                        pair.Value.Count > 0 &&
                        pair.Value.All(unchangedTrackIds.Contains))
                    .Select(pair => pair.Key)
                    .ToHashSet();

            var rowsByAlbum =
                stableAlbumIds.ToDictionary(
                    albumId => albumId,
                    _ => new List<string>());

            if (stableAlbumIds.Count == 0)
            {
                return rowsByAlbum.ToDictionary(
                    pair => pair.Key,
                    _ => string.Empty);
            }

            foreach (string tableName in ReadTableNames(connection))
            {
                string[] columns =
                    ReadColumnNames(connection, tableName);

                int albumIdColumnIndex =
                    Array.FindIndex(
                        columns,
                        column => string.Equals(
                            column,
                            "AlbumId",
                            StringComparison.OrdinalIgnoreCase));

                if (albumIdColumnIndex < 0)
                    continue;

                string orderBy =
                    " ORDER BY " +
                    string.Join(
                        ", ",
                        columns.Select(QuoteIdentifier));

                using SqliteCommand command =
                    connection.CreateCommand();

                command.CommandText =
                    "SELECT * FROM " +
                    QuoteIdentifier(tableName) +
                    orderBy +
                    ";";

                using SqliteDataReader reader =
                    command.ExecuteReader();

                while (reader.Read())
                {
                    if (!Guid.TryParse(
                            Convert.ToString(
                                reader.GetValue(albumIdColumnIndex),
                                CultureInfo.InvariantCulture),
                            out Guid albumId) ||
                        !rowsByAlbum.TryGetValue(
                            albumId,
                            out List<string>? signatures))
                    {
                        continue;
                    }

                    var row = new StringBuilder();
                    row.Append(tableName).Append('|');
                    AppendSerializedRow(row, reader);
                    signatures.Add(row.ToString());
                }
            }

            return rowsByAlbum.ToDictionary(
                pair => pair.Key,
                pair => string.Join(
                    Environment.NewLine,
                    pair.Value.OrderBy(
                        value => value,
                        StringComparer.Ordinal)));
        }


        private static void EnsureSignaturesEqual(
            IReadOnlyDictionary<Guid, string> before,
            IReadOnlyDictionary<Guid, string> after,
            IReadOnlySet<Guid> ids,
            string description)
        {
            foreach (Guid id in ids)
            {
                before.TryGetValue(id, out string? previous);
                after.TryGetValue(id, out string? current);

                Ensure(
                    string.Equals(
                        previous ?? string.Empty,
                        current ?? string.Empty,
                        StringComparison.Ordinal),
                    "Изменились " +
                    description +
                    " для идентификатора " +
                    id.ToString("D") +
                    ".");
            }
        }


        private static void ValidateDatabase(
            LibraryDatabase database)
        {
            using SqliteConnection connection =
                database.OpenConnection();

            using (SqliteCommand quickCheck =
                connection.CreateCommand())
            {
                quickCheck.CommandText = "PRAGMA quick_check;";

                string? result =
                    Convert.ToString(
                        quickCheck.ExecuteScalar(),
                        CultureInfo.InvariantCulture);

                Ensure(
                    string.Equals(
                        result,
                        "ok",
                        StringComparison.OrdinalIgnoreCase),
                    "SQLite quick_check вернул ошибку: " +
                    (result ?? "нет результата"));
            }

            using (SqliteCommand foreignKeyCheck =
                connection.CreateCommand())
            {
                foreignKeyCheck.CommandText =
                    "PRAGMA foreign_key_check;";

                using SqliteDataReader reader =
                    foreignKeyCheck.ExecuteReader();

                Ensure(
                    !reader.Read(),
                    "SQLite обнаружила нарушение внешнего ключа.");
            }
        }


        private static void EnsureBackupIsIsolated(
            string? backupPath,
            string backupDirectory)
        {
            Ensure(
                !string.IsNullOrWhiteSpace(backupPath) &&
                File.Exists(backupPath),
                "После успешной синхронизации не найдена резервная " +
                "копия временной базы.");

            string root = EnsureTrailingSeparator(backupDirectory);
            string fullBackupPath = Path.GetFullPath(backupPath!);

            Ensure(
                fullBackupPath.StartsWith(
                    root,
                    StringComparison.OrdinalIgnoreCase),
                "Резервная копия была создана за пределами временной папки.");
        }


        private static string ReadPhysicalFileIdentity(
            string filePath)
        {
            Type identityReaderType =
                typeof(LibraryDatabase).Assembly.GetType(
                    "playerr.Library.PhysicalFileIdentityReader",
                    throwOnError: true)!;

            MethodInfo readMethod =
                identityReaderType.GetMethod(
                    "Read",
                    BindingFlags.Public | BindingFlags.Static) ??
                throw new MissingMethodException(
                    "Не найден метод чтения физического идентификатора файла.");

            try
            {
                return (string)(
                    readMethod.Invoke(
                        null,
                        new object[] { filePath }) ??
                    throw new IOException(
                        "Не удалось получить физический идентификатор файла."));
            }
            catch (TargetInvocationException exception)
            {
                throw new IOException(
                    "Не удалось получить физический идентификатор файла:" +
                    Environment.NewLine +
                    filePath,
                    exception.InnerException ?? exception);
            }
        }


        private static string CalculateSha256(string filePath)
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);

            return Convert.ToHexString(
                SHA256.HashData(stream));
        }


        private static long GetDatabaseFilesSize(
            string databasePath)
        {
            long size = new FileInfo(databasePath).Length;

            foreach (string suffix in new[] { "-wal", "-shm" })
            {
                string sidecarPath = databasePath + suffix;

                if (File.Exists(sidecarPath))
                    size = checked(size + new FileInfo(sidecarPath).Length);
            }

            return size;
        }


        private static string NormalizePath(string path)
        {
            return Path.GetFullPath(path)
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
        }


        private static string GetContainedRelativePath(
            string rootDirectory,
            string filePath)
        {
            string relativePath =
                Path.GetRelativePath(
                    rootDirectory,
                    filePath);

            Ensure(
                !Path.IsPathRooted(relativePath) &&
                !string.Equals(
                    relativePath,
                    "..",
                    StringComparison.Ordinal) &&
                !relativePath.StartsWith(
                    ".." + Path.DirectorySeparatorChar,
                    StringComparison.Ordinal) &&
                !relativePath.StartsWith(
                    ".." + Path.AltDirectorySeparatorChar,
                    StringComparison.Ordinal),
                "Музыкальный файл оказался за пределами выбранной папки:" +
                Environment.NewLine +
                filePath);

            return relativePath;
        }


        private static string EnsureTrailingSeparator(string path)
        {
            string fullPath = Path.GetFullPath(path);

            if (!fullPath.EndsWith(
                Path.DirectorySeparatorChar.ToString(),
                StringComparison.Ordinal))
            {
                fullPath += Path.DirectorySeparatorChar;
            }

            return fullPath;
        }


        private static string QuoteIdentifier(string identifier)
        {
            return "\"" +
                identifier.Replace("\"", "\"\"") +
                "\"";
        }


        private static void AppendSerializedRow(
            StringBuilder builder,
            SqliteDataReader reader)
        {
            for (int index = 0; index < reader.FieldCount; index++)
            {
                AppendSerializedValue(
                    builder,
                    reader.GetValue(index));
            }
        }


        private static void AppendSerializedValue(
            StringBuilder builder,
            object value)
        {
            string serialized =
                value switch
                {
                    DBNull => "<NULL>",
                    byte[] bytes => Convert.ToBase64String(bytes),
                    _ => Convert.ToString(
                        value,
                        CultureInfo.InvariantCulture) ?? string.Empty
                };

            builder
                .Append(serialized.Length)
                .Append(':')
                .Append(serialized)
                .Append('|');
        }


        private static void EnsureComplete(
            LibraryScanResult result)
        {
            if (result.IsComplete)
                return;

            string details =
                string.Join(
                    Environment.NewLine,
                    result.Issues.Select(issue =>
                        issue.FilePath +
                        " — " +
                        issue.Stage +
                        ": " +
                        issue.Message));

            throw new InvalidOperationException(
                "Предварительное сканирование исходной папки " +
                "не завершилось полностью." +
                Environment.NewLine +
                details);
        }


        private static void Ensure(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException(message);
        }


        private static string FormatBytes(long bytes)
        {
            const double oneMegabyte = 1024.0 * 1024.0;
            const double oneGigabyte = oneMegabyte * 1024.0;

            if (bytes >= oneGigabyte)
                return (bytes / oneGigabyte).ToString("0.0") + " ГБ";

            if (bytes >= oneMegabyte)
                return (bytes / oneMegabyte).ToString("0.0") + " МБ";

            return bytes.ToString(
                CultureInfo.InvariantCulture) + " байт";
        }


        private static void DeleteTemporaryDirectory(string path)
        {
            if (!Directory.Exists(path))
                return;

            foreach (string file in Directory.EnumerateFiles(
                path,
                "*",
                SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch
                {
                    // Основная ошибка очистки будет показана ниже.
                }
            }

            foreach (string directory in Directory.EnumerateDirectories(
                path,
                "*",
                SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(
                        directory,
                        FileAttributes.Directory);
                }
                catch
                {
                    // Основная ошибка очистки будет показана ниже.
                }
            }

            Directory.Delete(path, recursive: true);
        }


        private sealed record ProgressSnapshot(
            string Message,
            double? Percentage);


        private sealed class InlineProgress<T> : IProgress<T>
        {
            private readonly Action<T> _report;

            public InlineProgress(Action<T> report)
            {
                _report = report ??
                    throw new ArgumentNullException(nameof(report));
            }

            public void Report(T value)
            {
                _report(value);
            }
        }


        private sealed record FileSnapshot(
            string RelativePath,
            long Length,
            DateTime LastWriteTimeUtc);


        private sealed record RebasedTrackIdentity(
            Guid TrackId,
            string FilePath,
            string PhysicalFileIdentity);
    }
}