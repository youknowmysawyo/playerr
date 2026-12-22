using System;
using System.Collections.Generic;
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
                new LibrarySynchronizer(database)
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
                CreateDatabaseSnapshot(repository);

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

            Directory.CreateDirectory(musicDirectory);
            Directory.CreateDirectory(targetDirectory);

            try
            {
                Directory.CreateSymbolicLink(
                    linkDirectory,
                    targetDirectory);
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException ||
                exception is IOException ||
                exception is PlatformNotSupportedException ||
                exception is NotSupportedException)
            {
                throw new DiagnosticSkippedException(
                    "Windows не разрешила создать тестовую символическую ссылку: " +
                    exception.Message);
            }

            LibraryFileDiscoveryResult discovery =
                new LibraryFileDiscovery().Discover(musicDirectory);

            Ensure(
                discovery.Errors.Any(
                    error => string.Equals(
                        Path.GetFullPath(error.Path),
                        Path.GetFullPath(linkDirectory),
                        StringComparison.OrdinalIgnoreCase)),
                "Перенаправленная вложенная папка не попала в список ошибок.");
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


        private sealed class DiagnosticSkippedException : Exception
        {
            public DiagnosticSkippedException(string message)
                : base(message)
            {
            }
        }
    }
}
