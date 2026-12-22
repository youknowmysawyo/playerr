
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace playerr.Library
{
    /// <summary>
    /// Представляет одну композицию, обнаруженную сканером.
    ///
    /// TrackRecord содержит подготовленные метаданные.
    /// Признаки ниже показывают, откуда получены данные
    /// и использовался ли ранее сохранённый SHA-256.
    /// </summary>
    public sealed class LibraryScannedTrack
    {
        public TrackRecord Track { get; }

        public bool IsNew { get; }

        public bool TagsReadSuccessfully { get; }

        public bool ContentHashWasReused { get; }

        public bool ContentHashWasCalculated { get; }

        internal LibraryScannedTrack(
            TrackRecord track,
            bool isNew,
            bool tagsReadSuccessfully,
            bool contentHashWasReused,
            bool contentHashWasCalculated)
        {
            Track = track;
            IsNew = isNew;
            TagsReadSuccessfully = tagsReadSuccessfully;
            ContentHashWasReused = contentHashWasReused;
            ContentHashWasCalculated = contentHashWasCalculated;
        }
    }


    /// <summary>
    /// Описывает ошибку, возникшую на определённом этапе сканирования.
    /// </summary>
    public sealed class LibraryScanIssue
    {
        public string FilePath { get; }

        public string Stage { get; }

        public string Message { get; }

        internal LibraryScanIssue(
            string filePath,
            string stage,
            string message)
        {
            FilePath = filePath;
            Stage = stage;
            Message = message;
        }
    }


    /// <summary>
    /// Информация о текущем ходе сканирования.
    /// </summary>
    public sealed class LibraryScanProgress
    {
        public int CompletedFiles { get; }

        public int TotalFiles { get; }

        public string? CurrentFilePath { get; }

        public double Percentage =>
            TotalFiles == 0
                ? 100.0
                : CompletedFiles * 100.0 / TotalFiles;

        internal LibraryScanProgress(
            int completedFiles,
            int totalFiles,
            string? currentFilePath)
        {
            CompletedFiles = completedFiles;
            TotalFiles = totalFiles;
            CurrentFilePath = currentFilePath;
        }
    }


    /// <summary>
    /// Содержит результат предварительного сканирования библиотеки.
    ///
    /// Все найденные композиции представлены отдельно.
    /// Одинаковое содержимое файлов не объединяется.
    ///
    /// Ошибки отдельных файлов доступны в Issues.
    /// </summary>
    public sealed class LibraryScanResult
    {
        public string RootDirectory { get; }

        public DateTimeOffset StartedUtc { get; }

        public DateTimeOffset CompletedUtc { get; }

        public int DiscoveredCount { get; }

        public int ScannedCount => Tracks.Count;

        /// <summary>
        /// Показывает, завершено ли сканирование полностью.
        ///
        /// Очистка отсутствующих записей SQLite разрешена
        /// только при IsComplete == true.
        ///
        /// Любая ошибка обнаружения или обработки файлов
        /// делает результат неполным.
        /// </summary>
        public bool IsComplete =>
            Issues.Count == 0 &&
            ScannedCount == DiscoveredCount;

        public int NewTrackCount =>
            Tracks.Count(track => track.IsNew);

        public int ExistingTrackCount =>
            Tracks.Count(track => !track.IsNew);

        public int ContentHashReusedCount =>
            Tracks.Count(track => track.ContentHashWasReused);

        public int ContentHashCalculatedCount =>
            Tracks.Count(track => track.ContentHashWasCalculated);

        public int TagReadFailureCount =>
            Issues.Count(issue => issue.Stage == "Чтение тегов");

        public int HashFailureCount =>
            Issues.Count(issue => issue.Stage == "SHA-256");

        public int FailedFileCount =>
            Issues.Select(issue => issue.FilePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

        public IReadOnlyList<LibraryScannedTrack> Tracks { get; }

        public IReadOnlyList<LibraryScanIssue> Issues { get; }

        internal LibraryScanResult(
            string rootDirectory,
            DateTimeOffset startedUtc,
            DateTimeOffset completedUtc,
            int discoveredCount,
            IReadOnlyList<LibraryScannedTrack> tracks,
            IReadOnlyList<LibraryScanIssue> issues)
        {
            RootDirectory = rootDirectory;
            StartedUtc = startedUtc;
            CompletedUtc = completedUtc;
            DiscoveredCount = discoveredCount;
            Tracks = tracks;
            Issues = issues;
        }
    }


    /// <summary>
    /// Объединяет обнаружение музыкальных файлов,
    /// чтение тегов, разбор имён и вычисление SHA-256.
    ///
    /// Предварительное сканирование выполняется без изменения
    /// существующих записей SQLite.
    ///
    /// Существующая база читается только для:
    /// - сохранения TrackId уже известных физических файлов;
    /// - получения прежних файловых характеристик;
    /// - повторного использования неизменившихся хешей.
    ///
    /// Все новые и обновлённые TrackRecord возвращаются
    /// в LibraryScanResult и пока не сохраняются в базу.
    ///
    /// Отсутствующие в выбранной папке записи не удаляются
    /// и не помечаются недоступными.
    /// </summary>
    public sealed class LibraryScanner
    {
        private readonly LibraryDatabase _database;

        private readonly TrackRepository _trackRepository;

        private readonly LibraryFileDiscovery _fileDiscovery;

        private readonly AudioTagReader _tagReader;

        private readonly AudioFileNameParser _fileNameParser;

        private readonly TrackContentHasher _contentHasher;


        // ------------------------------------------------------------
        // КОНСТРУКТОР
        // ------------------------------------------------------------

        public LibraryScanner(LibraryDatabase database)
        {
            _database = database ??
                throw new ArgumentNullException(nameof(database));

            _trackRepository =
                new TrackRepository(_database);

            _fileDiscovery =
                new LibraryFileDiscovery();

            _tagReader =
                new AudioTagReader();

            _fileNameParser =
                new AudioFileNameParser();

            _contentHasher =
                new TrackContentHasher();
        }


        // ------------------------------------------------------------
        // АСИНХРОННЫЙ ЗАПУСК
        // ------------------------------------------------------------

        /// <summary>
        /// Выполняет предварительное сканирование выбранной папки.
        ///
        /// recursive = true:
        /// обходит все вложенные каталоги.
        ///
        /// cancellationToken позволяет отменить операцию.
        ///
        /// progress сообщает количество обработанных файлов.
        ///
        /// Вся синхронная файловая работа выполняется
        /// в фоновом рабочем процессе.
        ///
        /// SQLite используется только для чтения существующих
        /// записей. Новые TrackRecord не сохраняются.
        /// </summary>
        public Task<LibraryScanResult> ScanAsync(
            string rootDirectory,
            bool recursive = true,
            CancellationToken cancellationToken = default,
            IProgress<LibraryScanProgress>? progress = null)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException(
                    "Путь к папке библиотеки не может быть пустым.",
                    nameof(rootDirectory));
            }

            return Task.Run(
                () => ScanCoreAsync(
                    rootDirectory,
                    recursive,
                    cancellationToken,
                    progress),
                cancellationToken);
        }


        // ------------------------------------------------------------
        // ОСНОВНОЙ ПРОЦЕСС СКАНИРОВАНИЯ
        // ------------------------------------------------------------

        private async Task<LibraryScanResult> ScanCoreAsync(
            string rootDirectory,
            bool recursive,
            CancellationToken cancellationToken,
            IProgress<LibraryScanProgress>? progress)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string normalizedRoot =
                Path.GetFullPath(rootDirectory);

            // Корневая папка должна существовать.
            // Если она недоступна или отсутствует,
            // сканирование не должно возвращать пустой результат.

            if (!Directory.Exists(normalizedRoot))
            {
                throw new DirectoryNotFoundException(
                    "Папка музыкальной библиотеки не найдена " +
                    "или недоступна:\n" +
                    normalizedRoot);
            }

            DateTimeOffset startedUtc =
                DateTimeOffset.UtcNow;


            // --------------------------------------------------------
            // 1. ОБНАРУЖЕНИЕ МУЗЫКАЛЬНЫХ ФАЙЛОВ
            // --------------------------------------------------------

            LibraryFileDiscoveryResult discoveryResult =
                _fileDiscovery.Discover(
                    normalizedRoot,
                    recursive,
                    cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            var issues =
                new List<LibraryScanIssue>();

            foreach (LibraryFileDiscoveryError error
                in discoveryResult.Errors)
            {
                issues.Add(
                    new LibraryScanIssue(
                        error.Path,
                        "Обнаружение",
                        error.Message));
            }


            // --------------------------------------------------------
            // 2. ЧТЕНИЕ УЖЕ СОХРАНЁННЫХ ЗАПИСЕЙ
            // --------------------------------------------------------

            // Используем все физические записи.
            // includeCopies обязательно true:
            // одинаковые файлы должны сохранять независимые TrackId.

            IReadOnlyList<TrackRecord> existingTracks =
                _trackRepository.GetTracksOrdered(
                    includeCopies: true);

            var existingByPath =
                new Dictionary<string, TrackRecord>(
                    StringComparer.OrdinalIgnoreCase);

            var existingByIdentity =
                new Dictionary<string, TrackRecord>(
                    StringComparer.OrdinalIgnoreCase);

            // До схемы v8 у старых записей ещё нет физического ID.
            // Их прежний SHA-256 позволяет восстановить TrackId после
            // массового сдвига имён файлов, но только при единственном
            // совпадении во всей старой библиотеке.
            var existingLegacyByHash =
                new Dictionary<string, List<TrackRecord>>(
                    StringComparer.OrdinalIgnoreCase);

            foreach (TrackRecord existingTrack in existingTracks)
            {
                string key =
                    NormalizePath(existingTrack.FilePath);

                existingByPath[key] = existingTrack;

                if (string.IsNullOrWhiteSpace(
                    existingTrack.PhysicalFileIdentity))
                {
                    if (!string.IsNullOrWhiteSpace(
                        existingTrack.ContentHashSha256))
                    {
                        string legacyHash =
                            existingTrack.ContentHashSha256.Trim();

                        if (!existingLegacyByHash.TryGetValue(
                            legacyHash,
                            out List<TrackRecord>? legacyMatches))
                        {
                            legacyMatches = new List<TrackRecord>();
                            existingLegacyByHash.Add(
                                legacyHash,
                                legacyMatches);
                        }

                        legacyMatches.Add(existingTrack);
                    }

                    continue;
                }

                if (!existingByIdentity.TryAdd(
                    existingTrack.PhysicalFileIdentity,
                    existingTrack))
                {
                    issues.Add(
                        new LibraryScanIssue(
                            existingTrack.FilePath,
                            "Сопоставление физических файлов",
                            "Один физический идентификатор уже принадлежит " +
                            "нескольким записям SQLite. Синхронизация небезопасна."));
                }
            }

            var discoveredIdentities =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            var matchedTrackIds =
                new HashSet<Guid>();


            // --------------------------------------------------------
            // 3. ПОДГОТОВКА РЕЗУЛЬТАТОВ
            // --------------------------------------------------------

            var scannedTracks =
                new List<LibraryScannedTrack>(
                    discoveryResult.Files.Count);

            int totalFiles =
                discoveryResult.Files.Count;

            int completedFiles = 0;

            DateTimeOffset scanTimeUtc =
                DateTimeOffset.UtcNow;

            progress?.Report(
                new LibraryScanProgress(
                    0,
                    totalFiles,
                    null));


            // --------------------------------------------------------
            // 4. ОБРАБОТКА КАЖДОГО ФИЗИЧЕСКОГО ФАЙЛА
            // --------------------------------------------------------

            foreach (DiscoveredAudioFile discovered
                in discoveryResult.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string filePath =
                    discovered.FilePath;

                var fileIssues =
                    new List<string>();

                string pathKey =
                    NormalizePath(filePath);

                if (!discoveredIdentities.Add(
                    discovered.PhysicalFileIdentity))
                {
                    AddIssue(
                        issues,
                        fileIssues,
                        filePath,
                        "Сопоставление физических файлов",
                        "Один физический файл обнаружен по нескольким путям. " +
                        "Нельзя безопасно определить отдельные TrackId.");

                    completedFiles++;

                    progress?.Report(
                        new LibraryScanProgress(
                            completedFiles,
                            totalFiles,
                            filePath));

                    continue;
                }

                TrackRecord? existingTrack = null;

                // Сначала ищем физическую идентичность. Она сохраняется
                // при переименовании и изменении числового префикса файла.
                if (existingByIdentity.TryGetValue(
                    discovered.PhysicalFileIdentity,
                    out TrackRecord? identityMatch))
                {
                    existingTrack = identityMatch;
                }
                // Для записей старых версий БД идентичность ещё неизвестна.
                // Только при совпадении прежнего пути разрешаем однократное
                // безопасное заполнение нового поля идентичности.
                else if (existingByPath.TryGetValue(
                    pathKey,
                    out TrackRecord? pathMatch) &&
                    string.IsNullOrWhiteSpace(
                        pathMatch.PhysicalFileIdentity))
                {
                    existingTrack = pathMatch;
                }

                bool isNew =
                    existingTrack == null;

                bool hasLegacyPathMatch =
                    existingTrack != null &&
                    string.IsNullOrWhiteSpace(
                        existingTrack.PhysicalFileIdentity);


                // ----------------------------------------------------
                // 4.1. ПРОВЕРКА ФАЙЛА ПЕРЕД ЧТЕНИЕМ
                // ----------------------------------------------------

                if (!MatchesDiscoveredSnapshot(discovered))
                {
                    AddIssue(
                        issues,
                        fileIssues,
                        filePath,
                        "Проверка файла",
                        "Файл исчез, стал недоступен или изменился " +
                        "после обнаружения. Запись пропущена.");

                    completedFiles++;

                    progress?.Report(
                        new LibraryScanProgress(
                            completedFiles,
                            totalFiles,
                            filePath));

                    continue;
                }


                // ----------------------------------------------------
                // 4.2. ЧТЕНИЕ ТЕГОВ
                // ----------------------------------------------------

                AudioTagReadResult? tagResult = null;

                bool tagsReadSuccessfully = false;

                try
                {
                    tagResult =
                        _tagReader.Read(filePath);

                    tagsReadSuccessfully = true;
                }
                catch (Exception exception)
                {
                    AddIssue(
                        issues,
                        fileIssues,
                        filePath,
                        "Чтение тегов",
                        exception.Message);
                }


                cancellationToken.ThrowIfCancellationRequested();


                // ----------------------------------------------------
                // 4.3. ПОВТОРНАЯ ПРОВЕРКА СОСТОЯНИЯ ФАЙЛА
                // ----------------------------------------------------

                if (!MatchesDiscoveredSnapshot(discovered))
                {
                    AddIssue(
                        issues,
                        fileIssues,
                        filePath,
                        "Проверка файла",
                        "Файл изменился во время чтения тегов. " +
                        "Результат чтения пропущен.");

                    completedFiles++;

                    progress?.Report(
                        new LibraryScanProgress(
                            completedFiles,
                            totalFiles,
                            filePath));

                    continue;
                }


                // ----------------------------------------------------
                // 4.4. ПРОВЕРКА ВОЗМОЖНОСТИ ПОВТОРНОГО ИСПОЛЬЗОВАНИЯ
                // ----------------------------------------------------

                bool fileMetadataUnchanged =
                    existingTrack != null &&
                    HasSameFileMetadata(
                        existingTrack,
                        discovered);

                bool hasKnownPhysicalIdentity =
                    existingTrack != null &&
                    !string.IsNullOrWhiteSpace(
                        existingTrack.PhysicalFileIdentity) &&
                    string.Equals(
                        existingTrack.PhysicalFileIdentity,
                        discovered.PhysicalFileIdentity,
                        StringComparison.OrdinalIgnoreCase);

                // Для старых записей без физического ID хеш всегда
                // вычисляется заново. Это не позволяет принять заменённый
                // файл за прежний только по совпадению пути и времени.
                bool hashCanBeReused =
                    fileMetadataUnchanged &&
                    hasKnownPhysicalIdentity &&
                    !string.IsNullOrWhiteSpace(
                        existingTrack!.ContentHashSha256);

                string? contentHash = null;

                bool hashWasReused = false;

                bool hashWasCalculated = false;


                if (hashCanBeReused)
                {
                    // Размер и время изменения файла совпадают
                    // с предыдущим сканированием.
                    //
                    // Ранее вычисленный SHA-256 сохраняется.

                    contentHash =
                        existingTrack!.ContentHashSha256;

                    hashWasReused = true;
                }
                else
                {
                    // Новый файл, изменившийся файл или запись,
                    // для которой ещё не вычислялся SHA-256.

                    try
                    {
                        contentHash =
                            await _contentHasher
                                .ComputeSha256Async(
                                    filePath,
                                    cancellationToken)
                                .ConfigureAwait(false);

                        hashWasCalculated = true;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        // Нельзя сохранять старый хеш изменившегося
                        // файла, если новый хеш вычислить не удалось.

                        contentHash = null;

                        AddIssue(
                            issues,
                            fileIssues,
                            filePath,
                            "SHA-256",
                            exception.Message);
                    }
                }


                cancellationToken.ThrowIfCancellationRequested();


                // ----------------------------------------------------
                // 4.5. ПРОВЕРКА ФАЙЛА ПОСЛЕ ВЫЧИСЛЕНИЯ ХЕША
                // ----------------------------------------------------

                if (!MatchesDiscoveredSnapshot(discovered))
                {
                    AddIssue(
                        issues,
                        fileIssues,
                        filePath,
                        "Проверка файла",
                        "Файл изменился во время вычисления SHA-256. " +
                        "Результат сканирования пропущен.");

                    completedFiles++;

                    progress?.Report(
                        new LibraryScanProgress(
                            completedFiles,
                            totalFiles,
                            filePath));

                    continue;
                }

                // Для старой базы без физических ID сопоставляем файлы
                // по прежнему SHA-256, а не по занятому сейчас пути.
                // Это сохраняет TrackId при перенумерации всей очереди.
                // Совпадение должно быть строго единственным: одинаковые
                // физические копии без старых ID нельзя различить безопасно.
                if (existingTrack == null ||
                    string.IsNullOrWhiteSpace(
                        existingTrack.PhysicalFileIdentity))
                {
                    List<TrackRecord>? legacyMatches = null;

                    if (!string.IsNullOrWhiteSpace(contentHash))
                    {
                        existingLegacyByHash.TryGetValue(
                            contentHash,
                            out legacyMatches);
                    }

                    if (legacyMatches != null &&
                        legacyMatches.Count == 1)
                    {
                        existingTrack = legacyMatches[0];
                        isNew = false;
                    }
                    else if (legacyMatches != null &&
                             legacyMatches.Count > 1)
                    {
                        AddIssue(
                            issues,
                            fileIssues,
                            filePath,
                            "Сопоставление старых записей",
                            "Несколько старых физических композиций имеют " +
                            "одинаковый SHA-256. До появления физических " +
                            "идентификаторов невозможно доказать, какой " +
                            "TrackId принадлежит этому файлу. Синхронизация " +
                            "будет отменена.");

                        completedFiles++;

                        progress?.Report(
                            new LibraryScanProgress(
                                completedFiles,
                                totalFiles,
                                filePath));

                        continue;
                    }
                    else if (hasLegacyPathMatch)
                    {
                        AddIssue(
                            issues,
                            fileIssues,
                            filePath,
                            "Сопоставление старых записей",
                            "Содержимое файла не совпадает с сохранённым " +
                            "SHA-256 старой записи по этому пути, а точное " +
                            "соответствие другой композиции не найдено. " +
                            "Нельзя безопасно сохранить или перенести связи. " +
                            "Синхронизация будет отменена.");

                        completedFiles++;

                        progress?.Report(
                            new LibraryScanProgress(
                                completedFiles,
                                totalFiles,
                                filePath));

                        continue;
                    }
                }

                // Теперь TrackId уже определён физическим ID либо
                // единственным совпадением SHA-256 старой библиотеки.
                if (existingTrack != null &&
                    !matchedTrackIds.Add(existingTrack.TrackId))
                {
                    AddIssue(
                        issues,
                        fileIssues,
                        filePath,
                        "Сопоставление физических файлов",
                        "Одна старая запись TrackId соответствует нескольким " +
                        "обнаруженным файлам. Нельзя безопасно выбрать копию.");

                    completedFiles++;

                    progress?.Report(
                        new LibraryScanProgress(
                            completedFiles,
                            totalFiles,
                            filePath));

                    continue;
                }

                isNew =
                    existingTrack == null;


                // ----------------------------------------------------
                // 4.6. РЕЗЕРВНЫЙ РАЗБОР ИМЕНИ ФАЙЛА
                // ----------------------------------------------------

                AudioFileNameMetadata fileNameMetadata =
                    _fileNameParser.Parse(filePath);

                string title =
                    tagResult?.Title ??
                    fileNameMetadata.Title ??
                    Path.GetFileNameWithoutExtension(filePath);

                IReadOnlyList<string> artistNames;

                if (tagResult != null &&
                    tagResult.ArtistNames.Count > 0)
                {
                    // Теги имеют приоритет.
                    artistNames = tagResult.ArtistNames;
                }
                else if (!string.IsNullOrWhiteSpace(
                    fileNameMetadata.ArtistName))
                {
                    // Если тегов исполнителя нет,
                    // используем исполнителя из имени файла.

                    artistNames = new[]
                    {
                        fileNameMetadata.ArtistName!
                    };
                }
                else
                {
                    artistNames = Array.Empty<string>();
                }


                // ----------------------------------------------------
                // 4.7. СОЗДАНИЕ TRACKRECORD В ПАМЯТИ
                // ----------------------------------------------------

                Guid trackId =
                    existingTrack?.TrackId ?? Guid.NewGuid();

                DateTimeOffset addedUtc =
                    existingTrack?.AddedUtc ?? scanTimeUtc;

                var trackRecord = new TrackRecord
                {
                    TrackId = trackId,

                    FilePath = filePath,

                    FileOrderNumber =
                        discovered.FileOrderNumber,

                    FileSizeBytes =
                        discovered.FileSizeBytes,

                    FileLastWriteTimeUtc =
                        discovered.FileLastWriteTimeUtc,

                    PhysicalFileIdentity =
                        discovered.PhysicalFileIdentity,

                    ContentHashSha256 =
                        contentHash,

                    IsAvailable = true,

                    Title = title,

                    ArtistNames = artistNames,

                    AlbumTitle =
                        tagResult?.AlbumTitle,

                    AlbumArtistNames =
                        tagResult?.AlbumArtistNames ??
                        Array.Empty<string>(),

                    Year =
                        tagResult?.Year,

                    GenreNames =
                        tagResult?.GenreNames ??
                        Array.Empty<string>(),

                    ComposerNames =
                        tagResult?.ComposerNames ??
                        Array.Empty<string>(),

                    Comment =
                        tagResult?.Comment,

                    TagTrackNumber =
                        tagResult?.TagTrackNumber,

                    TagTrackCount =
                        tagResult?.TagTrackCount,

                    DiscNumber =
                        tagResult?.DiscNumber,

                    DiscCount =
                        tagResult?.DiscCount,

                    Duration =
                        tagResult?.Duration,

                    BitrateKbps =
                        tagResult?.BitrateKbps,

                    SampleRateHz =
                        tagResult?.SampleRateHz,

                    Channels =
                        tagResult?.Channels,

                    AddedUtc =
                        addedUtc,

                    LastScannedUtc =
                        DateTimeOffset.UtcNow,

                    LastScanError =
                        fileIssues.Count > 0
                            ? string.Join(
                                Environment.NewLine,
                                fileIssues)
                            : null
                };


                // ----------------------------------------------------
                // 4.8. СОХРАНЕНИЕ РЕЗУЛЬТАТА В ПАМЯТИ
                // ----------------------------------------------------

                scannedTracks.Add(
                    new LibraryScannedTrack(
                        trackRecord,
                        isNew,
                        tagsReadSuccessfully,
                        hashWasReused,
                        hashWasCalculated));

                completedFiles++;

                progress?.Report(
                    new LibraryScanProgress(
                        completedFiles,
                        totalFiles,
                        filePath));
            }


            // --------------------------------------------------------
            // 5. ИТОГОВЫЙ РЕЗУЛЬТАТ
            // --------------------------------------------------------

            cancellationToken.ThrowIfCancellationRequested();

            DateTimeOffset completedUtc =
                DateTimeOffset.UtcNow;

            return new LibraryScanResult(
                normalizedRoot,
                startedUtc,
                completedUtc,
                discoveryResult.Files.Count,
                scannedTracks.ToArray(),
                issues.ToArray());
        }


        // ------------------------------------------------------------
        // СРАВНЕНИЕ СОХРАНЁННЫХ ФАЙЛОВЫХ ХАРАКТЕРИСТИК
        // ------------------------------------------------------------

        /// <summary>
        /// Проверяет, совпадают ли размер и время изменения
        /// с данными предыдущего сканирования.
        ///
        /// Эти характеристики используются только как условие
        /// безопасного повторного использования ранее вычисленного
        /// SHA-256.
        /// </summary>
        private static bool HasSameFileMetadata(
            TrackRecord existing,
            DiscoveredAudioFile discovered)
        {
            if (!existing.FileSizeBytes.HasValue ||
                !existing.FileLastWriteTimeUtc.HasValue)
            {
                return false;
            }

            bool identityMatches =
                string.IsNullOrWhiteSpace(
                    existing.PhysicalFileIdentity) ||
                string.Equals(
                    existing.PhysicalFileIdentity,
                    discovered.PhysicalFileIdentity,
                    StringComparison.OrdinalIgnoreCase);

            return
                identityMatches &&
                existing.FileSizeBytes.Value ==
                    discovered.FileSizeBytes &&
                existing.FileLastWriteTimeUtc.Value.UtcDateTime ==
                    discovered.FileLastWriteTimeUtc.UtcDateTime;
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА НЕИЗМЕННОСТИ ФИЗИЧЕСКОГО ФАЙЛА
        // ------------------------------------------------------------

        /// <summary>
        /// Убеждается, что после первоначального обнаружения
        /// файл не был удалён или изменён.
        ///
        /// При несовпадении размера или времени изменения
        /// результат обработки этого файла не используется.
        /// </summary>
        private static bool MatchesDiscoveredSnapshot(
            DiscoveredAudioFile discovered)
        {
            var fileInfo =
                new FileInfo(discovered.FilePath);

            fileInfo.Refresh();

            if (!fileInfo.Exists)
                return false;

            DateTimeOffset currentLastWriteUtc =
                new DateTimeOffset(
                    fileInfo.LastWriteTimeUtc);

            string currentPhysicalIdentity =
                PhysicalFileIdentityReader.Read(
                    discovered.FilePath);

            return
                fileInfo.Length == discovered.FileSizeBytes &&
                currentLastWriteUtc.UtcDateTime ==
                    discovered.FileLastWriteTimeUtc.UtcDateTime &&
                string.Equals(
                    currentPhysicalIdentity,
                    discovered.PhysicalFileIdentity,
                    StringComparison.OrdinalIgnoreCase);
        }


        // ------------------------------------------------------------
        // ДОБАВЛЕНИЕ ОШИБКИ
        // ------------------------------------------------------------

        private static void AddIssue(
            ICollection<LibraryScanIssue> issues,
            ICollection<string> fileIssues,
            string filePath,
            string stage,
            string message)
        {
            issues.Add(
                new LibraryScanIssue(
                    filePath,
                    stage,
                    message));

            fileIssues.Add(
                stage + ": " + message);
        }


        // ------------------------------------------------------------
        // НОРМАЛИЗАЦИЯ ПУТИ
        // ------------------------------------------------------------

        private static string NormalizePath(string path)
        {
            return Path.GetFullPath(path);
        }
    }
}
