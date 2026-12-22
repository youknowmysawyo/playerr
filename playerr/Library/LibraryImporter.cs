
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    /// <summary>
    /// Описывает проблему, возникшую при импорте
    /// предварительно просканированной композиции.
    /// </summary>
    public sealed class LibraryImportIssue
    {
        public Guid TrackId { get; }

        public string FilePath { get; }

        public string Stage { get; }

        public string Message { get; }

        internal LibraryImportIssue(
            Guid trackId,
            string filePath,
            string stage,
            string message)
        {
            TrackId = trackId;
            FilePath = filePath;
            Stage = stage;
            Message = message;
        }
    }


    /// <summary>
    /// Содержит результат импорта предварительного сканирования.
    ///
    /// Отдельные проблемы разрешения исполнителей
    /// возвращаются в Issues и не прерывают импорт
    /// остальных композиций.
    ///
    /// Неопределённые составные имена могут быть отложены
    /// до следующего импорта без формирования ошибки.
    /// </summary>
    public sealed class LibraryImportResult
    {
        public string RootDirectory { get; }

        public int ScannedTrackCount { get; }

        public int ImportedTrackCount { get; }

        public int NewTrackCount { get; }

        public int ExistingTrackCount { get; }

        public int CreatedArtistCount { get; }

        public int UpdatedArtistLinkTrackCount { get; }

        public int PreservedArtistLinkTrackCount { get; }

        public int SkippedArtistLinkTrackCount { get; }

        public int DeferredArtistLinkTrackCount { get; }

        public int ClearedContentHashCount { get; }

        public int OriginalScanIssueCount { get; }

        public IReadOnlyList<LibraryImportIssue> Issues { get; }

        public bool HasIssues => Issues.Count > 0;

        internal LibraryImportResult(
            string rootDirectory,
            int scannedTrackCount,
            int importedTrackCount,
            int newTrackCount,
            int existingTrackCount,
            int createdArtistCount,
            int updatedArtistLinkTrackCount,
            int preservedArtistLinkTrackCount,
            int skippedArtistLinkTrackCount,
            int deferredArtistLinkTrackCount,
            int clearedContentHashCount,
            int originalScanIssueCount,
            IReadOnlyList<LibraryImportIssue> issues)
        {
            RootDirectory = rootDirectory;
            ScannedTrackCount = scannedTrackCount;
            ImportedTrackCount = importedTrackCount;
            NewTrackCount = newTrackCount;
            ExistingTrackCount = existingTrackCount;
            CreatedArtistCount = createdArtistCount;
            UpdatedArtistLinkTrackCount = updatedArtistLinkTrackCount;
            PreservedArtistLinkTrackCount = preservedArtistLinkTrackCount;
            SkippedArtistLinkTrackCount = skippedArtistLinkTrackCount;
            DeferredArtistLinkTrackCount = deferredArtistLinkTrackCount;
            ClearedContentHashCount = clearedContentHashCount;
            OriginalScanIssueCount = originalScanIssueCount;
            Issues = issues;
        }
    }


    /// <summary>
    /// Переносит результаты предварительного сканирования
    /// музыкальной папки в постоянную базу SQLite.
    ///
    /// Сохраняет каждую физическую копию отдельно.
    ///
    /// Существующие TrackId и ArtistId не заменяются
    /// произвольными идентификаторами.
    ///
    /// Неоднозначные совпадения исполнителей не объединяются
    /// автоматически.
    ///
    /// Составные имена со слешем и запятой могут разделяться
    /// на отдельных исполнителей, если хотя бы один участник
    /// однозначно распознан.
    ///
    /// Если ни один участник составного имени не распознан,
    /// существующее точное совпадение полного имени сохраняется.
    ///
    /// Числовые сочетания вида 25/17 всегда считаются
    /// одним именем исполнителя.
    ///
    /// Повторяющиеся связи одного ArtistId внутри композиции
    /// не создаются.
    ///
    /// Пользовательские переопределения метаданных применяются
    /// после сопоставления физических файлов и до разрешения
    /// исполнителей. Поэтому повторное сканирование не отменяет
    /// подтверждённые пользователем исправления.
    ///
    /// Отсутствующие в выбранной папке композиции
    /// не удаляются и не помечаются недоступными.
    ///
    /// Для одной базы все операции импорта выполняются
    /// под общим синхронизатором записи.
    /// </summary>
    public sealed class LibraryImporter
    {
        private const int QueryChunkSize = 400;

        private readonly LibraryDatabase _database;

        private readonly ArtistRepository _artistRepository;

        private readonly TrackRepository _trackRepository;

        private readonly TrackMetadataOverrideRepository
            _metadataOverrideRepository;

        private readonly object _writeLock;


        // ------------------------------------------------------------
        // ВНУТРЕННИЕ МОДЕЛИ
        // ------------------------------------------------------------

        private sealed class PreparedTrack
        {
            public LibraryScannedTrack Scanned { get; }

            public TrackRecord Track { get; set; }

            public TrackRecord? Existing { get; }

            public TrackMetadataOverrideRecord? MetadataOverride
            {
                get;
                set;
            }

            public PreparedTrack(
                LibraryScannedTrack scanned,
                TrackRecord track,
                TrackRecord? existing)
            {
                Scanned = scanned;
                Track = track;
                Existing = existing;
            }
        }


        private sealed class ExistingArtistLink
        {
            public Guid TrackArtistId { get; }

            public Guid ArtistId { get; }

            public string? CreditName { get; }

            public ExistingArtistLink(
                Guid trackArtistId,
                Guid artistId,
                string? creditName)
            {
                TrackArtistId = trackArtistId;
                ArtistId = artistId;
                CreditName = creditName;
            }
        }


        private sealed class ResolvedArtistCredit
        {
            public Guid ArtistId { get; }

            public string CreditName { get; }

            public ResolvedArtistCredit(
                Guid artistId,
                string creditName)
            {
                ArtistId = artistId;
                CreditName = creditName;
            }
        }


        private sealed class SlashArtistPart
        {
            public string CreditName { get; }

            public string NormalizedName { get; }

            public Guid? ArtistId { get; }

            public SlashArtistPart(
                string creditName,
                string normalizedName,
                Guid? artistId)
            {
                CreditName = creditName;
                NormalizedName = normalizedName;
                ArtistId = artistId;
            }
        }


        private sealed class CommaArtistPart
        {
            public string CreditName { get; }

            public string NormalizedName { get; }

            public Guid? ArtistId { get; }

            public CommaArtistPart(
                string creditName,
                string normalizedName,
                Guid? artistId)
            {
                CreditName = creditName;
                NormalizedName = normalizedName;
                ArtistId = artistId;
            }
        }


        private enum ArtistLookupStatus
        {
            NotFound,
            Found,
            Ambiguous
        }


        // ------------------------------------------------------------
        // КОНСТРУКТОР
        // ------------------------------------------------------------

        public LibraryImporter(LibraryDatabase database)
        {
            _database = database ??
                throw new ArgumentNullException(nameof(database));

            _artistRepository =
                new ArtistRepository(_database);

            _trackRepository =
                new TrackRepository(_database);

            _metadataOverrideRepository =
                new TrackMetadataOverrideRepository(_database);

            _writeLock =
                LibraryWriteCoordinator.GetLock(
                    _database.DatabasePath);
        }


        // ------------------------------------------------------------
        // ОСНОВНОЙ ИМПОРТ
        // ------------------------------------------------------------

        /// <summary>
        /// Импортирует результаты LibraryScanner в SQLite.
        ///
        /// Метод синхронный. Его следует вызывать из фонового
        /// рабочего процесса, а не непосредственно из UI-потока.
        ///
        /// Отмена проверяется до начала записи.
        /// После начала записи текущий пакет завершается
        /// без промежуточного прерывания.
        /// </summary>
        public LibraryImportResult Import(
            LibraryScanResult scanResult,
            CancellationToken cancellationToken = default)
        {
            if (scanResult == null)
            {
                throw new ArgumentNullException(
                    nameof(scanResult));
            }

            if (string.IsNullOrWhiteSpace(scanResult.RootDirectory))
            {
                throw new ArgumentException(
                    "Результат сканирования не содержит путь к папке.",
                    nameof(scanResult));
            }

            cancellationToken.ThrowIfCancellationRequested();

            ValidateScanTracks(scanResult.Tracks);

            if (scanResult.Tracks.Count == 0)
            {
                return new LibraryImportResult(
                    scanResult.RootDirectory,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    scanResult.Issues.Count,
                    Array.Empty<LibraryImportIssue>());
            }

            _database.Initialize();

            lock (_writeLock)
            {
                cancellationToken.ThrowIfCancellationRequested();


                // ----------------------------------------------------
                // 1. ЧТЕНИЕ ТЕКУЩЕГО СОСТОЯНИЯ БИБЛИОТЕКИ
                // ----------------------------------------------------

                IReadOnlyList<TrackRecord> existingTracks =
                    _trackRepository.GetTracksOrdered(
                        includeCopies: true);

                var existingById =
                    existingTracks.ToDictionary(
                        track => track.TrackId);

                var existingByPath =
                    new Dictionary<string, TrackRecord>(
                        StringComparer.OrdinalIgnoreCase);

                foreach (TrackRecord existing in existingTracks)
                {
                    string path =
                        NormalizePath(existing.FilePath);

                    existingByPath[path] = existing;
                }


                // ----------------------------------------------------
                // 2. СОПОСТАВЛЕНИЕ ФИЗИЧЕСКИХ ФАЙЛОВ
                // ----------------------------------------------------

                List<PreparedTrack> preparedTracks =
                    PrepareTracks(
                        scanResult.Tracks,
                        existingById,
                        existingByPath);


                // ----------------------------------------------------
                // 3. ПРИМЕНЕНИЕ ПОЛЬЗОВАТЕЛЬСКИХ ПЕРЕОПРЕДЕЛЕНИЙ
                // ----------------------------------------------------

                // Это выполняется до чтения связей TrackArtists
                // и до разрешения имён исполнителей.
                //
                // Поэтому исправленный ArtistNames участвует
                // в формировании новых связей TrackArtists.
                //
                // Новые физические файлы ещё не имеют переопределений
                // и импортируются по обычным тегам.

                ApplyMetadataOverrides(
                    preparedTracks);


                // ----------------------------------------------------
                // 4. ЧТЕНИЕ СУЩЕСТВУЮЩИХ СВЯЗЕЙ С ИСПОЛНИТЕЛЯМИ
                // ----------------------------------------------------

                Dictionary<Guid, List<ExistingArtistLink>>
                    existingArtistLinks =
                        ReadExistingArtistLinks(
                            preparedTracks
                                .Select(item => item.Track.TrackId));


                // ----------------------------------------------------
                // 5. ПОДГОТОВКА ИСПОЛНИТЕЛЕЙ И ИХ СВЯЗЕЙ
                // ----------------------------------------------------

                var issues =
                    new List<LibraryImportIssue>();

                DateTimeOffset importTimeUtc =
                    DateTimeOffset.UtcNow;

                var newArtists =
                    new List<ArtistRecord>();

                var createdArtistsByName =
                    new Dictionary<string, Guid>(
                        StringComparer.Ordinal);

                var uniqueArtistsByName =
                    new Dictionary<string, Guid>(
                        StringComparer.Ordinal);

                var artistCandidatesByName =
                    new Dictionary<string, IReadOnlyList<ArtistRecord>>(
                        StringComparer.Ordinal);


                // Для обычных имён, числовых сочетаний,
                // а также успешно разобранных кредитов
                // сохраняем результат первого прохода.

                var standaloneArtistCredits =
                    new Dictionary<
                        Guid,
                        Dictionary<
                            int,
                            IReadOnlyList<ResolvedArtistCredit>>>();


                // Композиции с настоящими ошибками разрешения
                // не должны получать частично заменённые связи.

                var failedArtistResolutionTracks =
                    new HashSet<Guid>();


                // ----------------------------------------------------
                // 5.1. ПЕРВЫЙ ПРОХОД:
                //      ОТДЕЛЬНЫЕ ИМЕНА И ИЗВЕСТНЫЕ КРЕДИТЫ
                // ----------------------------------------------------

                // Сначала обрабатываем все обычные имена во всём
                // результате сканирования.
                //
                // Это важно для независимости от порядка файлов:
                // если совместная композиция встретилась раньше
                // сольного трека её участника, имя всё равно будет
                // зарегистрировано до обработки составных имён.
                //
                // Имена со слешем пока откладываются до второго прохода.

                foreach (PreparedTrack prepared in preparedTracks)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // При ошибке чтения тегов существующей композиции
                    // сохраняем её прежние связи с исполнителями,
                    // если пользователь не задал переопределение
                    // списка исполнителей.
                    if (ShouldPreserveExistingArtistLinks(prepared))
                    {
                        continue;
                    }

                    IReadOnlyList<string> artistNames =
                        prepared.Track.ArtistNames ??
                        Array.Empty<string>();

                    var resolvedByIndex =
                        new Dictionary<
                            int,
                            IReadOnlyList<ResolvedArtistCredit>>();

                    for (int i = 0; i < artistNames.Count; i++)
                    {
                        string? artistName = artistNames[i];

                        if (string.IsNullOrWhiteSpace(artistName))
                        {
                            issues.Add(
                                new LibraryImportIssue(
                                    prepared.Track.TrackId,
                                    prepared.Track.FilePath,
                                    "Связи с исполнителями",
                                    "В списке исполнителей обнаружено пустое имя. " +
                                    "Прежние связи композиции не изменены."));

                            failedArtistResolutionTracks.Add(
                                prepared.Track.TrackId);

                            break;
                        }

                        string creditName =
                            artistName.Trim();

                        string normalizedName =
                            ArtistNameNormalizer.Normalize(
                                creditName);

                        if (normalizedName.Length == 0)
                        {
                            issues.Add(
                                new LibraryImportIssue(
                                    prepared.Track.TrackId,
                                    prepared.Track.FilePath,
                                    "Связи с исполнителями",
                                    "Не удалось нормализовать имя '" +
                                    creditName +
                                    "'. Прежние связи композиции не изменены."));

                            failedArtistResolutionTracks.Add(
                                prepared.Track.TrackId);

                            break;
                        }


                        // Ненумерованные записи со слешем
                        // пока не трогаем.
                        //
                        // Сначала должны быть обработаны все
                        // отдельные имена во всех композициях.

                        if (IsSlashCompositeCredit(creditName))
                            continue;


                        IReadOnlyList<ResolvedArtistCredit>?
                            resolvedCredits =
                                ResolveArtistCredit(
                                    prepared.Track.TrackId,
                                    creditName,
                                    normalizedName,
                                    existingArtistLinks,
                                    artistCandidatesByName,
                                    createdArtistsByName,
                                    uniqueArtistsByName,
                                    newArtists,
                                    importTimeUtc,
                                    out string? resolutionError,
                                    out bool deferred);

                        if (resolvedCredits == null ||
                            resolvedCredits.Count == 0)
                        {
                            issues.Add(
                                new LibraryImportIssue(
                                    prepared.Track.TrackId,
                                    prepared.Track.FilePath,
                                    "Связи с исполнителями",
                                    resolutionError ??
                                    "Не удалось однозначно определить исполнителя."));

                            failedArtistResolutionTracks.Add(
                                prepared.Track.TrackId);

                            break;
                        }

                        resolvedByIndex.Add(
                            i,
                            resolvedCredits);
                    }

                    if (resolvedByIndex.Count > 0)
                    {
                        standaloneArtistCredits.Add(
                            prepared.Track.TrackId,
                            resolvedByIndex);
                    }
                }


                // ----------------------------------------------------
                // 5.2. ВТОРОЙ ПРОХОД:
                //      СОСТАВНЫЕ ИМЕНА СО СЛЕШЕМ
                // ----------------------------------------------------

                var artistLinkReplacements =
                    new Dictionary<Guid, IReadOnlyList<TrackArtistRecord>>();

                int preservedArtistLinkTrackCount = 0;
                int skippedArtistLinkTrackCount = 0;
                int deferredArtistLinkTrackCount = 0;


                foreach (PreparedTrack prepared in preparedTracks)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // При ошибке чтения тегов сохраняем прежние связи,
                    // если пользователь явно не переопределил
                    // исполнителей композиции.
                    if (ShouldPreserveExistingArtistLinks(prepared))
                    {
                        preservedArtistLinkTrackCount++;
                        continue;
                    }


                    if (failedArtistResolutionTracks.Contains(
                        prepared.Track.TrackId))
                    {
                        skippedArtistLinkTrackCount++;
                        continue;
                    }


                    IReadOnlyList<string> artistNames =
                        prepared.Track.ArtistNames ??
                        Array.Empty<string>();

                    var replacementLinks =
                        new List<TrackArtistRecord>(
                            artistNames.Count);

                    var usedLinkIds =
                        new HashSet<Guid>();

                    var usedArtistIds =
                        new HashSet<Guid>();

                    bool unresolvedArtist = false;
                    bool deferredArtist = false;


                    for (int i = 0; i < artistNames.Count; i++)
                    {
                        string creditName =
                            artistNames[i].Trim();

                        IReadOnlyList<ResolvedArtistCredit>?
                            resolvedCredits = null;


                        // Обычные имена, числовые сочетания
                        // и кредиты с запятыми уже разрешены
                        // на первом проходе.

                        if (standaloneArtistCredits.TryGetValue(
                            prepared.Track.TrackId,
                            out Dictionary<
                                int,
                                IReadOnlyList<ResolvedArtistCredit>>?
                                resolvedByIndex) &&
                            resolvedByIndex.TryGetValue(
                                i,
                                out IReadOnlyList<ResolvedArtistCredit>?
                                    standaloneCredits))
                        {
                            resolvedCredits = standaloneCredits;
                        }
                        else
                        {
                            // Если записи нет в результатах первого
                            // прохода, это должна быть составная запись
                            // со слешем, отложенная до второго прохода.

                            if (!IsSlashCompositeCredit(creditName))
                            {
                                issues.Add(
                                    new LibraryImportIssue(
                                        prepared.Track.TrackId,
                                        prepared.Track.FilePath,
                                        "Связи с исполнителями",
                                        "Не удалось подготовить имя '" +
                                        creditName +
                                        "' для формирования связей. " +
                                        "Прежние связи композиции не изменены."));

                                unresolvedArtist = true;
                                break;
                            }

                            string normalizedName =
                                ArtistNameNormalizer.Normalize(
                                    creditName);

                            resolvedCredits =
                                ResolveArtistCredit(
                                    prepared.Track.TrackId,
                                    creditName,
                                    normalizedName,
                                    existingArtistLinks,
                                    artistCandidatesByName,
                                    createdArtistsByName,
                                    uniqueArtistsByName,
                                    newArtists,
                                    importTimeUtc,
                                    out string? resolutionError,
                                    out bool deferred);

                            if (resolvedCredits == null ||
                                resolvedCredits.Count == 0)
                            {
                                unresolvedArtist = true;
                                deferredArtist = deferred;

                                if (!deferred)
                                {
                                    issues.Add(
                                        new LibraryImportIssue(
                                            prepared.Track.TrackId,
                                            prepared.Track.FilePath,
                                            "Связи с исполнителями",
                                            resolutionError ??
                                            "Не удалось однозначно определить исполнителя."));
                                }

                                break;
                            }
                        }


                        foreach (ResolvedArtistCredit resolved
                            in resolvedCredits)
                        {
                            if (!usedArtistIds.Add(resolved.ArtistId))
                                continue;


                            Guid trackArtistId =
                                FindReusableTrackArtistId(
                                    prepared.Track.TrackId,
                                    resolved.ArtistId,
                                    resolved.CreditName,
                                    existingArtistLinks,
                                    usedLinkIds);

                            usedLinkIds.Add(trackArtistId);

                            replacementLinks.Add(
                                new TrackArtistRecord
                                {
                                    TrackArtistId = trackArtistId,

                                    TrackId =
                                        prepared.Track.TrackId,

                                    ArtistId =
                                        resolved.ArtistId,

                                    Position =
                                        replacementLinks.Count + 1,

                                    CreditName =
                                        resolved.CreditName
                                });
                        }
                    }


                    if (unresolvedArtist)
                    {
                        // Не заменяем связи частично.
                        // Это защищает уже сохранённые ArtistId.

                        if (deferredArtist)
                        {
                            deferredArtistLinkTrackCount++;
                        }
                        else
                        {
                            skippedArtistLinkTrackCount++;
                        }

                        continue;
                    }


                    artistLinkReplacements.Add(
                        prepared.Track.TrackId,
                        replacementLinks.ToArray());
                }


                // ----------------------------------------------------
                // 6. ПОИСК УСТАРЕВШИХ SHA-256
                // ----------------------------------------------------

                var hashesToClear =
                    new Dictionary<Guid, string?>();

                foreach (PreparedTrack prepared in preparedTracks)
                {
                    if (prepared.Existing == null)
                        continue;

                    if (!string.IsNullOrWhiteSpace(
                        prepared.Track.ContentHashSha256))
                    {
                        continue;
                    }

                    if (prepared.Scanned.ContentHashWasReused ||
                        prepared.Scanned.ContentHashWasCalculated)
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(
                        prepared.Existing.ContentHashSha256))
                    {
                        continue;
                    }

                    hashesToClear.Add(
                        prepared.Track.TrackId,
                        null);
                }


                cancellationToken.ThrowIfCancellationRequested();


                // ----------------------------------------------------
                // 7. ОЧИСТКА УСТАРЕВШИХ ХЕШЕЙ
                // ----------------------------------------------------

                int clearedContentHashCount = 0;

                if (hashesToClear.Count > 0)
                {
                    clearedContentHashCount =
                        _trackRepository.UpdateContentHashes(
                            hashesToClear);
                }


                // ----------------------------------------------------
                // 8. СОХРАНЕНИЕ НОВЫХ ИСПОЛНИТЕЛЕЙ
                // ----------------------------------------------------

                int createdArtistCount = 0;

                if (newArtists.Count > 0)
                {
                    createdArtistCount =
                        _artistRepository.UpsertMany(
                            newArtists);
                }


                // ----------------------------------------------------
                // 9. СОХРАНЕНИЕ КОМПОЗИЦИЙ И СВЯЗЕЙ
                // ----------------------------------------------------

                TrackRecord[] recordsToSave =
                    preparedTracks
                        .Select(item => item.Track)
                        .ToArray();

                try
                {
                    _trackRepository.UpsertMany(
                        recordsToSave,
                        artistLinkReplacements);
                }
                catch (Exception writeException)
                {
                    if (newArtists.Count > 0)
                    {
                        try
                        {
                            DeleteStagedArtists(
                                newArtists
                                    .Select(artist => artist.ArtistId));
                        }
                        catch (Exception cleanupException)
                        {
                            throw new AggregateException(
                                "Не удалось сохранить композиции, " +
                                "а также удалить временно созданных " +
                                "исполнителей после ошибки импорта.",
                                writeException,
                                cleanupException);
                        }
                    }

                    throw;
                }


                // ----------------------------------------------------
                // 10. ФОРМИРОВАНИЕ ИТОГА
                // ----------------------------------------------------

                int newTrackCount =
                    preparedTracks.Count(
                        item => item.Existing == null);

                int existingTrackCount =
                    preparedTracks.Count -
                    newTrackCount;

                return new LibraryImportResult(
                    scanResult.RootDirectory,
                    scanResult.ScannedCount,
                    recordsToSave.Length,
                    newTrackCount,
                    existingTrackCount,
                    createdArtistCount,
                    artistLinkReplacements.Count,
                    preservedArtistLinkTrackCount,
                    skippedArtistLinkTrackCount,
                    deferredArtistLinkTrackCount,
                    clearedContentHashCount,
                    scanResult.Issues.Count,
                    issues.ToArray());
            }
        }


        // ------------------------------------------------------------
        // ПРИМЕНЕНИЕ ПОЛЬЗОВАТЕЛЬСКИХ ПЕРЕОПРЕДЕЛЕНИЙ
        // ------------------------------------------------------------

        /// <summary>
        /// Загружает все пользовательские переопределения
        /// для подготовленных физических композиций.
        ///
        /// Переопределения применяются к TrackRecord до разрешения
        /// исполнителей и до сохранения импортируемого пакета.
        ///
        /// Исходные данные сканирования не изменяются.
        /// </summary>
        private void ApplyMetadataOverrides(
            IReadOnlyCollection<PreparedTrack> preparedTracks)
        {
            if (preparedTracks.Count == 0)
                return;

            IReadOnlyDictionary<Guid, TrackMetadataOverrideRecord>
                overrides =
                    _metadataOverrideRepository.GetByTrackIds(
                        preparedTracks.Select(
                            item => item.Track.TrackId));

            foreach (PreparedTrack prepared in preparedTracks)
            {
                if (!overrides.TryGetValue(
                    prepared.Track.TrackId,
                    out TrackMetadataOverrideRecord? metadataOverride))
                {
                    continue;
                }

                prepared.MetadataOverride =
                    metadataOverride;

                prepared.Track =
                    ApplyMetadataOverride(
                        prepared.Track,
                        metadataOverride);
            }
        }


        /// <summary>
        /// Создаёт новую TrackRecord на основе текущих данных
        /// и заменяет только те поля, для которых включены
        /// пользовательские переопределения.
        ///
        /// Все физические данные, хеши, даты, аудиохарактеристики
        /// и остальные метаданные сохраняются без изменений.
        /// </summary>
        private static TrackRecord ApplyMetadataOverride(
            TrackRecord source,
            TrackMetadataOverrideRecord metadataOverride)
        {
            return new TrackRecord
            {
                TrackId =
                    source.TrackId,

                FilePath =
                    source.FilePath,

                FileOrderNumber =
                    source.FileOrderNumber,

                FileSizeBytes =
                    source.FileSizeBytes,

                FileLastWriteTimeUtc =
                    source.FileLastWriteTimeUtc,

                PhysicalFileIdentity =
                    source.PhysicalFileIdentity,

                ContentHashSha256 =
                    source.ContentHashSha256,

                IsAvailable =
                    source.IsAvailable,

                Title =
                    metadataOverride.HasTitleOverride
                        ? metadataOverride.TitleOverride!
                        : source.Title,

                ArtistNames =
                    metadataOverride.HasArtistNamesOverride
                        ? metadataOverride.ArtistNamesOverride.ToArray()
                        : source.ArtistNames,

                AlbumTitle =
                    metadataOverride.HasAlbumTitleOverride
                        ? metadataOverride.AlbumTitleOverride
                        : source.AlbumTitle,

                AlbumArtistNames =
                    metadataOverride.HasAlbumArtistNamesOverride
                        ? metadataOverride.AlbumArtistNamesOverride.ToArray()
                        : source.AlbumArtistNames,

                Year =
                    source.Year,

                GenreNames =
                    source.GenreNames,

                ComposerNames =
                    source.ComposerNames,

                Comment =
                    source.Comment,

                TagTrackNumber =
                    source.TagTrackNumber,

                TagTrackCount =
                    source.TagTrackCount,

                DiscNumber =
                    source.DiscNumber,

                DiscCount =
                    source.DiscCount,

                Duration =
                    source.Duration,

                BitrateKbps =
                    source.BitrateKbps,

                SampleRateHz =
                    source.SampleRateHz,

                Channels =
                    source.Channels,

                AddedUtc =
                    source.AddedUtc,

                LastScannedUtc =
                    source.LastScannedUtc,

                LastScanError =
                    source.LastScanError
            };
        }


        /// <summary>
        /// При ошибке чтения тегов существующего файла
        /// сохраняет прежние связи TrackArtists, если только
        /// пользователь явно не переопределил ArtistNames.
        ///
        /// Явное переопределение исполнителей имеет приоритет
        /// даже при недоступности исходных тегов.
        /// </summary>
        private static bool ShouldPreserveExistingArtistLinks(
            PreparedTrack prepared)
        {
            return
                !prepared.Scanned.TagsReadSuccessfully &&
                prepared.Existing != null &&
                prepared.MetadataOverride?.HasArtistNamesOverride != true;
        }


        // ------------------------------------------------------------
        // РАЗРЕШЕНИЕ ИМЕНИ ИЛИ СОСТАВНОГО КРЕДИТА ИСПОЛНИТЕЛЕЙ
        // ------------------------------------------------------------

        private IReadOnlyList<ResolvedArtistCredit>?
            ResolveArtistCredit(
                Guid trackId,
                string creditName,
                string normalizedName,
                IReadOnlyDictionary<Guid, List<ExistingArtistLink>>
                    existingArtistLinks,
                IDictionary<string, IReadOnlyList<ArtistRecord>>
                    artistCandidatesByName,
                IDictionary<string, Guid> createdArtistsByName,
                IDictionary<string, Guid> uniqueArtistsByName,
                ICollection<ArtistRecord> newArtists,
                DateTimeOffset importTimeUtc,
                out string? resolutionError,
                out bool deferred)
        {
            resolutionError = null;
            deferred = false;


            // --------------------------------------------------------
            // 1. ПОЛНОЕ ИМЯ ВСЕГДА ПРОВЕРЯЕТСЯ ПЕРВЫМ
            // --------------------------------------------------------

            ArtistLookupStatus fullNameStatus =
                TryResolveExistingArtistId(
                    trackId,
                    creditName,
                    normalizedName,
                    existingArtistLinks,
                    artistCandidatesByName,
                    createdArtistsByName,
                    uniqueArtistsByName,
                    out Guid? fullArtistId,
                    out resolutionError);


            if (fullNameStatus == ArtistLookupStatus.Ambiguous)
            {
                return null;
            }


            // --------------------------------------------------------
            // 2. СОСТАВНОЕ ИМЯ С ЗАПЯТЫМИ
            // --------------------------------------------------------

            if (IsCommaSeparatedCredit(creditName))
            {
                return ResolveCommaSeparatedCredit(
                    trackId,
                    creditName,
                    normalizedName,
                    fullNameStatus,
                    fullArtistId,
                    existingArtistLinks,
                    artistCandidatesByName,
                    createdArtistsByName,
                    uniqueArtistsByName,
                    newArtists,
                    importTimeUtc,
                    out resolutionError,
                    out deferred);
            }


            // --------------------------------------------------------
            // 3. ПОЛНОЕ ИМЯ НАЙДЕНО
            // --------------------------------------------------------

            if (fullNameStatus == ArtistLookupStatus.Found)
            {
                return new[]
                {
                    new ResolvedArtistCredit(
                        fullArtistId!.Value,
                        creditName)
                };
            }


            // --------------------------------------------------------
            // 4. ОБЫЧНОЕ ИМЯ ИЛИ ЧИСЛОВАЯ ПАРА
            // --------------------------------------------------------

            if (!IsSlashCompositeCredit(creditName))
            {
                Guid newArtistId =
                    CreateNewArtist(
                        creditName,
                        normalizedName,
                        createdArtistsByName,
                        newArtists,
                        importTimeUtc);

                return new[]
                {
                    new ResolvedArtistCredit(
                        newArtistId,
                        creditName)
                };
            }


            // --------------------------------------------------------
            // 5. ПРОВЕРКА ВОЗМОЖНОСТИ РАЗДЕЛЕНИЯ ПО "/"
            // --------------------------------------------------------

            if (!TrySplitSlashCredit(
                creditName,
                out string[] parts))
            {
                resolutionError =
                    "Составное имя '" + creditName +
                    "' содержит пустую или некорректную часть. " +
                    "Прежние связи композиции не изменены.";

                return null;
            }


            // --------------------------------------------------------
            // 6. ПРОВЕРКА ВСЕХ ЧАСТЕЙ БЕЗ СОЗДАНИЯ НОВЫХ ЗАПИСЕЙ
            // --------------------------------------------------------

            var preparedParts =
                new List<SlashArtistPart>(parts.Length);

            var uniquePartNames =
                new HashSet<string>(
                    StringComparer.Ordinal);

            int recognizedPartCount = 0;

            foreach (string part in parts)
            {
                string partCreditName =
                    part.Trim();

                string partNormalizedName =
                    ArtistNameNormalizer.Normalize(
                        partCreditName);

                if (partNormalizedName.Length == 0)
                {
                    resolutionError =
                        "Составное имя '" + creditName +
                        "' содержит пустую или некорректную часть. " +
                        "Прежние связи композиции не изменены.";

                    return null;
                }


                if (!uniquePartNames.Add(partNormalizedName))
                    continue;


                ArtistLookupStatus partStatus =
                    TryResolveExistingArtistId(
                        trackId,
                        partCreditName,
                        partNormalizedName,
                        existingArtistLinks,
                        artistCandidatesByName,
                        createdArtistsByName,
                        uniqueArtistsByName,
                        out Guid? partArtistId,
                        out string? partResolutionError);

                if (partStatus == ArtistLookupStatus.Ambiguous)
                {
                    resolutionError =
                        "Не удалось безопасно разделить составное имя '" +
                        creditName +
                        "': часть '" + partCreditName +
                        "' соответствует нескольким исполнителям. " +
                        (partResolutionError ?? "") +
                        " Прежние связи композиции не изменены.";

                    return null;
                }

                if (partStatus == ArtistLookupStatus.Found)
                    recognizedPartCount++;

                preparedParts.Add(
                    new SlashArtistPart(
                        partCreditName,
                        partNormalizedName,
                        partArtistId));
            }


            // --------------------------------------------------------
            // 7. ЕСЛИ НИ ОДНА ЧАСТЬ НЕ ИЗВЕСТНА
            // --------------------------------------------------------

            if (recognizedPartCount == 0)
            {
                deferred = true;

                resolutionError =
                    "Участники составного имени '" + creditName +
                    "' пока не определены. Ни одна часть не найдена " +
                    "среди существующих исполнителей или отдельных " +
                    "имён текущего сканирования. Определение отложено " +
                    "до следующего импорта.";

                return null;
            }


            // --------------------------------------------------------
            // 8. ХОТЯ БЫ ОДНА ЧАСТЬ ИЗВЕСТНА
            // --------------------------------------------------------

            var result =
                new List<ResolvedArtistCredit>(
                    preparedParts.Count);

            var usedArtistIds =
                new HashSet<Guid>();

            foreach (SlashArtistPart part in preparedParts)
            {
                Guid artistId =
                    part.ArtistId ??
                    CreateNewArtist(
                        part.CreditName,
                        part.NormalizedName,
                        createdArtistsByName,
                        newArtists,
                        importTimeUtc);

                if (!usedArtistIds.Add(artistId))
                    continue;

                result.Add(
                    new ResolvedArtistCredit(
                        artistId,
                        part.CreditName));
            }

            if (result.Count == 0)
            {
                resolutionError =
                    "Не удалось сформировать связи для составного имени '" +
                    creditName +
                    "'. Прежние связи композиции не изменены.";

                return null;
            }

            return result;
        }


        // ------------------------------------------------------------
        // РАЗДЕЛЕНИЕ СОСТАВНОГО ИМЕНИ ПО ЗАПЯТЫМ
        // ------------------------------------------------------------

        private IReadOnlyList<ResolvedArtistCredit>?
            ResolveCommaSeparatedCredit(
                Guid trackId,
                string creditName,
                string normalizedName,
                ArtistLookupStatus fullNameStatus,
                Guid? fullArtistId,
                IReadOnlyDictionary<Guid, List<ExistingArtistLink>>
                    existingArtistLinks,
                IDictionary<string, IReadOnlyList<ArtistRecord>>
                    artistCandidatesByName,
                IDictionary<string, Guid> createdArtistsByName,
                IDictionary<string, Guid> uniqueArtistsByName,
                ICollection<ArtistRecord> newArtists,
                DateTimeOffset importTimeUtc,
                out string? resolutionError,
                out bool deferred)
        {
            resolutionError = null;
            deferred = false;


            string[] parts =
                creditName
                    .Split(
                        ',',
                        StringSplitOptions.None)
                    .Select(part => part.Trim())
                    .ToArray();


            if (parts.Length < 2 ||
                parts.Any(part =>
                    string.IsNullOrWhiteSpace(part)))
            {
                if (fullNameStatus == ArtistLookupStatus.Found &&
                    fullArtistId.HasValue)
                {
                    return new[]
                    {
                        new ResolvedArtistCredit(
                            fullArtistId.Value,
                            creditName)
                    };
                }

                resolutionError =
                    "Составное имя '" + creditName +
                    "' содержит пустую или некорректную часть.";

                return null;
            }


            var preparedParts =
                new List<CommaArtistPart>(parts.Length);

            var uniquePartNames =
                new HashSet<string>(
                    StringComparer.Ordinal);

            int recognizedPartCount = 0;


            // --------------------------------------------------------
            // ПРОВЕРКА ВСЕХ ЧАСТЕЙ
            // --------------------------------------------------------

            foreach (string part in parts)
            {
                string partCreditName =
                    part.Trim();

                string partNormalizedName =
                    ArtistNameNormalizer.Normalize(
                        partCreditName);

                if (partNormalizedName.Length == 0)
                {
                    resolutionError =
                        "Составное имя '" + creditName +
                        "' содержит пустую или некорректную часть.";

                    return null;
                }


                if (!uniquePartNames.Add(partNormalizedName))
                    continue;


                ArtistLookupStatus partStatus =
                    TryResolveExistingArtistId(
                        trackId,
                        partCreditName,
                        partNormalizedName,
                        existingArtistLinks,
                        artistCandidatesByName,
                        createdArtistsByName,
                        uniqueArtistsByName,
                        out Guid? partArtistId,
                        out string? partResolutionError);


                if (partStatus == ArtistLookupStatus.Ambiguous)
                {
                    if (fullNameStatus == ArtistLookupStatus.Found &&
                        fullArtistId.HasValue)
                    {
                        return new[]
                        {
                            new ResolvedArtistCredit(
                                fullArtistId.Value,
                                creditName)
                        };
                    }


                    resolutionError =
                        "Не удалось безопасно разделить составное имя '" +
                        creditName +
                        "': часть '" + partCreditName +
                        "' соответствует нескольким исполнителям. " +
                        (partResolutionError ?? "") +
                        " Прежние связи композиции не изменены.";

                    return null;
                }


                if (partStatus == ArtistLookupStatus.Found)
                    recognizedPartCount++;


                preparedParts.Add(
                    new CommaArtistPart(
                        partCreditName,
                        partNormalizedName,
                        partArtistId));
            }


            // --------------------------------------------------------
            // НИ ОДНА ОТДЕЛЬНАЯ ЧАСТЬ НЕ НАЙДЕНА
            // --------------------------------------------------------

            if (recognizedPartCount == 0)
            {
                if (fullNameStatus == ArtistLookupStatus.Found &&
                    fullArtistId.HasValue)
                {
                    return new[]
                    {
                        new ResolvedArtistCredit(
                            fullArtistId.Value,
                            creditName)
                    };
                }


                Guid newWholeArtistId =
                    CreateNewArtist(
                        creditName,
                        normalizedName,
                        createdArtistsByName,
                        newArtists,
                        importTimeUtc);

                return new[]
                {
                    new ResolvedArtistCredit(
                        newWholeArtistId,
                        creditName)
                };
            }


            // --------------------------------------------------------
            // ХОТЯ БЫ ОДИН КОМПОНЕНТ УСПЕШНО РАСПОЗНАН
            // --------------------------------------------------------

            var result =
                new List<ResolvedArtistCredit>(
                    preparedParts.Count);

            var usedArtistIds =
                new HashSet<Guid>();

            foreach (CommaArtistPart part in preparedParts)
            {
                Guid artistId =
                    part.ArtistId ??
                    CreateNewArtist(
                        part.CreditName,
                        part.NormalizedName,
                        createdArtistsByName,
                        newArtists,
                        importTimeUtc);

                if (!usedArtistIds.Add(artistId))
                    continue;

                result.Add(
                    new ResolvedArtistCredit(
                        artistId,
                        part.CreditName));
            }


            if (result.Count == 0)
            {
                resolutionError =
                    "Не удалось сформировать связи для составного имени '" +
                    creditName +
                    "'. Прежние связи композиции не изменены.";

                return null;
            }

            return result;
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ТИПА КРЕДИТА С ЗАПЯТЫМИ
        // ------------------------------------------------------------

        private static bool IsCommaSeparatedCredit(
            string creditName)
        {
            if (string.IsNullOrWhiteSpace(creditName))
                return false;

            if (!creditName.Contains(','))
                return false;

            string[] parts =
                creditName.Split(
                    ',',
                    StringSplitOptions.None);

            if (parts.Length < 2)
                return false;

            return parts.All(part =>
                !string.IsNullOrWhiteSpace(part));
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ТИПА ИМЕНИ СО СЛЕШЕМ
        // ------------------------------------------------------------

        private static bool IsNumericSlashCredit(
            string creditName)
        {
            if (string.IsNullOrWhiteSpace(creditName))
                return false;

            return Regex.IsMatch(
                creditName,
                @"^\s*\p{Nd}+\s*/\s*\p{Nd}+\s*$",
                RegexOptions.CultureInvariant);
        }


        private static bool IsSlashCompositeCredit(
            string creditName)
        {
            if (string.IsNullOrWhiteSpace(creditName))
                return false;

            if (!creditName.Contains('/'))
                return false;

            if (IsNumericSlashCredit(creditName))
                return false;

            return true;
        }


        // ------------------------------------------------------------
        // РАЗДЕЛЕНИЕ СОСТАВНОГО ИМЕНИ ПО "/"
        // ------------------------------------------------------------

        private static bool TrySplitSlashCredit(
            string creditName,
            out string[] parts)
        {
            parts = Array.Empty<string>();

            if (!IsSlashCompositeCredit(creditName))
                return false;

            string[] candidateParts =
                creditName.Split(
                    '/',
                    StringSplitOptions.None);

            if (candidateParts.Length < 2)
                return false;

            for (int i = 0; i < candidateParts.Length; i++)
            {
                candidateParts[i] =
                    candidateParts[i].Trim();

                if (candidateParts[i].Length == 0)
                    return false;
            }

            parts = candidateParts;

            return true;
        }


        // ------------------------------------------------------------
        // ПОИСК СУЩЕСТВУЮЩЕГО ARTISTID
        // ------------------------------------------------------------

        private ArtistLookupStatus TryResolveExistingArtistId(
            Guid trackId,
            string creditName,
            string normalizedName,
            IReadOnlyDictionary<Guid, List<ExistingArtistLink>>
                existingArtistLinks,
            IDictionary<string, IReadOnlyList<ArtistRecord>>
                artistCandidatesByName,
            IDictionary<string, Guid> createdArtistsByName,
            IDictionary<string, Guid> uniqueArtistsByName,
            out Guid? artistId,
            out string? resolutionError)
        {
            artistId = null;
            resolutionError = null;


            // --------------------------------------------------------
            // 1. ПРЕЖНЯЯ СВЯЗЬ ЭТОЙ КОМПОЗИЦИИ С ТОЧНЫМ CREDITNAME
            // --------------------------------------------------------

            if (existingArtistLinks.TryGetValue(
                trackId,
                out List<ExistingArtistLink>? oldLinks))
            {
                Guid[] exactCreditArtistIds =
                    oldLinks
                        .Where(link =>
                            !string.IsNullOrWhiteSpace(link.CreditName) &&
                            string.Equals(
                                ArtistNameNormalizer.Normalize(
                                    link.CreditName),
                                normalizedName,
                                StringComparison.Ordinal))
                        .Select(link => link.ArtistId)
                        .Distinct()
                        .ToArray();

                if (exactCreditArtistIds.Length > 1)
                {
                    resolutionError =
                        "Имя '" + creditName +
                        "' связано с несколькими прежними ArtistId.";

                    return ArtistLookupStatus.Ambiguous;
                }

                if (exactCreditArtistIds.Length == 1)
                {
                    artistId = exactCreditArtistIds[0];

                    return ArtistLookupStatus.Found;
                }
            }


            // --------------------------------------------------------
            // 2. ИСПОЛНИТЕЛЬ УЖЕ СОЗДАН В ТЕКУЩЕМ ИМПОРТЕ
            // --------------------------------------------------------

            if (createdArtistsByName.TryGetValue(
                normalizedName,
                out Guid createdArtistId))
            {
                artistId = createdArtistId;

                return ArtistLookupStatus.Found;
            }


            // --------------------------------------------------------
            // 3. УНИКАЛЬНОЕ СОВПАДЕНИЕ, НАЙДЕННОЕ РАНЕЕ
            // --------------------------------------------------------

            if (uniqueArtistsByName.TryGetValue(
                normalizedName,
                out Guid uniqueArtistId))
            {
                artistId = uniqueArtistId;

                return ArtistLookupStatus.Found;
            }


            // --------------------------------------------------------
            // 4. ПОИСК В БАЗЕ ПО ОСНОВНОМУ ИМЕНИ И ПСЕВДОНИМАМ
            // --------------------------------------------------------

            if (!artistCandidatesByName.TryGetValue(
                normalizedName,
                out IReadOnlyList<ArtistRecord>? candidates))
            {
                candidates =
                    _artistRepository.FindArtistsByName(
                        creditName);

                artistCandidatesByName.Add(
                    normalizedName,
                    candidates);
            }


            // --------------------------------------------------------
            // 5. СОВПАДЕНИЙ НЕТ
            // --------------------------------------------------------

            if (candidates.Count == 0)
                return ArtistLookupStatus.NotFound;


            // --------------------------------------------------------
            // 6. РОВНО ОДНО СОВПАДЕНИЕ
            // --------------------------------------------------------

            if (candidates.Count == 1)
            {
                artistId = candidates[0].ArtistId;

                uniqueArtistsByName[normalizedName] =
                    artistId.Value;

                return ArtistLookupStatus.Found;
            }


            // --------------------------------------------------------
            // 7. НЕСКОЛЬКО СОВПАДЕНИЙ
            // --------------------------------------------------------

            var candidateIds =
                candidates
                    .Select(artist => artist.ArtistId)
                    .ToHashSet();

            Guid[] linkedCandidateIds =
                existingArtistLinks.TryGetValue(
                    trackId,
                    out List<ExistingArtistLink>? existingLinks)
                    ? existingLinks
                        .Select(link => link.ArtistId)
                        .Where(candidateIds.Contains)
                        .Distinct()
                        .ToArray()
                    : Array.Empty<Guid>();

            if (linkedCandidateIds.Length == 1)
            {
                artistId = linkedCandidateIds[0];

                return ArtistLookupStatus.Found;
            }


            resolutionError =
                "Имя '" + creditName +
                "' соответствует нескольким исполнителям. " +
                "Существующая связь композиции не позволяет " +
                "выбрать одного из них однозначно.";

            return ArtistLookupStatus.Ambiguous;
        }


        // ------------------------------------------------------------
        // СОЗДАНИЕ НОВОГО ИСПОЛНИТЕЛЯ
        // ------------------------------------------------------------

        private static Guid CreateNewArtist(
            string creditName,
            string normalizedName,
            IDictionary<string, Guid> createdArtistsByName,
            ICollection<ArtistRecord> newArtists,
            DateTimeOffset importTimeUtc)
        {
            if (createdArtistsByName.TryGetValue(
                normalizedName,
                out Guid existingCreatedArtistId))
            {
                return existingCreatedArtistId;
            }

            var newArtist = new ArtistRecord
            {
                ArtistId = Guid.NewGuid(),

                Name = creditName.Trim(),

                AddedUtc = importTimeUtc
            };

            newArtists.Add(newArtist);

            createdArtistsByName.Add(
                normalizedName,
                newArtist.ArtistId);

            return newArtist.ArtistId;
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ВХОДНЫХ ДАННЫХ СКАНИРОВАНИЯ
        // ------------------------------------------------------------

        private static void ValidateScanTracks(
            IReadOnlyList<LibraryScannedTrack> scannedTracks)
        {
            if (scannedTracks == null)
            {
                throw new ArgumentNullException(
                    nameof(scannedTracks));
            }

            var trackIds =
                new HashSet<Guid>();

            var filePaths =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            foreach (LibraryScannedTrack scanned in scannedTracks)
            {
                if (scanned == null || scanned.Track == null)
                {
                    throw new InvalidOperationException(
                        "Результат сканирования содержит пустую композицию.");
                }

                TrackRecord track = scanned.Track;

                if (track.TrackId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        "TrackId композиции не может быть пустым.");
                }

                if (string.IsNullOrWhiteSpace(track.FilePath))
                {
                    throw new InvalidOperationException(
                        "Путь к физическому файлу не может быть пустым.");
                }

                if (!trackIds.Add(track.TrackId))
                {
                    throw new InvalidOperationException(
                        "В одном результате сканирования обнаружен " +
                        "повторяющийся TrackId.");
                }

                string path =
                    NormalizePath(track.FilePath);

                if (!filePaths.Add(path))
                {
                    throw new InvalidOperationException(
                        "В одном результате сканирования обнаружен " +
                        "повторяющийся путь к физическому файлу.");
                }
            }
        }


        // ------------------------------------------------------------
        // СОПОСТАВЛЕНИЕ КОМПОЗИЦИЙ С БАЗОЙ
        // ------------------------------------------------------------

        private static List<PreparedTrack> PrepareTracks(
            IReadOnlyList<LibraryScannedTrack> scannedTracks,
            IReadOnlyDictionary<Guid, TrackRecord> existingById,
            IReadOnlyDictionary<string, TrackRecord> existingByPath)
        {
            var result =
                new List<PreparedTrack>(scannedTracks.Count);

            var scannedByTrackId =
                scannedTracks.ToDictionary(
                    item => item.Track.TrackId);

            var legacyHashCounts =
                existingById.Values
                    .Where(track =>
                        string.IsNullOrWhiteSpace(
                            track.PhysicalFileIdentity) &&
                        !string.IsNullOrWhiteSpace(
                            track.ContentHashSha256))
                    .GroupBy(
                        track => track.ContentHashSha256!.Trim(),
                        StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        group => group.Key,
                        group => group.Count(),
                        StringComparer.OrdinalIgnoreCase);

            bool HasConfirmedIdentity(
                TrackRecord oldTrack,
                TrackRecord scannedTrack)
            {
                if (!string.IsNullOrWhiteSpace(
                    oldTrack.PhysicalFileIdentity))
                {
                    return
                        !string.IsNullOrWhiteSpace(
                            scannedTrack.PhysicalFileIdentity) &&
                        string.Equals(
                            oldTrack.PhysicalFileIdentity,
                            scannedTrack.PhysicalFileIdentity,
                            StringComparison.OrdinalIgnoreCase);
                }

                // Однократный переход старой БД без File ID:
                // SHA разрешён только при единственной старой записи
                // с таким содержимым. Повторяющиеся копии не угадываем.
                if (string.IsNullOrWhiteSpace(
                        oldTrack.ContentHashSha256) ||
                    string.IsNullOrWhiteSpace(
                        scannedTrack.ContentHashSha256))
                {
                    return false;
                }

                string hash =
                    oldTrack.ContentHashSha256.Trim();

                return
                    string.Equals(
                        hash,
                        scannedTrack.ContentHashSha256.Trim(),
                        StringComparison.OrdinalIgnoreCase) &&
                    legacyHashCounts.TryGetValue(
                        hash,
                        out int count) &&
                    count == 1;
            }

            foreach (LibraryScannedTrack scanned in scannedTracks)
            {
                TrackRecord scannedRecord =
                    scanned.Track;

                string path =
                    NormalizePath(scannedRecord.FilePath);

                TrackRecord? existing = null;

                if (existingByPath.TryGetValue(
                    path,
                    out TrackRecord? pathMatch))
                {
                    if (scannedRecord.TrackId == pathMatch.TrackId)
                    {
                        if (!HasConfirmedIdentity(
                            pathMatch,
                            scannedRecord))
                        {
                            throw new InvalidOperationException(
                                "Не удалось подтвердить, что физический файл " +
                                "по прежнему пути принадлежит этой записи. " +
                                "Сопоставление с прежним TrackId запрещено:\n" +
                                scannedRecord.FilePath);
                        }

                        existing = pathMatch;
                    }
                    else if (scanned.IsNew)
                    {
                        // Новый файл может занять прежний путь только тогда,
                        // когда старый владелец этого пути сам найден в
                        // текущем сканировании по другому пути и его физическая
                        // идентичность подтверждена.
                        //
                        // В таком случае новый файл получает свой новый
                        // TrackId, а старый сохраняет собственный TrackId
                        // на новом пути. Связи между ними не смешиваются.
                        bool pathOwnerMovesAway =
                            scannedByTrackId.TryGetValue(
                                pathMatch.TrackId,
                                out LibraryScannedTrack? movedOwner) &&
                            !string.Equals(
                                NormalizePath(movedOwner.Track.FilePath),
                                path,
                                StringComparison.OrdinalIgnoreCase) &&
                            HasConfirmedIdentity(
                                pathMatch,
                                movedOwner.Track);

                        if (!pathOwnerMovesAway)
                        {
                            throw new InvalidOperationException(
                                "Новый файл занял путь старой композиции, " +
                                "но прежний владелец не найден по другому пути. " +
                                "Сопоставление отменено:\n" +
                                scannedRecord.FilePath);
                        }

                        // Это самостоятельный новый физический файл.
                        // existing намеренно остаётся null.
                    }
                    else
                    {
                        // При перенумерации путь может временно принадлежать
                        // другой старой записи. Для новых баз требуется
                        // совпадение Windows File ID; для первой миграции
                        // старых записей допускается только уникальный SHA-256.
                        if (!existingById.TryGetValue(
                            scannedRecord.TrackId,
                            out TrackRecord? identityMatch) ||
                            !HasConfirmedIdentity(
                                identityMatch,
                                scannedRecord))
                        {
                            throw new InvalidOperationException(
                                "Путь композиции занят другой записью, а " +
                                "физическую идентичность перемещённого файла " +
                                "не удалось подтвердить:\n" +
                                scannedRecord.FilePath);
                        }

                        if (string.Equals(
                            pathMatch.PhysicalFileIdentity,
                            scannedRecord.PhysicalFileIdentity,
                            StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException(
                                "Один физический файл связан с разными TrackId. " +
                                "Синхронизация отменена:\n" +
                                scannedRecord.FilePath);
                        }

                        existing = identityMatch;
                    }
                }

                // Если путь изменился и не занят другой старой записью,
                // сверяем физический ID. У старой базы без File ID разрешён
                // только уникальный SHA-256 в качестве одноразового перехода.
                if (existing == null && !scanned.IsNew)
                {
                    if (!existingById.TryGetValue(
                        scannedRecord.TrackId,
                        out TrackRecord? identityMatch) ||
                        !HasConfirmedIdentity(
                            identityMatch,
                            scannedRecord))
                    {
                        throw new InvalidOperationException(
                            "Не удалось доказать, что файл с новым путём " +
                            "является тем же физическим файлом. " +
                            "Сохранение прежнего TrackId отменено:\n" +
                            scannedRecord.FilePath);
                    }

                    existing = identityMatch;
                }

                if (scanned.IsNew &&
                    existingById.ContainsKey(scannedRecord.TrackId))
                {
                    throw new InvalidOperationException(
                        "Новая композиция получила TrackId, который уже " +
                        "принадлежит другой записи SQLite:\n" +
                        scannedRecord.FilePath);
                }

                Guid effectiveTrackId =
                    existing?.TrackId ??
                    scannedRecord.TrackId;

                TrackRecord record;

                if (existing != null &&
                    !scanned.TagsReadSuccessfully)
                {
                    record =
                        MergeFileInformationWithExistingMetadata(
                            scannedRecord,
                            existing,
                            effectiveTrackId);
                }
                else
                {
                    record =
                        CopyTrackWithId(
                            scannedRecord,
                            effectiveTrackId);
                }

                result.Add(
                    new PreparedTrack(
                        scanned,
                        record,
                        existing));
            }

            return result;
        }


        private static TrackRecord
            MergeFileInformationWithExistingMetadata(
                TrackRecord scanned,
                TrackRecord existing,
                Guid effectiveTrackId)
        {
            return new TrackRecord
            {
                TrackId = effectiveTrackId,

                FilePath = scanned.FilePath,

                FileOrderNumber =
                    scanned.FileOrderNumber,

                FileSizeBytes =
                    scanned.FileSizeBytes,

                FileLastWriteTimeUtc =
                    scanned.FileLastWriteTimeUtc,

                PhysicalFileIdentity =
                    scanned.PhysicalFileIdentity,

                ContentHashSha256 =
                    scanned.ContentHashSha256,

                IsAvailable =
                    scanned.IsAvailable,

                Title = existing.Title,

                ArtistNames =
                    existing.ArtistNames,

                AlbumTitle =
                    existing.AlbumTitle,

                AlbumArtistNames =
                    existing.AlbumArtistNames,

                Year =
                    existing.Year,

                GenreNames =
                    existing.GenreNames,

                ComposerNames =
                    existing.ComposerNames,

                Comment =
                    existing.Comment,

                TagTrackNumber =
                    existing.TagTrackNumber,

                TagTrackCount =
                    existing.TagTrackCount,

                DiscNumber =
                    existing.DiscNumber,

                DiscCount =
                    existing.DiscCount,

                Duration =
                    existing.Duration,

                BitrateKbps =
                    existing.BitrateKbps,

                SampleRateHz =
                    existing.SampleRateHz,

                Channels =
                    existing.Channels,

                AddedUtc =
                    existing.AddedUtc,

                LastScannedUtc =
                    scanned.LastScannedUtc,

                LastScanError =
                    scanned.LastScanError
            };
        }


        // ------------------------------------------------------------
        // КОПИРОВАНИЕ TRACKRECORD С ДРУГИМ TRACKID
        // ------------------------------------------------------------

        private static TrackRecord CopyTrackWithId(
            TrackRecord source,
            Guid trackId)
        {
            if (source.TrackId == trackId)
                return source;

            return new TrackRecord
            {
                TrackId = trackId,

                FilePath = source.FilePath,

                FileOrderNumber = source.FileOrderNumber,
                FileSizeBytes = source.FileSizeBytes,
                FileLastWriteTimeUtc = source.FileLastWriteTimeUtc,

                PhysicalFileIdentity = source.PhysicalFileIdentity,

                ContentHashSha256 = source.ContentHashSha256,

                IsAvailable = source.IsAvailable,

                Title = source.Title,
                ArtistNames = source.ArtistNames,
                AlbumTitle = source.AlbumTitle,
                AlbumArtistNames = source.AlbumArtistNames,

                Year = source.Year,
                GenreNames = source.GenreNames,
                ComposerNames = source.ComposerNames,
                Comment = source.Comment,

                TagTrackNumber = source.TagTrackNumber,
                TagTrackCount = source.TagTrackCount,
                DiscNumber = source.DiscNumber,
                DiscCount = source.DiscCount,

                Duration = source.Duration,
                BitrateKbps = source.BitrateKbps,
                SampleRateHz = source.SampleRateHz,
                Channels = source.Channels,

                AddedUtc = source.AddedUtc,
                LastScannedUtc = source.LastScannedUtc,
                LastScanError = source.LastScanError
            };
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ СУЩЕСТВУЮЩИХ СВЯЗЕЙ TRACKARTISTS
        // ------------------------------------------------------------

        private Dictionary<Guid, List<ExistingArtistLink>>
            ReadExistingArtistLinks(
                IEnumerable<Guid> trackIds)
        {
            Guid[] ids =
                trackIds
                    .Where(id => id != Guid.Empty)
                    .Distinct()
                    .ToArray();

            var result =
                new Dictionary<Guid, List<ExistingArtistLink>>();

            if (ids.Length == 0)
                return result;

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
                        "$track" + i;

                    parameterNames.Add(parameterName);

                    command.Parameters.AddWithValue(
                        parameterName,
                        chunk[i].ToString("D"));
                }

                command.CommandText =
                    """
                    SELECT
                        TrackArtistId,
                        TrackId,
                        ArtistId,
                        CreditName

                    FROM TrackArtists

                    WHERE TrackId IN (
                    """
                    + string.Join(", ", parameterNames)
                    + ");";

                using SqliteDataReader reader =
                    command.ExecuteReader();

                while (reader.Read())
                {
                    Guid trackId =
                        Guid.Parse(reader.GetString(1));

                    var link =
                        new ExistingArtistLink(
                            Guid.Parse(reader.GetString(0)),
                            Guid.Parse(reader.GetString(2)),
                            reader.IsDBNull(3)
                                ? null
                                : reader.GetString(3));

                    if (!result.TryGetValue(
                        trackId,
                        out List<ExistingArtistLink>? links))
                    {
                        links = new List<ExistingArtistLink>();
                        result.Add(trackId, links);
                    }

                    links.Add(link);
                }
            }

            return result;
        }


        // ------------------------------------------------------------
        // ПОВТОРНОЕ ИСПОЛЬЗОВАНИЕ TRACKARTISTID
        // ------------------------------------------------------------

        private static Guid FindReusableTrackArtistId(
            Guid trackId,
            Guid artistId,
            string creditName,
            IReadOnlyDictionary<Guid, List<ExistingArtistLink>>
                existingArtistLinks,
            ISet<Guid> usedLinkIds)
        {
            if (!existingArtistLinks.TryGetValue(
                trackId,
                out List<ExistingArtistLink>? oldLinks))
            {
                return Guid.NewGuid();
            }


            ExistingArtistLink? exactMatch =
                oldLinks.FirstOrDefault(link =>
                    link.ArtistId == artistId &&
                    string.Equals(
                        link.CreditName,
                        creditName,
                        StringComparison.Ordinal) &&
                    !usedLinkIds.Contains(link.TrackArtistId));

            if (exactMatch != null)
                return exactMatch.TrackArtistId;


            ExistingArtistLink? artistMatch =
                oldLinks.FirstOrDefault(link =>
                    link.ArtistId == artistId &&
                    !usedLinkIds.Contains(link.TrackArtistId));

            return artistMatch?.TrackArtistId ??
                Guid.NewGuid();
        }


        // ------------------------------------------------------------
        // КОМПЕНСАЦИЯ ПРИ ОШИБКЕ ЗАПИСИ КОМПОЗИЦИЙ
        // ------------------------------------------------------------

        private void DeleteStagedArtists(
            IEnumerable<Guid> artistIds)
        {
            Guid[] ids =
                artistIds
                    .Where(id => id != Guid.Empty)
                    .Distinct()
                    .ToArray();

            if (ids.Length == 0)
                return;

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
                        "$artist" + i;

                    parameterNames.Add(parameterName);

                    command.Parameters.AddWithValue(
                        parameterName,
                        chunk[i].ToString("D"));
                }

                command.CommandText =
                    """
                    DELETE FROM Artists
                    WHERE ArtistId IN (
                    """
                    + string.Join(", ", parameterNames)
                    + ");";

                command.ExecuteNonQuery();
            }

            transaction.Commit();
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
