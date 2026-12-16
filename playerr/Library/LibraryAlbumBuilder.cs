
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace playerr.Library
{
    public sealed class LibraryAlbumBuildIssue
    {
        public string Stage { get; }

        public string Name { get; }

        public string? AlbumTitle { get; }

        public int AffectedTrackCount { get; }

        public bool IsBlocking { get; }

        public string Message { get; }

        internal LibraryAlbumBuildIssue(
            string stage,
            string name,
            string? albumTitle,
            int affectedTrackCount,
            bool isBlocking,
            string message)
        {
            Stage = stage;
            Name = name;
            AlbumTitle = albumTitle;
            AffectedTrackCount = affectedTrackCount;
            IsBlocking = isBlocking;
            Message = message;
        }
    }


    public sealed class LibraryAlbumBuildCandidate
    {
        public AlbumRecord Album { get; }

        public IReadOnlyList<AlbumArtistRecord> ArtistLinks { get; }

        public IReadOnlyList<AlbumTrackRecord> TrackLinks { get; }

        public IReadOnlyList<string> UnresolvedArtistNames { get; }

        public IReadOnlyList<string> AmbiguousArtistNames { get; }

        public int SourceTrackCount { get; }

        public int ExcludedPhysicalCopyCount { get; }

        public bool AlreadyExists { get; }

        public bool CanBePersisted =>
            UnresolvedArtistNames.Count == 0 &&
            AmbiguousArtistNames.Count == 0 &&
            (Album.IsCompilation || ArtistLinks.Count > 0) &&
            TrackLinks.Count > 0;

        internal LibraryAlbumBuildCandidate(
            AlbumRecord album,
            IReadOnlyList<AlbumArtistRecord> artistLinks,
            IReadOnlyList<AlbumTrackRecord> trackLinks,
            IReadOnlyList<string> unresolvedArtistNames,
            IReadOnlyList<string> ambiguousArtistNames,
            int sourceTrackCount,
            int excludedPhysicalCopyCount,
            bool alreadyExists)
        {
            Album = album;
            ArtistLinks = artistLinks;
            TrackLinks = trackLinks;
            UnresolvedArtistNames = unresolvedArtistNames;
            AmbiguousArtistNames = ambiguousArtistNames;
            SourceTrackCount = sourceTrackCount;
            ExcludedPhysicalCopyCount = excludedPhysicalCopyCount;
            AlreadyExists = alreadyExists;
        }
    }


    public sealed class LibraryAlbumBuildPreview
    {
        public int SourceTrackCount { get; }

        public int TracksWithoutAlbumTitle { get; }

        public int TracksWithoutAlbumArtist { get; }

        public int TracksWithUnresolvedAlbumArtists { get; }

        public int TracksWithAmbiguousAlbumArtists { get; }

        public int TracksIncludedInCandidates { get; }

        public int TracksNotIncludedInCandidates =>
            SourceTrackCount - TracksIncludedInCandidates;

        public int CandidateAlbumCount =>
            Albums.Count;

        public int ReadyAlbumCount =>
            Albums.Count(album => album.CanBePersisted);

        public int BlockedAlbumCount =>
            Albums.Count(album => !album.CanBePersisted);

        public int ExistingAlbumCount =>
            Albums.Count(album => album.AlreadyExists);

        public int NewAlbumCount =>
            Albums.Count(album => !album.AlreadyExists);

        public int AlbumArtistLinkCount =>
            Albums.Sum(album => album.ArtistLinks.Count);

        public int AlbumTrackLinkCount =>
            Albums.Sum(album => album.TrackLinks.Count);

        public int ExcludedPhysicalCopyCount =>
            Albums.Sum(album => album.ExcludedPhysicalCopyCount);

        public int BlockingIssueCount =>
            Issues.Count(issue => issue.IsBlocking);

        public int PotentialYearVariantGroupCount { get; }

        public IReadOnlyList<LibraryAlbumBuildCandidate> Albums { get; }

        public IReadOnlyList<LibraryAlbumBuildIssue> Issues { get; }

        public string EditionIdentityNote { get; }


        internal LibraryAlbumBuildPreview(
            int sourceTrackCount,
            int tracksWithoutAlbumTitle,
            int tracksWithoutAlbumArtist,
            int tracksWithUnresolvedAlbumArtists,
            int tracksWithAmbiguousAlbumArtists,
            int tracksIncludedInCandidates,
            int potentialYearVariantGroupCount,
            IReadOnlyList<LibraryAlbumBuildCandidate> albums,
            IReadOnlyList<LibraryAlbumBuildIssue> issues)
        {
            SourceTrackCount = sourceTrackCount;
            TracksWithoutAlbumTitle = tracksWithoutAlbumTitle;
            TracksWithoutAlbumArtist = tracksWithoutAlbumArtist;
            TracksWithUnresolvedAlbumArtists =
                tracksWithUnresolvedAlbumArtists;
            TracksWithAmbiguousAlbumArtists =
                tracksWithAmbiguousAlbumArtists;
            TracksIncludedInCandidates = tracksIncludedInCandidates;
            PotentialYearVariantGroupCount =
                potentialYearVariantGroupCount;
            Albums = albums;
            Issues = issues;

            EditionIdentityNote =
                "Ключ группировки использует нормализованное " +
                "название альбома, год и упорядоченный список " +
                "идентифицированных исполнителей альбома. " +
                "Если два разных издания имеют одинаковые " +
                "значения этих полей, текущие теги не позволяют " +
                "надёжно различить их. Для этого потребуются " +
                "штрихкод, каталожный номер или внешний " +
                "идентификатор выпуска.";
        }
    }


    /// <summary>
    /// Предварительно группирует физические композиции
    /// в кандидаты музыкальных альбомов.
    ///
    /// BuildPreview() не записывает альбомы и связи в SQLite.
    ///
    /// Существующие AlbumId повторно используются при точном
    /// совпадении нормализованного названия альбома, года
    /// и упорядоченного набора ArtistId из AlbumArtists.
    ///
    /// Композиции объединяются по полному названию трека
    /// и полному набору TrackArtists, без учёта порядка
    /// перечисления исполнителей композиции.
    ///
    /// Физические файлы и TrackId не удаляются.
    /// </summary>
    public sealed class LibraryAlbumBuilder
    {
        private readonly LibraryDatabase _database;

        private readonly TrackRepository _trackRepository;

        private readonly ArtistRepository _artistRepository;

        private readonly AlbumRepository _albumRepository;


        // ------------------------------------------------------------
        // ОБОЗНАЧЕНИЯ СБОРНИКОВ
        // ------------------------------------------------------------

        private static readonly HashSet<string>
            CompilationArtistLabels =
                new(StringComparer.Ordinal)
                {
                    "VARIOUS ARTISTS",
                    "VARIOUS ARTIST",
                    "РАЗНЫЕ ИСПОЛНИТЕЛИ"
                };


        // ------------------------------------------------------------
        // ЯВНО ПОДТВЕРЖДЁННЫЕ ВАРИАНТЫ ИМЁН ИСПОЛНИТЕЛЕЙ
        // ------------------------------------------------------------

        private static readonly IReadOnlyDictionary<string, string>
            ExplicitArtistAliases =
                new Dictionary<string, string>(
                    StringComparer.Ordinal)
                {
                    ["\u041C\u0410\u041AS\u0418\u041C"] = "Maksim",
                    ["RAKHIM"] = "Рахим",
                    ["MUSTELIDE"] = "Mustelide (2016)",
                    ["PRA(KILLA'GRAMM)"] = "Pra(Killa’Gramm)"
                };


        // ------------------------------------------------------------
        // ВНУТРЕННИЕ МОДЕЛИ
        // ------------------------------------------------------------

        private sealed class ResolvedArtistCredit
        {
            public string SourceName { get; }

            public string NormalizedSourceName { get; }

            public Guid? ArtistId { get; }

            public bool IsAmbiguous { get; }

            public bool IsCompilationMarker { get; }

            public IReadOnlyList<Guid> AmbiguousArtistIds { get; }

            public string IdentityToken { get; }

            public ResolvedArtistCredit(
                string sourceName,
                string normalizedSourceName,
                Guid? artistId,
                bool isAmbiguous,
                IReadOnlyList<Guid> ambiguousArtistIds,
                bool isCompilationMarker = false)
            {
                SourceName = sourceName;
                NormalizedSourceName = normalizedSourceName;
                ArtistId = artistId;
                IsAmbiguous = isAmbiguous;
                IsCompilationMarker = isCompilationMarker;
                AmbiguousArtistIds = ambiguousArtistIds;

                if (isCompilationMarker)
                {
                    IdentityToken = "COMPILATION";
                }
                else if (artistId.HasValue)
                {
                    IdentityToken =
                        "ID:" + artistId.Value.ToString("D");
                }
                else if (isAmbiguous)
                {
                    IdentityToken =
                        "AMBIGUOUS:" +
                        normalizedSourceName +
                        ":" +
                        string.Join(
                            ",",
                            ambiguousArtistIds
                                .OrderBy(id => id)
                                .Select(id => id.ToString("N")));
                }
                else
                {
                    IdentityToken =
                        "UNRESOLVED:" +
                        normalizedSourceName;
                }
            }
        }


        private sealed class TrackWithCredits
        {
            public TrackRecord Track { get; }

            public IReadOnlyList<ResolvedArtistCredit> Credits { get; }

            public IReadOnlyList<Guid> TrackArtistIds { get; }

            public TrackWithCredits(
                TrackRecord track,
                IReadOnlyList<ResolvedArtistCredit> credits,
                IReadOnlyList<Guid> trackArtistIds)
            {
                Track = track;
                Credits = credits;
                TrackArtistIds = trackArtistIds;
            }
        }


        private sealed class AlbumGroup
        {
            public string Key { get; }

            public string BaseKey { get; }

            public uint? Year { get; }

            public List<TrackWithCredits> Tracks { get; } = new();

            public AlbumGroup(
                string key,
                string baseKey,
                uint? year)
            {
                Key = key;
                BaseKey = baseKey;
                Year = year;
            }
        }


        // ------------------------------------------------------------
        // КОНСТРУКТОР
        // ------------------------------------------------------------

        public LibraryAlbumBuilder(
            LibraryDatabase database)
        {
            if (database == null)
            {
                throw new ArgumentNullException(
                    nameof(database));
            }

            _database = database;

            _trackRepository =
                new TrackRepository(database);

            _artistRepository =
                new ArtistRepository(database);

            _albumRepository =
                new AlbumRepository(database);
        }


        // ------------------------------------------------------------
        // ПРЕДВАРИТЕЛЬНОЕ ПОСТРОЕНИЕ КАТАЛОГА
        // ------------------------------------------------------------

        public LibraryAlbumBuildPreview BuildPreview()
        {
            IReadOnlyList<TrackRecord> tracks =
                _trackRepository.GetTracksOrdered(
                    includeCopies: true);

            IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>
                trackArtistIds =
                    ReadTrackArtistIds();


            // Существующие альбомы индексируются по содержательной
            // идентичности, а не только по сгенерированному AlbumId.
            //
            // Благодаря этому ранее сохранённые AlbumId остаются
            // неизменными, даже если исходный алгоритм генерации
            // GUID отличался от текущего.

            IReadOnlyDictionary<string, IReadOnlyList<AlbumRecord>>
                existingAlbumsByIdentity =
                    ReadExistingAlbumsByIdentity();


            var artistLookupCache =
                new Dictionary<string, IReadOnlyList<ArtistRecord>>(
                    StringComparer.Ordinal);


            var groups =
                new Dictionary<string, AlbumGroup>(
                    StringComparer.Ordinal);

            int tracksWithoutAlbumTitle = 0;
            int tracksWithoutAlbumArtist = 0;
            int tracksIncludedInGroups = 0;

            foreach (TrackRecord track in tracks)
            {
                if (string.IsNullOrWhiteSpace(track.AlbumTitle))
                {
                    tracksWithoutAlbumTitle++;
                    continue;
                }

                IReadOnlyList<ResolvedArtistCredit> credits =
                    ResolveAlbumArtists(
                        track.AlbumArtistNames,
                        artistLookupCache);

                if (credits.Count == 0)
                {
                    tracksWithoutAlbumArtist++;
                    continue;
                }

                string normalizedTitle =
                    NormalizeGroupingText(
                        track.AlbumTitle);

                string baseKey =
                    BuildBaseGroupKey(
                        normalizedTitle,
                        credits);

                string key =
                    BuildGroupKey(
                        baseKey,
                        track.Year);

                if (!groups.TryGetValue(
                    key,
                    out AlbumGroup? group))
                {
                    group =
                        new AlbumGroup(
                            key,
                            baseKey,
                            track.Year);

                    groups.Add(key, group);
                }

                trackArtistIds.TryGetValue(
                    track.TrackId,
                    out IReadOnlyList<Guid>? compositionArtists);

                group.Tracks.Add(
                    new TrackWithCredits(
                        track,
                        credits,
                        compositionArtists ?? Array.Empty<Guid>()));

                tracksIncludedInGroups++;
            }


            int tracksWithUnresolvedAlbumArtists = 0;
            int tracksWithAmbiguousAlbumArtists = 0;

            var issues =
                new List<LibraryAlbumBuildIssue>();

            if (tracksWithoutAlbumTitle > 0)
            {
                issues.Add(
                    new LibraryAlbumBuildIssue(
                        stage: "Название альбома",
                        name: string.Empty,
                        albumTitle: null,
                        affectedTrackCount: tracksWithoutAlbumTitle,
                        isBlocking: false,
                        message:
                            "Композиции не имеют названия альбома " +
                            "и не могут быть автоматически сгруппированы."));
            }

            if (tracksWithoutAlbumArtist > 0)
            {
                issues.Add(
                    new LibraryAlbumBuildIssue(
                        stage: "Исполнитель альбома",
                        name: string.Empty,
                        albumTitle: null,
                        affectedTrackCount: tracksWithoutAlbumArtist,
                        isBlocking: true,
                        message:
                            "Для композиций отсутствует AlbumArtistNames. " +
                            "Исполнители самих композиций не используются " +
                            "как автоматическая замена исполнителям альбома."));
            }


            var candidates =
                new List<LibraryAlbumBuildCandidate>(
                    groups.Count);

            var generatedAlbumIds =
                new HashSet<Guid>();

            foreach (AlbumGroup group in groups.Values)
            {
                LibraryAlbumBuildCandidate candidate =
                    BuildCandidate(
                        group,
                        existingAlbumsByIdentity);

                if (!generatedAlbumIds.Add(
                    candidate.Album.AlbumId))
                {
                    throw new InvalidOperationException(
                        "Обнаружено совпадение AlbumId у разных " +
                        "кандидатов альбомов. Сохранение каталога " +
                        "небезопасно до устранения неоднозначности.");
                }

                candidates.Add(candidate);

                if (candidate.UnresolvedArtistNames.Count > 0)
                {
                    tracksWithUnresolvedAlbumArtists +=
                        candidate.SourceTrackCount;

                    foreach (string artistName
                        in candidate.UnresolvedArtistNames)
                    {
                        issues.Add(
                            new LibraryAlbumBuildIssue(
                                stage: "Исполнитель не найден",
                                name: artistName,
                                albumTitle: candidate.Album.Title,
                                affectedTrackCount:
                                    candidate.SourceTrackCount,
                                isBlocking: true,
                                message:
                                    "Исполнитель '" +
                                    artistName +
                                    "' не найден среди существующих " +
                                    "ArtistRecord. Автоматически создавать " +
                                    "нового исполнителя построитель не будет."));
                    }
                }

                if (candidate.AmbiguousArtistNames.Count > 0)
                {
                    tracksWithAmbiguousAlbumArtists +=
                        candidate.SourceTrackCount;

                    foreach (string artistName
                        in candidate.AmbiguousArtistNames)
                    {
                        issues.Add(
                            new LibraryAlbumBuildIssue(
                                stage: "Неоднозначный исполнитель",
                                name: artistName,
                                albumTitle: candidate.Album.Title,
                                affectedTrackCount:
                                    candidate.SourceTrackCount,
                                isBlocking: true,
                                message:
                                    "Имя '" +
                                    artistName +
                                    "' соответствует нескольким " +
                                    "исполнителям. Автоматически выбирать " +
                                    "одного из них запрещено."));
                    }
                }
            }


            int potentialYearVariantGroupCount =
                groups.Values
                    .GroupBy(
                        group => group.BaseKey,
                        StringComparer.Ordinal)
                    .Count(groupSet =>
                        groupSet
                            .Select(group => group.Year)
                            .Distinct()
                            .Count() > 1);


            LibraryAlbumBuildCandidate[] orderedCandidates =
                candidates
                    .OrderBy(
                        candidate => candidate.Album.Title,
                        StringComparer.OrdinalIgnoreCase)
                    .ThenBy(
                        candidate => candidate.Album.Year)
                    .ThenBy(
                        candidate => candidate.Album.AlbumId)
                    .ToArray();

            return new LibraryAlbumBuildPreview(
                sourceTrackCount: tracks.Count,
                tracksWithoutAlbumTitle: tracksWithoutAlbumTitle,
                tracksWithoutAlbumArtist: tracksWithoutAlbumArtist,
                tracksWithUnresolvedAlbumArtists:
                    tracksWithUnresolvedAlbumArtists,
                tracksWithAmbiguousAlbumArtists:
                    tracksWithAmbiguousAlbumArtists,
                tracksIncludedInCandidates:
                    tracksIncludedInGroups,
                potentialYearVariantGroupCount:
                    potentialYearVariantGroupCount,
                albums: orderedCandidates,
                issues: issues.ToArray());
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ПОЛНОГО НАБОРА ИСПОЛНИТЕЛЕЙ КОМПОЗИЦИЙ
        // ------------------------------------------------------------

        private IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>
            ReadTrackArtistIds()
        {
            _database.Initialize();

            var result =
                new Dictionary<Guid, List<Guid>>();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT TrackId, ArtistId
                FROM TrackArtists
                ORDER BY TrackId COLLATE NOCASE, Position, TrackArtistId;
                """;

            using SqliteDataReader reader =
                command.ExecuteReader();

            while (reader.Read())
            {
                Guid trackId =
                    Guid.Parse(reader.GetString(0));

                Guid artistId =
                    Guid.Parse(reader.GetString(1));

                if (!result.TryGetValue(
                    trackId,
                    out List<Guid>? artistIds))
                {
                    artistIds = new List<Guid>();
                    result.Add(trackId, artistIds);
                }

                if (!artistIds.Contains(artistId))
                    artistIds.Add(artistId);
            }

            return result.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<Guid>)pair.Value.ToArray());
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ИСПОЛНИТЕЛЕЙ СОХРАНЁННЫХ АЛЬБОМОВ
        // ------------------------------------------------------------

        private IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>
            ReadAlbumArtistIds()
        {
            _database.Initialize();

            var result =
                new Dictionary<Guid, List<Guid>>();

            using SqliteConnection connection =
                _database.OpenConnection();

            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT AlbumId, ArtistId
                FROM AlbumArtists
                ORDER BY AlbumId COLLATE NOCASE, Position, AlbumArtistId;
                """;

            using SqliteDataReader reader =
                command.ExecuteReader();

            while (reader.Read())
            {
                Guid albumId =
                    Guid.Parse(reader.GetString(0));

                Guid artistId =
                    Guid.Parse(reader.GetString(1));

                if (!result.TryGetValue(
                    albumId,
                    out List<Guid>? artistIds))
                {
                    artistIds = new List<Guid>();
                    result.Add(albumId, artistIds);
                }

                if (!artistIds.Contains(artistId))
                    artistIds.Add(artistId);
            }

            return result.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<Guid>)pair.Value.ToArray());
        }


        // ------------------------------------------------------------
        // ИНДЕКС СУЩЕСТВУЮЩИХ АЛЬБОМОВ ПО СОДЕРЖАТЕЛЬНОЙ ИДЕНТИЧНОСТИ
        // ------------------------------------------------------------

        private IReadOnlyDictionary<string, IReadOnlyList<AlbumRecord>>
            ReadExistingAlbumsByIdentity()
        {
            IReadOnlyList<AlbumRecord> existingAlbums =
                _albumRepository.GetAlbumsOrdered();

            IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>
                existingArtistIds =
                    ReadAlbumArtistIds();


            var grouped =
                new Dictionary<string, List<AlbumRecord>>(
                    StringComparer.Ordinal);


            foreach (AlbumRecord album in existingAlbums)
            {
                IReadOnlyList<Guid> artistIds =
                    existingArtistIds.TryGetValue(
                        album.AlbumId,
                        out IReadOnlyList<Guid>? storedArtistIds)
                            ? storedArtistIds
                            : Array.Empty<Guid>();


                var identityTokens =
                    new List<string>(artistIds.Count + 1);

                foreach (Guid artistId in artistIds)
                {
                    identityTokens.Add(
                        "ID:" + artistId.ToString("D"));
                }


                // В сохранённой модели Various Artists может
                // быть представлен сборником без AlbumArtist-связей.
                // В этом случае используем специальный токен,
                // соответствующий маркеру в AlbumArtistNames.
                //
                // Если у альбома есть реальные AlbumArtist-связи,
                // они и определяют его идентичность. Один только
                // IsCompilation не добавляет дополнительный токен:
                // это важно для обычных альбомов, помеченных сборниками.

                if (identityTokens.Count == 0 &&
                    album.IsCompilation)
                {
                    identityTokens.Add("COMPILATION");
                }


                string normalizedTitle =
                    NormalizeGroupingText(album.Title);

                string baseKey =
                    BuildBaseGroupKey(
                        normalizedTitle,
                        identityTokens);

                string groupKey =
                    BuildGroupKey(
                        baseKey,
                        album.Year);


                if (!grouped.TryGetValue(
                    groupKey,
                    out List<AlbumRecord>? matches))
                {
                    matches =
                        new List<AlbumRecord>();

                    grouped.Add(
                        groupKey,
                        matches);
                }

                matches.Add(album);
            }


            return grouped.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<AlbumRecord>)
                    pair.Value
                        .OrderBy(album => album.AlbumId)
                        .ToArray(),
                StringComparer.Ordinal);
        }


        // ------------------------------------------------------------
        // ИДЕНТИЧНОСТЬ КОМПОЗИЦИИ ВНУТРИ ОДНОГО АЛЬБОМА
        // ------------------------------------------------------------

        private static string BuildCompositionIdentity(
            TrackWithCredits item)
        {
            string normalizedTitle =
                NormalizeGroupingText(
                    item.Track.Title);

            Guid[] artistIds =
                item.TrackArtistIds
                    .Distinct()
                    .OrderBy(id => id)
                    .ToArray();

            // При отсутствии TrackArtists не объединяем записи
            // автоматически: для них недостаточно данных.
            if (artistIds.Length == 0)
            {
                return
                    "UNRESOLVED-TRACK:" +
                    item.Track.TrackId.ToString("D");
            }

            var key =
                new StringBuilder();

            AppendKeyPart(
                key,
                "TITLE",
                normalizedTitle);

            key.Append("|ARTISTS:")
                .Append(
                    artistIds.Length.ToString(
                        CultureInfo.InvariantCulture));

            foreach (Guid artistId in artistIds)
            {
                AppendKeyPart(
                    key,
                    "ARTIST",
                    artistId.ToString("D"));
            }

            return key.ToString();
        }


        // ------------------------------------------------------------
        // ПОСТРОЕНИЕ ОДНОГО КАНДИДАТА
        // ------------------------------------------------------------

        private static LibraryAlbumBuildCandidate BuildCandidate(
            AlbumGroup group,
            IReadOnlyDictionary<string, IReadOnlyList<AlbumRecord>>
                existingAlbumsByIdentity)
        {
            TrackWithCredits firstTrack =
                group.Tracks[0];

            string displayTitle =
                SelectMostCommonDisplayText(
                    group.Tracks.Select(
                        item => item.Track.AlbumTitle
                            ?? string.Empty));

            if (string.IsNullOrWhiteSpace(displayTitle))
            {
                throw new InvalidOperationException(
                    "Не удалось определить отображаемое название альбома.");
            }


            bool isCompilation =
                firstTrack.Credits.Any(
                    credit => credit.IsCompilationMarker);


            // В первую очередь ищем существующую запись по полному
            // ключу альбома: название + год + упорядоченные ArtistId.
            //
            // Это сохраняет прежний AlbumId даже тогда, когда GUID
            // был создан старой версией алгоритма.
            //
            // Если найдено несколько старых записей с одинаковой
            // идентичностью, не выбираем одну произвольно.

            Guid albumId;
            bool alreadyExists;

            if (existingAlbumsByIdentity.TryGetValue(
                group.Key,
                out IReadOnlyList<AlbumRecord>? existingMatches))
            {
                if (existingMatches.Count != 1)
                {
                    string conflictingIds =
                        string.Join(
                            ", ",
                            existingMatches.Select(
                                album => album.AlbumId.ToString("D")));

                    throw new InvalidOperationException(
                        "В базе найдено несколько альбомов с одной " +
                        "содержательной идентичностью. Автоматически " +
                        "выбирать AlbumId небезопасно. " +
                        $"Название: '{displayTitle}'. " +
                        $"Год: {FormatYear(group.Year)}. " +
                        $"AlbumId: {conflictingIds}");
                }

                albumId =
                    existingMatches[0].AlbumId;

                alreadyExists = true;
            }
            else
            {
                albumId =
                    CreateDeterministicGuid(
                        "PLAYERR|ALBUM|V1|" + group.Key);

                alreadyExists = false;
            }


            DateTimeOffset addedUtc =
                group.Tracks
                    .Min(item => item.Track.AddedUtc);

            var album =
                new AlbumRecord
                {
                    AlbumId = albumId,
                    Title = displayTitle,
                    SortTitle = displayTitle,
                    Year = group.Year,
                    EditionDescription = null,
                    ReleaseCountry = null,
                    RecordLabel = null,
                    CatalogNumber = null,
                    Barcode = null,
                    IsCompilation = isCompilation,
                    MusicBrainzReleaseId = null,
                    MusicBrainzReleaseGroupId = null,
                    Comment = null,
                    AddedUtc = addedUtc,
                    LastUpdatedUtc = null
                };


            var artistLinks =
                new List<AlbumArtistRecord>();

            var unresolvedNames =
                new Dictionary<string, string>(
                    StringComparer.Ordinal);

            var ambiguousNames =
                new Dictionary<string, string>(
                    StringComparer.Ordinal);

            for (int position = 0;
                 position < firstTrack.Credits.Count;
                 position++)
            {
                ResolvedArtistCredit credit =
                    firstTrack.Credits[position];

                if (credit.IsCompilationMarker)
                    continue;


                if (!credit.ArtistId.HasValue)
                {
                    if (credit.IsAmbiguous)
                    {
                        ambiguousNames.TryAdd(
                            credit.NormalizedSourceName,
                            credit.SourceName);
                    }
                    else
                    {
                        unresolvedNames.TryAdd(
                            credit.NormalizedSourceName,
                            credit.SourceName);
                    }

                    continue;
                }

                string creditName =
                    SelectMostCommonDisplayText(
                        group.Tracks.Select(
                            item => item.Credits[position].SourceName));

                artistLinks.Add(
                    new AlbumArtistRecord
                    {
                        AlbumArtistId =
                            CreateDeterministicGuid(
                                "PLAYERR|ALBUMARTIST|V1|" +
                                albumId.ToString("D") +
                                "|" +
                                position.ToString(
                                    CultureInfo.InvariantCulture) +
                                "|" +
                                credit.ArtistId.Value.ToString("D")),

                        AlbumId = albumId,
                        ArtistId = credit.ArtistId.Value,
                        Position = artistLinks.Count + 1,
                        CreditName = creditName
                    });
            }


            // Копии определяются по полному названию композиции
            // и полному набору TrackArtists.
            //
            // SHA-256 файла здесь не используется.
            //
            // Представитель выбирается по минимальному числовому
            // префиксу имени файла. Файлы без номера идут после
            // всех файлов с числовым префиксом.

            var representativesByComposition =
                group.Tracks
                    .GroupBy(
                        BuildCompositionIdentity,
                        StringComparer.Ordinal)
                    .Select(
                        compositionGroup =>
                            compositionGroup
                                .OrderBy(
                                    item =>
                                        item.Track.FileOrderNumber.HasValue
                                            ? 0
                                            : 1)
                                .ThenBy(
                                    item =>
                                        item.Track.FileOrderNumber
                                        ?? long.MaxValue)
                                .ThenBy(
                                    item => item.Track.FilePath,
                                    StringComparer.OrdinalIgnoreCase)
                                .ThenBy(
                                    item => item.Track.TrackId)
                                .First())
                    .ToArray();

            int excludedPhysicalCopies =
                group.Tracks.Count -
                representativesByComposition.Length;


            // Существующий порядок альбома сохраняется:
            // DiscNumber, TagTrackNumber, затем прежний порядок
            // по FileOrderNumber по убыванию.

            TrackWithCredits[] orderedTracks =
                representativesByComposition
                    .OrderBy(
                        item => item.Track.DiscNumber ?? 1U)
                    .ThenBy(
                        item =>
                            item.Track.TagTrackNumber.HasValue
                                ? 0
                                : 1)
                    .ThenBy(
                        item =>
                            item.Track.TagTrackNumber
                            ?? uint.MaxValue)
                    .ThenByDescending(
                        item =>
                            item.Track.FileOrderNumber.HasValue)
                    .ThenByDescending(
                        item =>
                            item.Track.FileOrderNumber
                            ?? long.MinValue)
                    .ThenBy(
                        item => item.Track.FilePath,
                        StringComparer.OrdinalIgnoreCase)
                    .ThenBy(
                        item => item.Track.TrackId)
                    .ToArray();


            var trackLinks =
                new List<AlbumTrackRecord>(
                    orderedTracks.Length);

            for (int i = 0;
                 i < orderedTracks.Length;
                 i++)
            {
                TrackRecord track =
                    orderedTracks[i].Track;

                trackLinks.Add(
                    new AlbumTrackRecord
                    {
                        AlbumTrackId =
                            CreateDeterministicGuid(
                                "PLAYERR|ALBUMTRACK|V1|" +
                                albumId.ToString("D") +
                                "|" +
                                track.TrackId.ToString("D")),

                        AlbumId = albumId,
                        TrackId = track.TrackId,
                        Position = i + 1,
                        DiscNumber = track.DiscNumber,
                        TrackNumber = track.TagTrackNumber,
                        AddedUtc = track.AddedUtc
                    });
            }


            return new LibraryAlbumBuildCandidate(
                album,
                artistLinks.ToArray(),
                trackLinks.ToArray(),
                unresolvedNames.Values.ToArray(),
                ambiguousNames.Values.ToArray(),
                group.Tracks.Count,
                excludedPhysicalCopies,
                alreadyExists);
        }


        // ------------------------------------------------------------
        // СОПОСТАВЛЕНИЕ ИМЁН ИСПОЛНИТЕЛЕЙ АЛЬБОМА
        // ------------------------------------------------------------

        private IReadOnlyList<ResolvedArtistCredit>
            ResolveAlbumArtists(
                IReadOnlyList<string>? sourceNames,
                IDictionary<string, IReadOnlyList<ArtistRecord>>
                    lookupCache)
        {
            if (sourceNames == null ||
                sourceNames.Count == 0)
            {
                return Array.Empty<ResolvedArtistCredit>();
            }

            var result =
                new List<ResolvedArtistCredit>();

            var seenArtistIds =
                new HashSet<Guid>();

            var seenUnresolvedNames =
                new HashSet<string>(
                    StringComparer.Ordinal);

            bool compilationMarkerAdded = false;


            foreach (string? sourceName in sourceNames)
            {
                if (string.IsNullOrWhiteSpace(sourceName))
                    continue;

                string displayName =
                    sourceName.Trim();

                string normalizedName =
                    NormalizeGroupingText(displayName);

                if (normalizedName.Length == 0)
                    continue;


                // ----------------------------------------------------
                // 1. РАСПОЗНАВАНИЕ ОБОЗНАЧЕНИЙ СБОРНИКОВ
                // ----------------------------------------------------

                if (IsCompilationArtistLabel(normalizedName))
                {
                    if (!compilationMarkerAdded)
                    {
                        result.Add(
                            new ResolvedArtistCredit(
                                displayName,
                                normalizedName,
                                artistId: null,
                                isAmbiguous: false,
                                ambiguousArtistIds:
                                    Array.Empty<Guid>(),
                                isCompilationMarker: true));

                        compilationMarkerAdded = true;
                    }

                    continue;
                }


                // ----------------------------------------------------
                // 2. СНАЧАЛА ИЩЕМ ВСЮ СТРОКУ ЦЕЛИКОМ
                // ----------------------------------------------------

                IReadOnlyList<ArtistRecord> wholeMatches =
                    FindArtistsCached(
                        displayName,
                        lookupCache);

                if (wholeMatches.Count == 1)
                {
                    ArtistRecord artist =
                        wholeMatches[0];

                    if (seenArtistIds.Add(artist.ArtistId))
                    {
                        result.Add(
                            new ResolvedArtistCredit(
                                displayName,
                                normalizedName,
                                artist.ArtistId,
                                isAmbiguous: false,
                                ambiguousArtistIds:
                                    Array.Empty<Guid>()));
                    }

                    continue;
                }

                if (wholeMatches.Count > 1)
                {
                    AddUnresolvedCredit(
                        result,
                        seenUnresolvedNames,
                        displayName,
                        normalizedName,
                        isAmbiguous: true,
                        ambiguousArtistIds:
                            wholeMatches
                                .Select(artist => artist.ArtistId)
                                .OrderBy(id => id)
                                .ToArray());

                    continue;
                }


                // ----------------------------------------------------
                // 3. ЕСЛИ ЦЕЛИКОМ НЕ НАЙДЕНО, ПРОБУЕМ РАЗДЕЛИТЬ
                // ----------------------------------------------------

                if (TryResolveCompositeCredit(
                    displayName,
                    lookupCache,
                    out IReadOnlyList<ResolvedArtistCredit>
                        splitCredits))
                {
                    foreach (ResolvedArtistCredit splitCredit
                        in splitCredits)
                    {
                        if (!splitCredit.ArtistId.HasValue)
                        {
                            throw new InvalidOperationException(
                                "В успешно разобранном составном " +
                                "кредите отсутствует ArtistId.");
                        }

                        if (seenArtistIds.Add(
                            splitCredit.ArtistId.Value))
                        {
                            result.Add(splitCredit);
                        }
                    }

                    continue;
                }


                // ----------------------------------------------------
                // 4. СОХРАНЯЕМ ИСХОДНОЕ ИМЯ КАК НЕНАЙДЕННОЕ
                // ----------------------------------------------------

                AddUnresolvedCredit(
                    result,
                    seenUnresolvedNames,
                    displayName,
                    normalizedName,
                    isAmbiguous: false,
                    ambiguousArtistIds:
                        Array.Empty<Guid>());
            }

            return result;
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ОБОЗНАЧЕНИЯ СБОРНИКА
        // ------------------------------------------------------------

        private static bool IsCompilationArtistLabel(
            string normalizedName)
        {
            return CompilationArtistLabels.Contains(
                normalizedName);
        }


        // ------------------------------------------------------------
        // ПОИСК ИСПОЛНИТЕЛЯ С КЭШИРОВАНИЕМ
        // ------------------------------------------------------------

        private IReadOnlyList<ArtistRecord> FindArtistsCached(
            string name,
            IDictionary<string, IReadOnlyList<ArtistRecord>>
                lookupCache)
        {
            string normalizedName =
                NormalizeGroupingText(name);

            if (!lookupCache.TryGetValue(
                normalizedName,
                out IReadOnlyList<ArtistRecord>? matches))
            {
                string lookupName =
                    ExplicitArtistAliases.TryGetValue(
                        normalizedName,
                        out string? canonicalName)
                            ? canonicalName
                            : name;

                matches =
                    _artistRepository.FindArtistsByName(
                        lookupName);

                lookupCache.Add(
                    normalizedName,
                    matches);
            }

            return matches;
        }


        // ------------------------------------------------------------
        // РАЗДЕЛЕНИЕ СОСТАВНОГО КРЕДИТА
        // ------------------------------------------------------------

        private bool TryResolveCompositeCredit(
            string sourceName,
            IDictionary<string, IReadOnlyList<ArtistRecord>>
                lookupCache,
            out IReadOnlyList<ResolvedArtistCredit> credits)
        {
            credits =
                Array.Empty<ResolvedArtistCredit>();

            string[] parts =
                Regex.Split(
                    sourceName,
                    @"\s*(?:,|;|&|\bfeat(?:uring)?\.?|\bft\.?)\s*",
                    RegexOptions.IgnoreCase |
                    RegexOptions.CultureInvariant)
                .Select(part => part.Trim())
                .Where(part => part.Length > 0)
                .ToArray();

            if (parts.Length < 2)
                return false;

            var resolvedCredits =
                new List<ResolvedArtistCredit>(
                    parts.Length);

            var usedArtistIds =
                new HashSet<Guid>();

            foreach (string part in parts)
            {
                string normalizedPart =
                    NormalizeGroupingText(part);

                if (normalizedPart.Length == 0)
                    return false;

                IReadOnlyList<ArtistRecord> matches =
                    FindArtistsCached(
                        part,
                        lookupCache);

                if (matches.Count != 1)
                    return false;

                ArtistRecord artist =
                    matches[0];

                if (!usedArtistIds.Add(artist.ArtistId))
                    return false;

                resolvedCredits.Add(
                    new ResolvedArtistCredit(
                        part,
                        normalizedPart,
                        artist.ArtistId,
                        isAmbiguous: false,
                        ambiguousArtistIds:
                            Array.Empty<Guid>()));
            }

            credits =
                resolvedCredits.ToArray();

            return true;
        }


        // ------------------------------------------------------------
        // ДОБАВЛЕНИЕ НЕРАЗРЕШЁННОГО ИЛИ НЕОДНОЗНАЧНОГО КРЕДИТА
        // ------------------------------------------------------------

        private static void AddUnresolvedCredit(
            ICollection<ResolvedArtistCredit> result,
            ISet<string> seenNames,
            string displayName,
            string normalizedName,
            bool isAmbiguous,
            IReadOnlyList<Guid> ambiguousArtistIds)
        {
            string identity =
                (isAmbiguous
                    ? "AMBIGUOUS:"
                    : "UNRESOLVED:") +
                normalizedName;

            if (!seenNames.Add(identity))
                return;

            result.Add(
                new ResolvedArtistCredit(
                    displayName,
                    normalizedName,
                    artistId: null,
                    isAmbiguous,
                    ambiguousArtistIds));
        }


        // ------------------------------------------------------------
        // КЛЮЧ ГРУППИРОВКИ: НАЗВАНИЕ И ИСПОЛНИТЕЛИ
        // ------------------------------------------------------------

        private static string BuildBaseGroupKey(
            string normalizedTitle,
            IReadOnlyList<ResolvedArtistCredit> credits)
        {
            string[] identityTokens =
                credits
                    .Select(credit => credit.IdentityToken)
                    .ToArray();

            return BuildBaseGroupKey(
                normalizedTitle,
                identityTokens);
        }


        // ------------------------------------------------------------
        // КЛЮЧ ИЗ СОХРАНЁННОГО СПИСКА ARTIST ID
        // ------------------------------------------------------------

        private static string BuildBaseGroupKey(
            string normalizedTitle,
            IReadOnlyList<string> identityTokens)
        {
            var key =
                new StringBuilder();

            AppendKeyPart(
                key,
                "TITLE",
                normalizedTitle);

            key.Append("|ARTISTS:")
                .Append(
                    identityTokens.Count.ToString(
                        CultureInfo.InvariantCulture));

            foreach (string identityToken in identityTokens)
            {
                AppendKeyPart(
                    key,
                    "ARTIST",
                    identityToken);
            }

            return key.ToString();
        }


        // ------------------------------------------------------------
        // КЛЮЧ ГРУППИРОВКИ С УЧЁТОМ ГОДА
        // ------------------------------------------------------------

        private static string BuildGroupKey(
            string baseKey,
            uint? year)
        {
            string yearKey =
                year.HasValue
                    ? year.Value.ToString(
                        CultureInfo.InvariantCulture)
                    : "UNKNOWN";

            return
                baseKey +
                "|YEAR:" +
                yearKey;
        }


        // ------------------------------------------------------------
        // ДОБАВЛЕНИЕ ЧАСТИ КЛЮЧА
        // ------------------------------------------------------------

        private static void AppendKeyPart(
            StringBuilder builder,
            string name,
            string value)
        {
            builder.Append('|')
                .Append(name)
                .Append(':')
                .Append(
                    value.Length.ToString(
                        CultureInfo.InvariantCulture))
                .Append(':')
                .Append(value);
        }


        // ------------------------------------------------------------
        // НОРМАЛИЗАЦИЯ ТЕКСТА ДЛЯ ГРУППИРОВКИ
        // ------------------------------------------------------------

        private static string NormalizeGroupingText(
            string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            string normalized =
                value.Normalize(
                    NormalizationForm.FormKC);

            string[] parts =
                normalized.Split(
                    new[]
                    {
                        ' ',
                        '\t',
                        '\r',
                        '\n'
                    },
                    StringSplitOptions.RemoveEmptyEntries);

            return string.Join(
                " ",
                parts).ToUpperInvariant();
        }


        // ------------------------------------------------------------
        // ВЫБОР НАИБОЛЕЕ ЧАСТОГО ОТОБРАЖАЕМОГО НАПИСАНИЯ
        // ------------------------------------------------------------

        private static string SelectMostCommonDisplayText(
            IEnumerable<string> values)
        {
            string[] usableValues =
                values
                    .Where(value =>
                        !string.IsNullOrWhiteSpace(value))
                    .Select(value => value.Trim())
                    .ToArray();

            if (usableValues.Length == 0)
                return string.Empty;

            var normalizedWinner =
                usableValues
                    .GroupBy(
                        value => NormalizeGroupingText(value),
                        StringComparer.Ordinal)
                    .OrderByDescending(group => group.Count())
                    .ThenBy(
                        group => group.Key,
                        StringComparer.Ordinal)
                    .First();

            return normalizedWinner
                .GroupBy(
                    value => value,
                    StringComparer.Ordinal)
                .OrderByDescending(group => group.Count())
                .ThenBy(
                    group => group.Key,
                    StringComparer.Ordinal)
                .First()
                .Key;
        }


        // ------------------------------------------------------------
        // ФОРМАТИРОВАНИЕ ГОДА ДЛЯ СООБЩЕНИЙ ОБ ОШИБКАХ
        // ------------------------------------------------------------

        private static string FormatYear(uint? year)
        {
            return year?.ToString(
                CultureInfo.InvariantCulture) ?? "не указан";
        }


        // ------------------------------------------------------------
        // ДЕТЕРМИНИРОВАННЫЙ GUID
        // ------------------------------------------------------------

        private static Guid CreateDeterministicGuid(
            string value)
        {
            byte[] hash =
                SHA256.HashData(
                    Encoding.UTF8.GetBytes(value));

            var guidBytes =
                new byte[16];

            Array.Copy(
                hash,
                guidBytes,
                guidBytes.Length);

            guidBytes[7] =
                (byte)((guidBytes[7] & 0x0F) | 0x50);

            guidBytes[8] =
                (byte)((guidBytes[8] & 0x3F) | 0x80);

            return new Guid(guidBytes);
        }
    }
}
