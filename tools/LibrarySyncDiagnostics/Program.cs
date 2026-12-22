using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Data.Sqlite;
using playerr.Library;
using System.Windows;

namespace LibrarySyncDiagnostics
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            string temporaryRoot = Path.Combine(
                Path.GetTempPath(),
                "playerr-library-sync-diagnostics-" +
                Guid.NewGuid().ToString("N"));

            var report = new List<string>();
            int passed = 0;
            int failed = 0;
            int skipped = 0;

            try
            {
                Directory.CreateDirectory(temporaryRoot);

                RunTest(
                    "Каскадная перенумерация 2001–2022",
                    () => TestCascadingRenumbering(temporaryRoot),
                    report,
                    ref passed,
                    ref failed,
                    ref skipped);

                RunTest(
                    "Полная синхронизация, повторная проверка и каскадная перенумерация",
                    () => TestSuccessfulSynchronizationAndRenumbering(temporaryRoot),
                    report,
                    ref passed,
                    ref failed,
                    ref skipped);

                RunTest(
                    "Новый физический файл на прежнем пути получает новый TrackId",
                    () => TestReplacementAtSamePath(temporaryRoot),
                    report,
                    ref passed,
                    ref failed,
                    ref skipped);

                RunTest(
                    "Одинаковые физические копии остаются разными треками",
                    () => TestIdenticalCopiesRemainSeparate(temporaryRoot),
                    report,
                    ref passed,
                    ref failed,
                    ref skipped);

                RunTest(
                    "Ошибка синхронизации не меняет рабочую SQLite",
                    () => TestFailedSynchronizationDoesNotChangeDatabase(temporaryRoot),
                    report,
                    ref passed,
                    ref failed,
                    ref skipped);

                RunTest(
                    "Перенаправленная вложенная папка делает сканирование неполным",
                    () => TestReparsePointDirectoryIsReported(temporaryRoot),
                    report,
                    ref passed,
                    ref failed,
                    ref skipped);

                if (failed == 0 && skipped == 0)
                {
                    MessageBoxResult runRealLibraryTest =
                        MessageBox.Show(
                            "Все шесть синтетических проверок прошли успешно." +
                            Environment.NewLine +
                            Environment.NewLine +
                            "Можно запустить дополнительную проверку на полной " +
                            "копии настоящей музыкальной папки и SQLite." +
                            Environment.NewLine +
                            "Оригинальные файлы и рабочая база будут открыты " +
                            "только для чтения. Синхронизация, временная база и " +
                            "резервные копии будут работать исключительно " +
                            "в отдельной временной папке." +
                            Environment.NewLine +
                            Environment.NewLine +
                            "Для проверки потребуется свободное место примерно " +
                            "равное размеру музыкальной папки плюс несколько " +
                            "размеров SQLite. Перед продолжением закрой playerr." +
                            Environment.NewLine +
                            Environment.NewLine +
                            "Запустить полную изолированную проверку?",
                            "Проверка копии настоящей библиотеки",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question);

                    if (runRealLibraryTest == MessageBoxResult.Yes)
                    {
                        string realLibraryDetails = string.Empty;

                        RunTest(
                            "Полная синхронизация копии настоящей библиотеки",
                            () => realLibraryDetails =
                                RealLibraryCopyDiagnostics.Run(),
                            report,
                            ref passed,
                            ref failed,
                            ref skipped);

                        if (!string.IsNullOrWhiteSpace(realLibraryDetails))
                        {
                            report.Add(
                                "  Результат изолированной проверки: " +
                                realLibraryDetails);
                        }
                    }
                    else
                    {
                        skipped++;
                        report.Add(
                            "[ПРОПУЩЕНО] Полная синхронизация копии настоящей " +
                            "библиотеки: запуск отложен пользователем.");
                    }
                }
            }
            catch (Exception exception)
            {
                failed++;
                report.Add(
                    "ОШИБКА запуска диагностики: " +
                    exception.Message);
            }
            finally
            {
                // Закрываем свободные подключения SQLite до удаления
                // временных баз, включая файлы тестовых резервных копий.
                SqliteConnection.ClearAllPools();

                try
                {
                    Directory.Delete(temporaryRoot, recursive: true);
                }
                catch (Exception exception)
                {
                    report.Add(
                        "Предупреждение: временную папку не удалось " +
                        "полностью удалить: " +
                        exception.Message);
                }
            }

            var summary = new StringBuilder();
            summary.AppendLine("Диагностика синхронизации playerr");
            summary.AppendLine();
            summary.AppendLine(
                "Успешно: " + passed +
                "    Ошибки: " + failed +
                "    Пропущено: " + skipped);
            summary.AppendLine();

            foreach (string line in report)
            {
                summary.AppendLine(line);
            }

            summary.AppendLine();
            summary.Append(
                "Проверка использовала только временные файлы и SQLite. " +
                "Музыкальная папка и рабочая база playerr не затрагивались.");

            MessageBox.Show(
                summary.ToString(),
                failed == 0
                    ? "Диагностика завершена"
                    : "В диагностике обнаружены ошибки",
                MessageBoxButton.OK,
                failed == 0
                    ? MessageBoxImage.Information
                    : MessageBoxImage.Warning);

            Environment.ExitCode = failed == 0 ? 0 : 1;
        }


        private static void RunTest(
            string name,
            Action test,
            ICollection<string> report,
            ref int passed,
            ref int failed,
            ref int skipped)
        {
            try
            {
                test();
                passed++;
                report.Add("[УСПЕШНО] " + name);
            }
            catch (DiagnosticSkippedException exception)
            {
                skipped++;
                report.Add("[ПРОПУЩЕНО] " + name + ": " + exception.Message);
            }
            catch (Exception exception)
            {
                failed++;
                report.Add(
                    "[ОШИБКА] " + name + ": " +
                    exception.Message);
            }
        }


        private static void TestCascadingRenumbering(string temporaryRoot)
        {
            string testRoot = CreateTestDirectory(
                temporaryRoot,
                "cascade");

            string musicDirectory =
                Path.Combine(testRoot, "Music");

            Directory.CreateDirectory(musicDirectory);

            for (int number = 2000; number <= 2022; number++)
            {
                string path = Path.Combine(
                    musicDirectory,
                    number + ". Track " + number + ".wav");

                WriteSilentWave(
                    path,
                    sampleSeed: number,
                    sampleCount: 1024);
            }

            LibraryDatabase database =
                CreateDatabase(testRoot);

            var scanner = new LibraryScanner(database);
            var repository = new TrackRepository(database);

            LibraryScanResult firstScan =
                scanner.ScanAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            EnsureComplete(firstScan, "Первое сканирование");

            Ensure(
                firstScan.ScannedCount == 23,
                "Первое сканирование должно обнаружить 23 файла.");

            repository.UpsertMany(
                firstScan.Tracks.Select(item => item.Track));

            IReadOnlyList<TrackRecord> initialTracks =
                repository.GetTracksOrdered(includeCopies: true);

            Ensure(
                initialTracks.Count == 23,
                "В SQLite должны находиться 23 исходные записи.");

            Dictionary<string, TrackRecord> initialByIdentity =
                initialTracks.ToDictionary(
                    track => RequireIdentity(track),
                    StringComparer.OrdinalIgnoreCase);

            TrackRecord removedTrack =
                initialTracks.Single(
                    track => track.FileOrderNumber == 2000);

            Guid removedTrackId = removedTrack.TrackId;

            File.Delete(removedTrack.FilePath);

            // Сначала освобождаем все старые имена, чтобы тест
            // моделировал перенумерацию всей последовательности.
            var temporaryMoves =
                new List<(string TemporaryPath, string FinalPath)>();

            for (int number = 2001; number <= 2022; number++)
            {
                string sourcePath = Path.Combine(
                    musicDirectory,
                    number + ". Track " + number + ".wav");

                string temporaryPath = Path.Combine(
                    musicDirectory,
                    ".renumber-" + number + ".tmp.wav");

                string finalPath = Path.Combine(
                    musicDirectory,
                    (number - 1) + ". Track " + number + ".wav");

                File.Move(sourcePath, temporaryPath);

                temporaryMoves.Add(
                    (temporaryPath, finalPath));
            }

            foreach (var move in temporaryMoves)
            {
                File.Move(
                    move.TemporaryPath,
                    move.FinalPath);
            }

            LibraryScanResult secondScan =
                scanner.ScanAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            EnsureComplete(secondScan, "Сканирование после перенумерации");

            Ensure(
                secondScan.ScannedCount == 22,
                "После удаления первого файла должно остаться 22 композиции.");

            Ensure(
                secondScan.Tracks.All(
                    item => item.Track.TrackId != removedTrackId),
                "TrackId удалённой композиции не должен перейти другому файлу.");

            foreach (LibraryScannedTrack scanned in secondScan.Tracks)
            {
                string identity =
                    RequireIdentity(scanned.Track);

                Ensure(
                    initialByIdentity.TryGetValue(
                        identity,
                        out TrackRecord? previous),
                    "Для обнаруженного физического файла не найдена исходная запись.");

                Ensure(
                    scanned.Track.TrackId == previous!.TrackId,
                    "TrackId физического файла изменился после перенумерации.");

                Ensure(
                    previous.FileOrderNumber.HasValue &&
                    scanned.Track.FileOrderNumber ==
                        previous.FileOrderNumber.Value - 1,
                    "FileOrderNumber должен уменьшиться на единицу у каждого " +
                    "из треков 2001–2022.");

                Ensure(
                    scanned.Track.TrackId != removedTrackId,
                    "Связи удалённого трека не должны перейти другой композиции.");
            }

            // Проверяем не только результат сканера, но и пакетное
            // обновление SQLite при одновременной смене всех путей.
            repository.UpsertMany(
                secondScan.Tracks.Select(item => item.Track));

            Dictionary<Guid, TrackRecord> savedById =
                repository.GetTracksOrdered(includeCopies: true)
                    .ToDictionary(track => track.TrackId);

            foreach (LibraryScannedTrack scanned in secondScan.Tracks)
            {
                Ensure(
                    savedById.TryGetValue(
                        scanned.Track.TrackId,
                        out TrackRecord? saved),
                    "Не удалось найти обновлённый TrackId в SQLite.");

                Ensure(
                    saved!.FileOrderNumber ==
                        scanned.Track.FileOrderNumber,
                    "SQLite сохранила неправильный FileOrderNumber.");

                Ensure(
                    string.Equals(
                        saved.FilePath,
                        scanned.Track.FilePath,
                        StringComparison.OrdinalIgnoreCase),
                    "SQLite сохранила неправильный путь после перенумерации.");
            }

            TrackRecord shiftedFirst =
                secondScan.Tracks.Single(
                    item => item.Track.FileOrderNumber == 2000).Track;

            TrackRecord shiftedLast =
                secondScan.Tracks.Single(
                    item => item.Track.FileOrderNumber == 2021).Track;

            Ensure(
                initialByIdentity[
                    RequireIdentity(shiftedFirst)].FileOrderNumber == 2001,
                "Файл, ставший №2000, должен быть прежним №2001.");

            Ensure(
                initialByIdentity[
                    RequireIdentity(shiftedLast)].FileOrderNumber == 2022,
                "Файл, ставший №2021, должен быть прежним №2022.");
        }


        private static void TestSuccessfulSynchronizationAndRenumbering(
            string temporaryRoot)
        {
            string testRoot = CreateTestDirectory(
                temporaryRoot,
                "successful-sync");

            string musicDirectory =
                Path.Combine(testRoot, "Music");

            Directory.CreateDirectory(musicDirectory);

            const string artist = "Playerr Sync Diagnostics Artist";
            const string album = "Playerr Sync Diagnostics Album";

            // Полный диапазон отражает реальное поведение коллекции:
            // после удаления №2000 все файлы №2001–2022 смещаются на единицу.
            for (int number = 2000; number <= 2022; number++)
            {
                WriteTaggedSilentWave(
                    Path.Combine(
                        musicDirectory,
                        number + ". Track " + number + ".wav"),
                    sampleSeed: number,
                    title: "Diagnostics Track " + number,
                    artist: artist,
                    album: album,
                    trackNumber: (uint)(number - 1999));
            }

            LibraryDatabase database =
                CreateDatabase(testRoot);

            var repository = new TrackRepository(database);
            var synchronizer = new LibrarySynchronizer(
                database,
                Path.Combine(testRoot, "Backups"));

            LibrarySynchronizationResult firstResult =
                synchronizer.SynchronizeAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            Ensure(
                firstResult.Succeeded,
                "Первичная полная синхронизация не завершилась успешно: " +
                (firstResult.ErrorMessage ?? "причина не указана"));

            Ensure(
                firstResult.AddedTrackCount == 23 &&
                firstResult.RemovedTrackCount == 0,
                "Первичная синхронизация должна добавить 23 композиции.");

            DeleteDiagnosticBackup(firstResult);

            IReadOnlyList<TrackRecord> initialTracks =
                repository.GetTracksOrdered(includeCopies: true);

            Ensure(
                initialTracks.Count == 23,
                "После полной синхронизации в SQLite должны быть 23 композиции.");

            var initialByOrder =
                initialTracks.ToDictionary(
                    track => track.FileOrderNumber ??
                        throw new InvalidOperationException(
                            "У тестовой композиции отсутствует FileOrderNumber."));

            TrackRecord removedTrack = initialByOrder[2000];

            // Добавляем пользовательские данные для каждого TrackId.
            // Они должны сохраниться у всех 22 физических файлов,
            // которые переживут удаление №2000.
            var metadataOverrides =
                new TrackMetadataOverrideRepository(database);

            var expectedArtistLinks =
                new Dictionary<Guid, string>();

            var expectedAlbumLinks =
                new Dictionary<Guid, string>();

            var expectedAlbumArtistLinks =
                new Dictionary<Guid, string>();

            var expectedOverrides =
                new Dictionary<Guid, string>();

            var expectedLyrics =
                new Dictionary<Guid, string>();

            foreach (TrackRecord track in initialTracks)
            {
                metadataOverrides.UpsertMany(
                    new[]
                    {
                        new TrackMetadataOverrideRecord
                        {
                            TrackId = track.TrackId,
                            HasTitleOverride = true,
                            TitleOverride =
                                "User title for " +
                                track.FileOrderNumber,
                            AddedUtc = DateTimeOffset.UtcNow,
                            LastUpdatedUtc = DateTimeOffset.UtcNow
                        }
                    });

                InsertDiagnosticLyrics(
                    database,
                    track.TrackId,
                    "Lyrics tied to " + track.TrackId.ToString("D"));

                expectedArtistLinks[track.TrackId] =
                    ReadTrackArtistSignature(
                        database,
                        track.TrackId);

                expectedAlbumLinks[track.TrackId] =
                    ReadAlbumTrackSignature(
                        database,
                        track.TrackId);

                expectedAlbumArtistLinks[track.TrackId] =
                    ReadAlbumArtistSignature(
                        database,
                        track.TrackId);

                expectedOverrides[track.TrackId] =
                    ReadMetadataOverrideSignature(
                        database,
                        track.TrackId);

                expectedLyrics[track.TrackId] =
                    ReadLyricsSignature(
                        database,
                        track.TrackId);

                Ensure(
                    !string.IsNullOrWhiteSpace(
                        expectedArtistLinks[track.TrackId]),
                    "У тестовой композиции отсутствует связь с исполнителем: " +
                    track.FileOrderNumber);

                Ensure(
                    !string.IsNullOrWhiteSpace(
                        expectedAlbumLinks[track.TrackId]),
                    "У тестовой композиции отсутствует связь с альбомом: " +
                    track.FileOrderNumber);
            }

            // После записи пользовательских переопределений первый импорт
            // должен перенести их эффективные значения в Tracks.
            // Это ожидаемое обновление, а не повторная проверка без изменений.
            LibrarySynchronizationResult overridesApplyResult =
                synchronizer.SynchronizeAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            Ensure(
                overridesApplyResult.Succeeded,
                "Применение пользовательских переопределений завершилось ошибкой: " +
                (overridesApplyResult.ErrorMessage ?? "причина не указана"));

            Ensure(
                overridesApplyResult.AddedTrackCount == 0 &&
                overridesApplyResult.UpdatedTrackCount == 23 &&
                overridesApplyResult.RemovedTrackCount == 0,
                "Первое применение переопределений должно обновить 23 существующие композиции. " +
                "Получено: добавлено " +
                overridesApplyResult.AddedTrackCount +
                ", обновлено " +
                overridesApplyResult.UpdatedTrackCount +
                ", удалено " +
                overridesApplyResult.RemovedTrackCount +
                ".");

            DeleteDiagnosticBackup(overridesApplyResult);

            // После применения переопределений следующая проверка уже
            // обязана быть полностью идемпотентной.
            LibrarySynchronizationResult unchangedResult =
                synchronizer.SynchronizeAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            Ensure(
                unchangedResult.Succeeded,
                "Повторная синхронизация без изменений завершилась ошибкой: " +
                (unchangedResult.ErrorMessage ?? "причина не указана"));

            Ensure(
                !unchangedResult.HasChanges &&
                unchangedResult.UnchangedTrackCount == 23,
                "Повторная синхронизация не должна добавлять, обновлять или удалять треки. " +
                "Получено: добавлено " +
                unchangedResult.AddedTrackCount +
                ", обновлено " +
                unchangedResult.UpdatedTrackCount +
                ", удалено " +
                unchangedResult.RemovedTrackCount +
                ", без изменений " +
                unchangedResult.UnchangedTrackCount +
                ".");

            DeleteDiagnosticBackup(unchangedResult);

            File.Delete(removedTrack.FilePath);

            var temporaryMoves =
                new List<(string TemporaryPath, string FinalPath)>();

            for (int number = 2001; number <= 2022; number++)
            {
                string sourcePath = Path.Combine(
                    musicDirectory,
                    number + ". Track " + number + ".wav");

                string temporaryPath = Path.Combine(
                    musicDirectory,
                    ".renumber-" + number + ".tmp.wav");

                string finalPath = Path.Combine(
                    musicDirectory,
                    (number - 1) + ". Track " + number + ".wav");

                File.Move(sourcePath, temporaryPath);
                temporaryMoves.Add((temporaryPath, finalPath));
            }

            // Сначала освобождаем старые имена, затем присваиваем новые.
            foreach (var move in temporaryMoves)
            {
                File.Move(
                    move.TemporaryPath,
                    move.FinalPath);
            }

            LibrarySynchronizationResult renumberResult =
                synchronizer.SynchronizeAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            Ensure(
                renumberResult.Succeeded,
                "Синхронизация после каскадной перенумерации завершилась ошибкой: " +
                (renumberResult.ErrorMessage ?? "причина не указана"));

            Ensure(
                renumberResult.AddedTrackCount == 0 &&
                renumberResult.RemovedTrackCount == 1,
                "После удаления №2000 должен быть удалён один TrackId, " +
                "а новые TrackId создаваться не должны.");

            DeleteDiagnosticBackup(renumberResult);

            IReadOnlyList<TrackRecord> finalTracks =
                repository.GetTracksOrdered(includeCopies: true);

            Ensure(
                finalTracks.Count == 22,
                "После синхронизации должны остаться 22 композиции.");

            var finalByOrder =
                finalTracks.ToDictionary(
                    track => track.FileOrderNumber ??
                        throw new InvalidOperationException(
                            "После синхронизации у композиции пропал FileOrderNumber."));

            for (int oldNumber = 2001; oldNumber <= 2022; oldNumber++)
            {
                TrackRecord previousTrack =
                    initialByOrder[oldNumber];

                TrackRecord currentTrack =
                    finalByOrder[oldNumber - 1];

                Ensure(
                    currentTrack.TrackId == previousTrack.TrackId,
                    "Физический файл, который был №" + oldNumber +
                    ", должен сохранить TrackId после перехода в №" +
                    (oldNumber - 1) + ".");

                Ensure(
                    currentTrack.FileOrderNumber == oldNumber - 1,
                    "FileOrderNumber физического файла №" + oldNumber +
                    " должен стать " + (oldNumber - 1) + ".");

                Guid trackId = previousTrack.TrackId;

                Ensure(
                    ReadTrackArtistSignature(database, trackId) ==
                        expectedArtistLinks[trackId],
                    "Связь с исполнителем изменилась у прежнего трека №" +
                    oldNumber + ".");

                Ensure(
                    ReadAlbumTrackSignature(database, trackId) ==
                        expectedAlbumLinks[trackId],
                    "Связь с альбомом изменилась у прежнего трека №" +
                    oldNumber + ".");

                Ensure(
                    ReadAlbumArtistSignature(database, trackId) ==
                        expectedAlbumArtistLinks[trackId],
                    "Связь альбома с исполнителем изменилась у прежнего трека №" +
                    oldNumber + ".");

                Ensure(
                    ReadMetadataOverrideSignature(database, trackId) ==
                        expectedOverrides[trackId],
                    "Пользовательские переопределения изменились у прежнего трека №" +
                    oldNumber + ".");

                Ensure(
                    ReadLyricsSignature(database, trackId) ==
                        expectedLyrics[trackId],
                    "Текст песни изменился у прежнего трека №" +
                    oldNumber + ".");
            }

            Ensure(
                !finalTracks.Any(
                    track => track.TrackId == removedTrack.TrackId),
                "Удалённый TrackId №2000 должен исчезнуть из SQLite.");

            Ensure(
                ReadTrackArtistSignature(database, removedTrack.TrackId)
                    .Length == 0 &&
                ReadAlbumTrackSignature(database, removedTrack.TrackId)
                    .Length == 0 &&
                ReadMetadataOverrideSignature(database, removedTrack.TrackId)
                    .Length == 0 &&
                ReadLyricsSignature(database, removedTrack.TrackId)
                    .Length == 0,
                "Связи удалённой композиции не должны перейти другим трекам.");
        }


        private static string ReadTrackArtistSignature(
            LibraryDatabase database,
            Guid trackId)
        {
            var values = new List<string>();

            using SqliteConnection connection =
                database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    TrackArtistId,
                    ArtistId,
                    Position,
                    COALESCE(CreditName, '')
                FROM TrackArtists
                WHERE TrackId = $TrackId
                ORDER BY Position, ArtistId;
                """;

            command.Parameters.AddWithValue(
                "$TrackId",
                trackId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            while (reader.Read())
            {
                values.Add(
                    reader.GetString(0) + "|" +
                    reader.GetString(1) + "|" +
                    reader.GetInt32(2).ToString(
                        CultureInfo.InvariantCulture) + "|" +
                    reader.GetString(3));
            }

            return string.Join(";", values);
        }


        private static string ReadAlbumArtistSignature(
            LibraryDatabase database,
            Guid trackId)
        {
            var values = new List<string>();

            using SqliteConnection connection =
                database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    AA.AlbumId,
                    AA.AlbumArtistId,
                    AA.ArtistId,
                    AA.Position,
                    COALESCE(AA.CreditName, '')
                FROM AlbumArtists AA
                WHERE AA.AlbumId IN
                (
                    SELECT AlbumId
                    FROM AlbumTracks
                    WHERE TrackId = $TrackId
                )
                ORDER BY AA.AlbumId, AA.Position;
                """;

            command.Parameters.AddWithValue(
                "$TrackId",
                trackId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            while (reader.Read())
            {
                values.Add(
                    reader.GetString(0) + "|" +
                    reader.GetString(1) + "|" +
                    reader.GetString(2) + "|" +
                    reader.GetInt32(3).ToString(
                        CultureInfo.InvariantCulture) + "|" +
                    reader.GetString(4));
            }

            return string.Join(";", values);
        }


        private static string ReadAlbumTrackSignature(
            LibraryDatabase database,
            Guid trackId)
        {
            var values = new List<string>();

            using SqliteConnection connection =
                database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    AlbumId,
                    AlbumTrackId,
                    COALESCE(DiscNumber, -1),
                    COALESCE(TrackNumber, -1)
                FROM AlbumTracks
                WHERE TrackId = $TrackId
                ORDER BY AlbumId, Position;
                """;

            command.Parameters.AddWithValue(
                "$TrackId",
                trackId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            while (reader.Read())
            {
                values.Add(
                    reader.GetString(0) + "|" +
                    reader.GetString(1) + "|" +
                    reader.GetInt64(2).ToString(
                        CultureInfo.InvariantCulture) + "|" +
                    reader.GetInt64(3).ToString(
                        CultureInfo.InvariantCulture));
            }

            return string.Join(";", values);
        }


        private static string ReadMetadataOverrideSignature(
            LibraryDatabase database,
            Guid trackId)
        {
            TrackMetadataOverrideRecord? record =
                new TrackMetadataOverrideRepository(database)
                    .GetByTrackId(trackId);

            if (record == null)
                return string.Empty;

            return
                record.HasTitleOverride + "|" +
                (record.TitleOverride ?? string.Empty) + "|" +
                record.HasArtistNamesOverride + "|" +
                string.Join("\u001F", record.ArtistNamesOverride) + "|" +
                record.HasAlbumTitleOverride + "|" +
                (record.AlbumTitleOverride ?? string.Empty) + "|" +
                record.HasAlbumArtistNamesOverride + "|" +
                string.Join("\u001F", record.AlbumArtistNamesOverride);
        }


        private static string ReadLyricsSignature(
            LibraryDatabase database,
            Guid trackId)
        {
            var values = new List<string>();

            using SqliteConnection connection =
                database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    LyricsId,
                    Text,
                    Format,
                    COALESCE(LanguageCode, ''),
                    IsPrimary,
                    IsInstrumental,
                    Source,
                    COALESCE(SourceReference, '')
                FROM Lyrics
                WHERE TrackId = $TrackId
                ORDER BY LyricsId;
                """;

            command.Parameters.AddWithValue(
                "$TrackId",
                trackId.ToString("D"));

            using SqliteDataReader reader =
                command.ExecuteReader();

            while (reader.Read())
            {
                values.Add(
                    reader.GetString(0) + "|" +
                    reader.GetString(1) + "|" +
                    reader.GetInt32(2).ToString(
                        CultureInfo.InvariantCulture) + "|" +
                    reader.GetString(3) + "|" +
                    reader.GetInt32(4).ToString(
                        CultureInfo.InvariantCulture) + "|" +
                    reader.GetInt32(5).ToString(
                        CultureInfo.InvariantCulture) + "|" +
                    reader.GetInt32(6).ToString(
                        CultureInfo.InvariantCulture) + "|" +
                    reader.GetString(7));
            }

            return string.Join(";", values);
        }


        private static void InsertDiagnosticLyrics(
            LibraryDatabase database,
            Guid trackId,
            string lyricsText)
        {
            using SqliteConnection connection =
                database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                INSERT INTO Lyrics
                (
                    LyricsId,
                    TrackId,
                    Text,
                    Format,
                    LanguageCode,
                    IsPrimary,
                    IsInstrumental,
                    Source,
                    SourceReference,
                    AddedUtc,
                    LastUpdatedUtc
                )
                VALUES
                (
                    $LyricsId,
                    $TrackId,
                    $Text,
                    0,
                    'en',
                    1,
                    0,
                    0,
                    NULL,
                    $AddedUtc,
                    NULL
                );
                """;

            command.Parameters.AddWithValue(
                "$LyricsId",
                Guid.NewGuid().ToString("D"));

            command.Parameters.AddWithValue(
                "$TrackId",
                trackId.ToString("D"));

            command.Parameters.AddWithValue(
                "$Text",
                lyricsText);

            command.Parameters.AddWithValue(
                "$AddedUtc",
                DateTimeOffset.UtcNow.ToString(
                    "O",
                    CultureInfo.InvariantCulture));

            command.ExecuteNonQuery();
        }


        private static int ReadAlbumTrackCount(
            LibraryDatabase database,
            Guid trackId)
        {
            using SqliteConnection connection =
                database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT COUNT(*)
                FROM AlbumTracks
                WHERE TrackId = $TrackId;
                """;

            command.Parameters.AddWithValue(
                "$TrackId",
                trackId.ToString("D"));

            return Convert.ToInt32(
                command.ExecuteScalar(),
                CultureInfo.InvariantCulture);
        }


        private static void DeleteDiagnosticBackup(
            LibrarySynchronizationResult result)
        {
            if (string.IsNullOrWhiteSpace(result.BackupPath) ||
                !File.Exists(result.BackupPath))
            {
                return;
            }

            File.Delete(result.BackupPath);
        }


        private static void TestReplacementAtSamePath(string temporaryRoot)
        {
            string testRoot = CreateTestDirectory(
                temporaryRoot,
                "replacement");

            string musicDirectory =
                Path.Combine(testRoot, "Music");

            Directory.CreateDirectory(musicDirectory);

            string filePath =
                Path.Combine(musicDirectory, "2000. Original.wav");

            WriteSilentWave(
                filePath,
                sampleSeed: 11,
                sampleCount: 1024);

            LibraryDatabase database =
                CreateDatabase(testRoot);

            var scanner = new LibraryScanner(database);
            var repository = new TrackRepository(database);

            LibraryScanResult firstScan =
                scanner.ScanAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            EnsureComplete(firstScan, "Первое сканирование замены");

            repository.UpsertMany(
                firstScan.Tracks.Select(item => item.Track));

            TrackRecord oldTrack =
                repository.GetTracksOrdered(includeCopies: true).Single();

            File.Delete(filePath);
            Thread.Sleep(30);

            WriteSilentWave(
                filePath,
                sampleSeed: 29,
                sampleCount: 2048);

            LibraryScanResult secondScan =
                scanner.ScanAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            EnsureComplete(secondScan, "Сканирование нового файла на старом пути");

            TrackRecord newTrack =
                secondScan.Tracks.Single().Track;

            Ensure(
                newTrack.TrackId != oldTrack.TrackId,
                "Новый физический файл не должен наследовать прежний TrackId.");

            Ensure(
                !string.Equals(
                    newTrack.PhysicalFileIdentity,
                    oldTrack.PhysicalFileIdentity,
                    StringComparison.OrdinalIgnoreCase),
                "Физический идентификатор нового файла должен отличаться.");

            Ensure(
                secondScan.Tracks.Single().IsNew,
                "Новый физический файл должен определяться как новая композиция.");
        }


        private static void TestIdenticalCopiesRemainSeparate(string temporaryRoot)
        {
            string testRoot = CreateTestDirectory(
                temporaryRoot,
                "copies");

            string musicDirectory =
                Path.Combine(testRoot, "Music");

            Directory.CreateDirectory(musicDirectory);

            string firstPath =
                Path.Combine(musicDirectory, "10. Copy A.wav");

            string secondPath =
                Path.Combine(musicDirectory, "11. Copy B.wav");

            WriteSilentWave(
                firstPath,
                sampleSeed: 77,
                sampleCount: 1024);

            File.Copy(firstPath, secondPath);

            LibraryDatabase database =
                CreateDatabase(testRoot);

            LibraryScanResult scan =
                new LibraryScanner(database)
                    .ScanAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            EnsureComplete(scan, "Сканирование одинаковых копий");

            Ensure(
                scan.ScannedCount == 2,
                "Обе физические копии должны быть обнаружены.");

            TrackRecord first = scan.Tracks[0].Track;
            TrackRecord second = scan.Tracks[1].Track;

            Ensure(
                first.TrackId != second.TrackId,
                "Одинаковое содержимое не должно объединять TrackId.");

            Ensure(
                !string.Equals(
                    first.PhysicalFileIdentity,
                    second.PhysicalFileIdentity,
                    StringComparison.OrdinalIgnoreCase),
                "Разные физические файлы должны иметь разные физические ID.");

            Ensure(
                string.Equals(
                    first.ContentHashSha256,
                    second.ContentHashSha256,
                    StringComparison.OrdinalIgnoreCase),
                "Контрольные копии должны иметь одинаковый SHA-256.");
        }


        private static void TestFailedSynchronizationDoesNotChangeDatabase(
            string temporaryRoot)
        {
            string testRoot = CreateTestDirectory(
                temporaryRoot,
                "atomic-failure");

            string musicDirectory =
                Path.Combine(testRoot, "Music");

            Directory.CreateDirectory(musicDirectory);

            WriteSilentWave(
                Path.Combine(musicDirectory, "100. Valid.wav"),
                sampleSeed: 101,
                sampleCount: 1024);

            LibraryDatabase database =
                CreateDatabase(testRoot);

            var scanner = new LibraryScanner(database);
            var repository = new TrackRepository(database);

            LibraryScanResult initialScan =
                scanner.ScanAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            EnsureComplete(initialScan, "Подготовительное сканирование");

            repository.UpsertMany(
                initialScan.Tracks.Select(item => item.Track));

            string[] before =
                CreateDatabaseSnapshot(database);

            // Файл имеет поддерживаемое расширение, но повреждённое
            // содержимое. Проверка должна завершиться ошибкой и не
            // менять даже уже существующие записи SQLite.
            File.WriteAllBytes(
                Path.Combine(musicDirectory, "101. Broken.wav"),
                Encoding.ASCII.GetBytes("not a valid WAV file"));

            LibrarySynchronizationResult result =
                new LibrarySynchronizer(
                    database,
                    Path.Combine(testRoot, "Backups"))
                    .SynchronizeAsync(musicDirectory)
                    .GetAwaiter()
                    .GetResult();

            Ensure(
                !result.Succeeded,
                "Синхронизация повреждённого файла должна завершиться ошибкой.");

            Ensure(
                !result.WasCancelled,
                "Эта проверка должна завершиться ошибкой, а не отменой.");

            string[] after =
                CreateDatabaseSnapshot(database);

            Ensure(
                before.SequenceEqual(after, StringComparer.Ordinal),
                "После ошибки синхронизации содержимое таблицы Tracks изменилось.");
        }


        private static void TestReparsePointDirectoryIsReported(
            string temporaryRoot)
        {
            string testRoot = CreateTestDirectory(
                temporaryRoot,
                "reparse-point");

            string musicDirectory =
                Path.Combine(testRoot, "Music");

            string targetDirectory =
                Path.Combine(testRoot, "Target");

            string linkDirectory =
                Path.Combine(musicDirectory, "LinkedFolder");

            string linkedRoot =
                Path.Combine(testRoot, "MusicRootLink");

            Directory.CreateDirectory(musicDirectory);
            Directory.CreateDirectory(targetDirectory);

            try
            {
                CreateDirectoryJunction(
                    linkDirectory,
                    targetDirectory);

                LibraryFileDiscoveryResult discovery =
                    new LibraryFileDiscovery().Discover(musicDirectory);

                Ensure(
                    discovery.Errors.Any(
                        error => string.Equals(
                            Path.GetFullPath(error.Path),
                            Path.GetFullPath(linkDirectory),
                            StringComparison.OrdinalIgnoreCase)),
                    "Перенаправленная вложенная папка не попала в список ошибок.");

                CreateDirectoryJunction(
                    linkedRoot,
                    targetDirectory);

                LibraryFileDiscoveryResult rootDiscovery =
                    new LibraryFileDiscovery().Discover(linkedRoot);

                Ensure(
                    rootDiscovery.Errors.Any(
                        error => string.Equals(
                            Path.GetFullPath(error.Path),
                            Path.GetFullPath(linkedRoot),
                            StringComparison.OrdinalIgnoreCase)),
                    "Перенаправленная корневая папка не попала в список ошибок.");
            }
            finally
            {
                // Junction удаляется как отдельная точка перенаправления.
                // Содержимое целевой папки не обходится и не удаляется.
                DeleteDirectoryJunctionIfPresent(linkedRoot);
                DeleteDirectoryJunctionIfPresent(linkDirectory);
            }
        }


        private static void DeleteDirectoryJunctionIfPresent(
            string junctionPath)
        {
            FileAttributes attributes;

            try
            {
                attributes =
                    File.GetAttributes(junctionPath);
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }

            if ((attributes & FileAttributes.ReparsePoint) == 0)
            {
                throw new InvalidOperationException(
                    "Отказ от удаления пути, который не является " +
                    "перенаправлением каталога: " +
                    junctionPath);
            }

            // Не используем recursive: true. Удаляется только junction,
            // а не целевой каталог.
            Directory.Delete(junctionPath);
        }


        private static void CreateDirectoryJunction(
            string junctionPath,
            string targetPath)
        {
            // Обычные Windows junction (точки соединения каталогов)
            // также имеют атрибут ReparsePoint, но их создание не требует
            // привилегии создания символических ссылок.
            var startInfo = new ProcessStartInfo
            {
                FileName =
                    Environment.GetEnvironmentVariable("ComSpec") ??
                    "cmd.exe",

                Arguments =
                    "/d /c mklink /J \"" +
                    junctionPath +
                    "\" \"" +
                    targetPath +
                    "\"",

                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            Process? process;

            try
            {
                process = Process.Start(startInfo);
            }
            catch (Exception exception)
            {
                throw new DiagnosticSkippedException(
                    "Не удалось запустить Windows mklink для создания " +
                    "тестовой junction: " +
                    exception.Message);
            }

            if (process == null)
            {
                throw new DiagnosticSkippedException(
                    "Windows не запустила команду создания тестовой junction.");
            }

            using (process)
            {
                string standardOutput =
                    process.StandardOutput.ReadToEnd();

                string standardError =
                    process.StandardError.ReadToEnd();

                process.WaitForExit();

                if (process.ExitCode != 0 ||
                    !Directory.Exists(junctionPath))
                {
                    string details =
                        string.Join(
                            Environment.NewLine,
                            new[] { standardOutput, standardError }
                                .Where(value =>
                                    !string.IsNullOrWhiteSpace(value)));

                    throw new DiagnosticSkippedException(
                        "Windows не разрешила создать тестовую junction." +
                        (string.IsNullOrWhiteSpace(details)
                            ? string.Empty
                            : Environment.NewLine + details));
                }
            }
        }


        private static string[] CreateDatabaseSnapshot(
            LibraryDatabase database)
        {
            database.Initialize();

            var snapshots = new List<string>();

            using SqliteConnection connection =
                database.OpenConnection();

            var tableNames = new List<string>();

            using (SqliteCommand tablesCommand =
                connection.CreateCommand())
            {
                tablesCommand.CommandText =
                    """
                    SELECT name
                    FROM sqlite_master
                    WHERE type = 'table'
                      AND name NOT LIKE 'sqlite_%'
                    ORDER BY name;
                    """;

                using SqliteDataReader tablesReader =
                    tablesCommand.ExecuteReader();

                while (tablesReader.Read())
                {
                    tableNames.Add(tablesReader.GetString(0));
                }
            }

            foreach (string tableName in tableNames)
            {
                string quotedTable =
                    QuoteSqliteIdentifier(tableName);

                var columns = new List<string>();

                using (SqliteCommand columnsCommand =
                    connection.CreateCommand())
                {
                    columnsCommand.CommandText =
                        "PRAGMA table_info(" +
                        quotedTable +
                        ");";

                    using SqliteDataReader columnsReader =
                        columnsCommand.ExecuteReader();

                    while (columnsReader.Read())
                    {
                        columns.Add(columnsReader.GetString(1));
                    }
                }

                string orderBy =
                    columns.Count == 0
                        ? string.Empty
                        : " ORDER BY " +
                          string.Join(
                              ", ",
                              columns.Select(QuoteSqliteIdentifier));

                using SqliteCommand rowsCommand =
                    connection.CreateCommand();

                rowsCommand.CommandText =
                    "SELECT * FROM " +
                    quotedTable +
                    orderBy +
                    ";";

                using SqliteDataReader rowsReader =
                    rowsCommand.ExecuteReader();

                var tableSnapshot = new StringBuilder();
                tableSnapshot.Append(tableName.Length)
                    .Append(':')
                    .Append(tableName)
                    .Append('|');

                while (rowsReader.Read())
                {
                    for (int i = 0; i < rowsReader.FieldCount; i++)
                    {
                        object value = rowsReader.GetValue(i);

                        string serialized =
                            value switch
                            {
                                DBNull => "<NULL>",
                                byte[] bytes =>
                                    Convert.ToBase64String(bytes),
                                _ =>
                                    Convert.ToString(
                                        value,
                                        CultureInfo.InvariantCulture) ??
                                    string.Empty
                            };

                        tableSnapshot
                            .Append(serialized.Length)
                            .Append(':')
                            .Append(serialized)
                            .Append('|');
                    }

                    tableSnapshot.AppendLine();
                }

                snapshots.Add(tableSnapshot.ToString());
            }

            return snapshots.ToArray();
        }


        private static string QuoteSqliteIdentifier(string identifier)
        {
            return "\"" +
                identifier.Replace("\"", "\"\"") +
                "\"";
        }


        private static LibraryDatabase CreateDatabase(string testRoot)
        {
            var database = new LibraryDatabase(
                Path.Combine(testRoot, "test-library.sqlite3"));

            database.Initialize();

            return database;
        }


        private static string CreateTestDirectory(
            string temporaryRoot,
            string name)
        {
            string path = Path.Combine(temporaryRoot, name);
            Directory.CreateDirectory(path);
            return path;
        }


        private static string RequireIdentity(TrackRecord track)
        {
            if (string.IsNullOrWhiteSpace(track.PhysicalFileIdentity))
            {
                throw new InvalidOperationException(
                    "У композиции отсутствует физический идентификатор: " +
                    track.FilePath);
            }

            return track.PhysicalFileIdentity;
        }


        private static void EnsureComplete(
            LibraryScanResult result,
            string operation)
        {
            if (result.IsComplete)
                return;

            string details = string.Join(
                Environment.NewLine,
                result.Issues.Take(8).Select(issue =>
                    issue.FilePath + " — " +
                    issue.Stage + ": " +
                    issue.Message));

            throw new InvalidOperationException(
                operation + " не завершилось полностью." +
                Environment.NewLine +
                details);
        }


        private static void Ensure(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException(message);
        }


        private static void WriteSilentWave(
            string path,
            int sampleSeed,
            int sampleCount)
        {
            const ushort channels = 1;
            const uint sampleRate = 8000;
            const ushort bitsPerSample = 16;
            const ushort blockAlign =
                channels * bitsPerSample / 8;

            uint dataSize =
                checked((uint)(sampleCount * blockAlign));

            using var stream = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None);

            using var writer = new BinaryWriter(
                stream,
                Encoding.ASCII,
                leaveOpen: false);

            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36U + dataSize);
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));

            writer.Write(Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16U);
            writer.Write((ushort)1);
            writer.Write(channels);
            writer.Write(sampleRate);
            writer.Write(sampleRate * blockAlign);
            writer.Write(blockAlign);
            writer.Write(bitsPerSample);

            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(dataSize);

            for (int i = 0; i < sampleCount; i++)
            {
                int value =
                    ((sampleSeed * 7919) + (i * 97)) % 30001;

                writer.Write((short)(value - 15000));
            }
        }


        private static void WriteTaggedSilentWave(
            string path,
            int sampleSeed,
            string title,
            string artist,
            string album,
            uint trackNumber)
        {
            WriteSilentWave(
                path,
                sampleSeed,
                sampleCount: 1024);

            using TagLib.File mediaFile =
                TagLib.File.Create(path);

            if (mediaFile.GetTag(
                    TagLib.TagTypes.Id3v2,
                    create: true) is not TagLib.Id3v2.Tag id3Tag)
            {
                throw new InvalidOperationException(
                    "TagLibSharp не смог создать ID3v2-теги для тестового WAV.");
            }

            id3Tag.Title = title;
            id3Tag.Performers = new[] { artist };
            id3Tag.AlbumArtists = new[] { artist };
            id3Tag.Album = album;
            id3Tag.Track = trackNumber;
            id3Tag.Year = 2024;

            mediaFile.Save();

            AudioTagReadResult readBack =
                new AudioTagReader().Read(path);

            Ensure(
                string.Equals(
                    readBack.Title,
                    title,
                    StringComparison.Ordinal),
                "TagLibSharp не вернул записанное название тестовой композиции.");

            Ensure(
                readBack.ArtistNames.Contains(
                    artist,
                    StringComparer.OrdinalIgnoreCase),
                "TagLibSharp не вернул исполнителя тестовой композиции.");

            Ensure(
                readBack.AlbumArtistNames.Contains(
                    artist,
                    StringComparer.OrdinalIgnoreCase),
                "TagLibSharp не вернул исполнителя альбома.");

            Ensure(
                string.Equals(
                    readBack.AlbumTitle,
                    album,
                    StringComparison.Ordinal),
                "TagLibSharp не вернул название тестового альбома.");
        }


        private sealed class DiagnosticSkippedException : Exception
        {
            public DiagnosticSkippedException(string message)
                : base(message)
            {
            }
        }
    }
}
