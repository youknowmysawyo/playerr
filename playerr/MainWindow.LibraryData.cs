
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Windows;
using Microsoft.Data.Sqlite;
using playerr.Library;

namespace playerr
{
    public partial class MainWindow
    {
        private readonly List<AlbumTrackRecord>
            _loadedAlbumTrackRecords = new();


        // ------------------------------------------------------------
        // ЗАГРУЗКА ДАННЫХ ИЗ SQLITE
        // ------------------------------------------------------------

        private void LoadRealLibraryData()
        {
            _tracks.Clear();
            _albums.Clear();
            _albumTrackCatalog.Clear();
            _loadedAlbumTrackRecords.Clear();

            try
            {
                string databasePath =
                    LibraryDatabase.GetDefaultDatabasePath();

                // Не создаём случайно пустую базу, если рабочая
                // библиотека отсутствует по ожидаемому пути.
                if (!File.Exists(databasePath))
                {
                    throw new FileNotFoundException(
                        "Рабочая база музыкальной библиотеки не найдена.",
                        databasePath);
                }

                var database =
                    new LibraryDatabase(databasePath);

                database.Initialize();


                // ----------------------------------------------------
                // 1. ЧТЕНИЕ ОСНОВНЫХ ЗАПИСЕЙ
                // ----------------------------------------------------

                var trackRepository =
                    new TrackRepository(database);

                var albumRepository =
                    new AlbumRepository(database);

                var artistRepository =
                    new ArtistRepository(database);

                var metadataOverrideRepository =
                    new TrackMetadataOverrideRepository(database);


                // includeCopies = true:
                // каждая физическая композиция остаётся
                // в основном списке.
                IReadOnlyList<TrackRecord> tracks =
                    trackRepository.GetTracksOrdered(
                        includeCopies: true);


                // Полный каталог нужен для сохранения порядка
                // связей Track -> Album и для работы построителя.
                //
                // Однокомпозиционные альбомы из базы не исключаются.
                IReadOnlyList<AlbumRecord> allAlbums =
                    albumRepository.GetAlbumsOrdered();


                // Для основного интерфейса загружаются только
                // альбомы с двумя или более уникальными композициями.
                //
                // Уникальность обеспечивается построителем:
                // в AlbumTracks сохраняется одна запись
                // на одну уникальную композицию.
                IReadOnlyList<AlbumRecord> displayAlbums =
                    albumRepository.GetAlbumsForDisplayOrdered();


                IReadOnlyList<ArtistRecord> artists =
                    artistRepository.GetArtistsOrdered();

                IReadOnlyDictionary<Guid, TrackMetadataOverrideRecord>
                    metadataOverrides =
                        metadataOverrideRepository.GetByTrackIds(
                            tracks.Select(track => track.TrackId));

                var artistsById =
                    artists.ToDictionary(
                        artist => artist.ArtistId);


                // ----------------------------------------------------
                // 2. ПАКЕТНОЕ ЧТЕНИЕ СВЯЗЕЙ
                // ----------------------------------------------------

                List<TrackArtistRecord> trackArtistLinks;
                List<AlbumArtistRecord> albumArtistLinks;

                List<(Guid AlbumId, Guid TrackId)>
                    allAlbumTrackMemberships;

                List<AlbumTrackRecord> visibleAlbumTrackRecords;

                using (SqliteConnection connection =
                    database.OpenConnection())
                {
                    trackArtistLinks =
                        ReadTrackArtistLinks(connection);

                    albumArtistLinks =
                        ReadAlbumArtistLinks(connection);

                    allAlbumTrackMemberships =
                        ReadAllAlbumTrackMemberships(connection);

                    // AlbumTracks уже содержит выбранных
                    // построителем представителей композиций.
                    //
                    // Повторно группировать записи по SHA-256
                    // при загрузке нельзя: это может изменить
                    // выбранного представителя и состав альбома.
                    visibleAlbumTrackRecords =
                        ReadVisibleAlbumTrackRecords(connection);
                }


                var trackArtistLinksByTrack =
                    trackArtistLinks
                        .GroupBy(link => link.TrackId)
                        .ToDictionary(
                            group => group.Key,
                            group => group
                                .OrderBy(link => link.Position)
                                .ThenBy(link => link.TrackArtistId)
                                .ToList());


                var albumArtistLinksByAlbum =
                    albumArtistLinks
                        .GroupBy(link => link.AlbumId)
                        .ToDictionary(
                            group => group.Key,
                            group => group
                                .OrderBy(link => link.Position)
                                .ThenBy(link => link.AlbumArtistId)
                                .ToList());


                var albumIdsByTrack =
                    allAlbumTrackMemberships
                        .GroupBy(link => link.TrackId)
                        .ToDictionary(
                            group => group.Key,
                            group => group
                                .Select(link => link.AlbumId)
                                .Distinct()
                                .ToList());


                // Порядок всех альбомов используется при формировании
                // списка AlbumIds у физических композиций.
                //
                // Здесь нельзя использовать displayAlbums:
                // скрытые альбомы должны сохранять свои связи
                // и идентификаторы в полной библиотеке.
                var albumOrderById =
                    allAlbums
                        .Select((album, index) => new
                        {
                            album.AlbumId,
                            Index = index
                        })
                        .ToDictionary(
                            item => item.AlbumId,
                            item => item.Index);


                // Кэш нужен для имён из пользовательских
                // переопределений, которые ещё не совпали
                // с CreditName в TrackArtists.
                var artistLookupCache =
                    new Dictionary<string, Guid?>(
                        StringComparer.Ordinal);


                // ----------------------------------------------------
                // 3. ФОРМИРОВАНИЕ ОСНОВНОГО СПИСКА КОМПОЗИЦИЙ
                // ----------------------------------------------------

                foreach (TrackRecord track in tracks)
                {
                    metadataOverrides.TryGetValue(
                        track.TrackId,
                        out TrackMetadataOverrideRecord? metadataOverride);


                    string title =
                        metadataOverride?.HasTitleOverride == true
                            ? metadataOverride.TitleOverride!
                            : track.Title;


                    IReadOnlyList<string> artistNames =
                        metadataOverride?.HasArtistNamesOverride == true
                            ? metadataOverride.ArtistNamesOverride
                            : track.ArtistNames;


                    ArtistCredit[] artistCredits =
                        ResolveTrackArtistCredits(
                            track.TrackId,
                            artistNames,
                            trackArtistLinksByTrack,
                            artistsById,
                            artistRepository,
                            artistLookupCache);

                    Guid[] artistIds = artistCredits
                        .Where(credit => Guid.TryParse(credit.ArtistId, out _))
                        .Select(credit => Guid.Parse(credit.ArtistId!))
                        .Distinct()
                        .ToArray();


                    Guid[] albumIds =
                        GetAlbumIdsForTrack(
                            track.TrackId,
                            albumIdsByTrack,
                            albumOrderById);


                    string[] artistIdStrings =
                        artistIds
                            .Select(id => id.ToString("D"))
                            .ToArray();

                    string[] albumIdStrings =
                        albumIds
                            .Select(id => id.ToString("D"))
                            .ToArray();


                    string? primaryArtistId =
                        artistIdStrings.Length > 0
                            ? artistIdStrings[0]
                            : null;

                    // Для совместимости с существующими участками
                    // интерфейса AlbumId содержит первое размещение.
                    // Полный список размещений хранится в AlbumIds.
                    string? primaryAlbumId =
                        albumIdStrings.Length > 0
                            ? albumIdStrings[0]
                            : null;


                    string subtitle =
                        string.Join(
                            ", ",
                            artistNames.Where(
                                name => !string.IsNullOrWhiteSpace(name)));


                    _tracks.Add(
                        new LibraryItem(
                            title: title,
                            subtitle: subtitle,
                            albumId: primaryAlbumId,
                            artistId: primaryArtistId,
                            isAlbumEntry: false,
                            trackId: track.TrackId,
                            artistIds: artistIdStrings,
                            albumIds: albumIdStrings)
                        {
                            ArtistCredits = artistCredits
                        });
                }


                // ----------------------------------------------------
                // 4. ФОРМИРОВАНИЕ СПИСКА АЛЬБОМОВ ДЛЯ ИНТЕРФЕЙСА
                // ----------------------------------------------------

                // displayAlbums уже отсортирован репозиторием:
                // MaxPhysicalFileOrderNumber DESC,
                // затем SortTitle, Title и AlbumId.
                //
                // Здесь сохраняем полученный порядок без
                // дополнительной сортировки.
                foreach (AlbumRecord album in displayAlbums)
                {
                    albumArtistLinksByAlbum.TryGetValue(
                        album.AlbumId,
                        out List<AlbumArtistRecord>? artistLinks);

                    artistLinks ??= new List<AlbumArtistRecord>();


                    Guid[] artistIds =
                        artistLinks
                            .Select(link => link.ArtistId)
                            .Distinct()
                            .ToArray();


                    string[] artistIdStrings =
                        artistIds
                            .Select(id => id.ToString("D"))
                            .ToArray();


                    string? primaryArtistId =
                        artistIdStrings.Length > 0
                            ? artistIdStrings[0]
                            : null;

                    string albumId =
                        album.AlbumId.ToString("D");


                    string subtitle =
                        BuildAlbumSubtitle(
                            album,
                            artistLinks,
                            artistsById);


                    // Для обложки альбома используем встроенные изображения
                    // его композиций. Сначала проверяются первые треки
                    // в порядке альбома; если у первых нет картинки,
                    // загрузчик попробует следующие.
                    Guid[] artworkSourceTrackIds =
                        visibleAlbumTrackRecords
                            .Where(link => link.AlbumId == album.AlbumId)
                            .OrderBy(link => link.Position)
                            .ThenBy(link => link.AlbumTrackId)
                            .Select(link => link.TrackId)
                            .Distinct()
                            .Take(8)
                            .ToArray();

                    var albumItem = new LibraryItem(
                        title: album.Title,
                        subtitle: subtitle,
                        albumId: albumId,
                        artistId: primaryArtistId,
                        isAlbumEntry: true,
                        artistIds: artistIdStrings,
                        albumIds: new[] { albumId });

                    albumItem.ArtworkSourceTrackIds =
                        artworkSourceTrackIds;

                    _albums.Add(albumItem);
                }


                // ----------------------------------------------------
                // 5. СОХРАНЕНИЕ ПОЛОЖЕНИЙ КОМПОЗИЦИЙ В АЛЬБОМАХ
                // ----------------------------------------------------

                _loadedAlbumTrackRecords.AddRange(
                    visibleAlbumTrackRecords);
            }
            catch (Exception exception)
            {
                _tracks.Clear();
                _albums.Clear();
                _albumTrackCatalog.Clear();
                _loadedAlbumTrackRecords.Clear();

                MessageBox.Show(
                    this,
                    "Не удалось загрузить музыкальную библиотеку " +
                    "из SQLite.\n\n" +
                    exception.Message,
                    "Ошибка загрузки библиотеки",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }


        // ------------------------------------------------------------
        // ПОСТРОЕНИЕ КАТАЛОГА ТРЕКОВ АЛЬБОМОВ
        // ------------------------------------------------------------

        private void BuildAlbumTrackCatalogFromDatabase()
        {
            _albumTrackCatalog.Clear();

            var trackItemsById =
                new Dictionary<Guid, LibraryItem>();

            foreach (LibraryItem item in _tracks)
            {
                if (!item.TrackId.HasValue)
                    continue;

                trackItemsById[item.TrackId.Value] = item;
            }


            foreach (AlbumTrackRecord albumTrack
                in _loadedAlbumTrackRecords)
            {
                if (!trackItemsById.TryGetValue(
                    albumTrack.TrackId,
                    out LibraryItem? source))
                {
                    continue;
                }

                string albumId =
                    albumTrack.AlbumId.ToString("D");


                if (!_albumTrackCatalog.TryGetValue(
                    albumId,
                    out List<LibraryItem>? albumItems))
                {
                    albumItems = new List<LibraryItem>();

                    _albumTrackCatalog.Add(
                        albumId,
                        albumItems);
                }


                // Создаём отдельный объект для списка альбома,
                // но сохраняем идентификатор физического файла.
                LibraryItem albumItem =
                    CopyLibraryItem(
                        source,
                        true,
                        1.0);

                albumItem.AlbumId = albumId;
                albumItem.AlbumTrackId =
                    albumTrack.AlbumTrackId;

                albumItem.IsAlbumEntry = false;
                albumItem.IsActive = true;
                albumItem.ItemOpacity = 1.0;

                albumItems.Add(albumItem);
            }
        }


        // ------------------------------------------------------------
        // РАЗРЕШЕНИЕ ИДЕНТИФИКАТОРОВ ИСПОЛНИТЕЛЕЙ КОМПОЗИЦИИ
        // ------------------------------------------------------------

        private static ArtistCredit[] ResolveTrackArtistCredits(
            Guid trackId,
            IReadOnlyList<string> artistNames,
            IReadOnlyDictionary<Guid, List<TrackArtistRecord>>
                linksByTrack,
            IReadOnlyDictionary<Guid, ArtistRecord> artistsById,
            ArtistRepository artistRepository,
            IDictionary<string, Guid?> lookupCache)
        {
            var result = new List<ArtistCredit>();

            var usedArtistIds =
                new HashSet<Guid>();


            if (artistNames.Count == 0)
                return Array.Empty<ArtistCredit>();


            linksByTrack.TryGetValue(
                trackId,
                out List<TrackArtistRecord>? links);

            links ??= new List<TrackArtistRecord>();


            foreach (string artistName in artistNames)
            {
                if (string.IsNullOrWhiteSpace(artistName))
                    continue;

                string normalizedName =
                    ArtistNameNormalizer.Normalize(artistName);

                if (normalizedName.Length == 0)
                {
                    result.Add(new ArtistCredit(artistName.Trim(), null));
                    continue;
                }


                Guid[] exactLinkedIds =
                    links
                        .Where(link =>
                        {
                            string? linkedName = null;

                            if (!string.IsNullOrWhiteSpace(
                                link.CreditName))
                            {
                                linkedName = link.CreditName;
                            }
                            else if (artistsById.TryGetValue(
                                link.ArtistId,
                                out ArtistRecord? linkedArtist))
                            {
                                linkedName = linkedArtist.Name;
                            }

                            return
                                !string.IsNullOrWhiteSpace(linkedName) &&
                                string.Equals(
                                    ArtistNameNormalizer.Normalize(
                                        linkedName),
                                    normalizedName,
                                    StringComparison.Ordinal);
                        })
                        .Select(link => link.ArtistId)
                        .Distinct()
                        .ToArray();


                Guid? resolvedArtistId = null;


                // Сначала используем точную постоянную связь
                // текущей композиции с исполнителем.
                if (exactLinkedIds.Length == 1)
                {
                    resolvedArtistId = exactLinkedIds[0];
                }
                else if (exactLinkedIds.Length > 1)
                {
                    // Несколько разных ArtistId с одинаковой
                    // подписью — неоднозначность. Не угадываем.
                    result.Add(new ArtistCredit(artistName.Trim(), null));
                    continue;
                }
                else
                {
                    // Для пользовательского переопределения,
                    // которое пока не отражено в TrackArtists,
                    // допускается только единственное совпадение
                    // в Artists или ArtistAliases.
                    if (!lookupCache.TryGetValue(
                        normalizedName,
                        out resolvedArtistId))
                    {
                        IReadOnlyList<ArtistRecord> candidates =
                            artistRepository.FindArtistsByName(
                                artistName);

                        resolvedArtistId =
                            candidates.Count == 1
                                ? candidates[0].ArtistId
                                : null;

                        lookupCache.Add(
                            normalizedName,
                            resolvedArtistId);
                    }
                }


                if (!resolvedArtistId.HasValue)
                {
                    result.Add(new ArtistCredit(artistName.Trim(), null));
                    continue;
                }

                if (!usedArtistIds.Add(
                    resolvedArtistId.Value))
                {
                    result.Add(new ArtistCredit(artistName.Trim(), null));
                    continue;
                }

                result.Add(
                    new ArtistCredit(
                        artistName.Trim(),
                        resolvedArtistId.Value.ToString("D")));
            }

            return result.ToArray();
        }


        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ВСЕХ АЛЬБОМОВ ФИЗИЧЕСКОЙ КОМПОЗИЦИИ
        // ------------------------------------------------------------

        private static Guid[] GetAlbumIdsForTrack(
            Guid trackId,
            IReadOnlyDictionary<Guid, List<Guid>>
                albumIdsByTrack,
            IReadOnlyDictionary<Guid, int>
                albumOrderById)
        {
            if (!albumIdsByTrack.TryGetValue(
                trackId,
                out List<Guid>? albumIds))
            {
                return Array.Empty<Guid>();
            }

            return albumIds
                .Distinct()
                .OrderBy(
                    albumId =>
                        albumOrderById.TryGetValue(
                            albumId,
                            out int index)
                                ? index
                                : int.MaxValue)
                .ThenBy(albumId => albumId)
                .ToArray();
        }


        // ------------------------------------------------------------
        // ПОДПИСЬ АЛЬБОМА
        // ------------------------------------------------------------

        private static string BuildAlbumSubtitle(
            AlbumRecord album,
            IReadOnlyList<AlbumArtistRecord> artistLinks,
            IReadOnlyDictionary<Guid, ArtistRecord> artistsById)
        {
            var parts = new List<string>();

            var artistNames = new List<string>();

            foreach (AlbumArtistRecord link in artistLinks)
            {
                string? artistName = null;

                if (!string.IsNullOrWhiteSpace(link.CreditName))
                {
                    artistName = link.CreditName.Trim();
                }
                else if (artistsById.TryGetValue(
                    link.ArtistId,
                    out ArtistRecord? artist))
                {
                    artistName = artist.Name;
                }

                if (!string.IsNullOrWhiteSpace(artistName))
                    artistNames.Add(artistName);
            }


            if (artistNames.Count > 0)
            {
                parts.Add(
                    string.Join(", ", artistNames));
            }


            if (album.Year.HasValue)
            {
                parts.Add(
                    album.Year.Value.ToString(
                        CultureInfo.InvariantCulture));
            }

            return string.Join(" · ", parts);
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ВСЕХ СВЯЗЕЙ TRACKARTISTS
        // ------------------------------------------------------------

        private static List<TrackArtistRecord>
            ReadTrackArtistLinks(
                SqliteConnection connection)
        {
            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    TrackArtistId,
                    TrackId,
                    ArtistId,
                    Position,
                    CreditName

                FROM TrackArtists

                ORDER BY
                    TrackId COLLATE NOCASE ASC,
                    Position ASC,
                    TrackArtistId ASC;
                """;


            using SqliteDataReader reader =
                command.ExecuteReader();

            var result =
                new List<TrackArtistRecord>();

            while (reader.Read())
            {
                result.Add(
                    new TrackArtistRecord
                    {
                        TrackArtistId =
                            Guid.Parse(reader.GetString(0)),

                        TrackId =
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
        // ЧТЕНИЕ ВСЕХ СВЯЗЕЙ ALBUMARTISTS
        // ------------------------------------------------------------

        private static List<AlbumArtistRecord>
            ReadAlbumArtistLinks(
                SqliteConnection connection)
        {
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

                ORDER BY
                    AlbumId COLLATE NOCASE ASC,
                    Position ASC,
                    AlbumArtistId ASC;
                """;


            using SqliteDataReader reader =
                command.ExecuteReader();

            var result =
                new List<AlbumArtistRecord>();

            while (reader.Read())
            {
                result.Add(
                    new AlbumArtistRecord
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
        // ЧТЕНИЕ ВСЕХ РАЗМЕЩЕНИЙ ДЛЯ СВЯЗИ TRACK -> ALBUM
        // ------------------------------------------------------------

        private static List<(Guid AlbumId, Guid TrackId)>
            ReadAllAlbumTrackMemberships(
                SqliteConnection connection)
        {
            using SqliteCommand command =
                connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    AlbumId,
                    TrackId

                FROM AlbumTracks

                ORDER BY
                    AlbumId COLLATE NOCASE ASC,
                    Position ASC,
                    AlbumTrackId ASC;
                """;


            using SqliteDataReader reader =
                command.ExecuteReader();

            var result =
                new List<(Guid AlbumId, Guid TrackId)>();

            while (reader.Read())
            {
                result.Add(
                    (
                        Guid.Parse(reader.GetString(0)),
                        Guid.Parse(reader.GetString(1))
                    ));
            }

            return result;
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ СОХРАНЁННЫХ ПРЕДСТАВИТЕЛЕЙ КОМПОЗИЦИЙ АЛЬБОМОВ
        // ------------------------------------------------------------

        private static List<AlbumTrackRecord>
            ReadVisibleAlbumTrackRecords(
                SqliteConnection connection)
        {
            using SqliteCommand command =
                connection.CreateCommand();

            // AlbumTracks уже содержит по одной записи
            // на каждую уникальную композицию альбома.
            //
            // Представитель физической копии выбран
            // LibraryAlbumBuilder по установленному правилу:
            // наименьший положительный FileOrderNumber,
            // затем путь и TrackId.
            //
            // Повторная группировка по ContentHashSha256
            // здесь запрещена: SHA-256 не определяет
            // уникальность композиции.
            command.CommandText =
                """
                SELECT
                    AlbumTrackId,
                    AlbumId,
                    TrackId,
                    Position,
                    DiscNumber,
                    TrackNumber,
                    AddedUtc

                FROM AlbumTracks

                ORDER BY
                    AlbumId COLLATE NOCASE ASC,
                    Position ASC,
                    AlbumTrackId ASC;
                """;


            using SqliteDataReader reader =
                command.ExecuteReader();

            var result =
                new List<AlbumTrackRecord>();

            while (reader.Read())
            {
                result.Add(
                    new AlbumTrackRecord
                    {
                        AlbumTrackId =
                            Guid.Parse(reader.GetString(0)),

                        AlbumId =
                            Guid.Parse(reader.GetString(1)),

                        TrackId =
                            Guid.Parse(reader.GetString(2)),

                        Position =
                            ReadRequiredInt32(reader, 3),

                        DiscNumber =
                            ReadNullableUInt32(reader, 4),

                        TrackNumber =
                            ReadNullableUInt32(reader, 5),

                        AddedUtc =
                            DateTimeOffset.Parse(
                                reader.GetString(6),
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.None)
                    });
            }

            return result;
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ВСПОМОГАТЕЛЬНЫХ ЗНАЧЕНИЙ SQLITE
        // ------------------------------------------------------------

        private static string? ReadNullableString(
            SqliteDataReader reader,
            int index)
        {
            return reader.IsDBNull(index)
                ? null
                : reader.GetString(index);
        }


        private static int ReadRequiredInt32(
            SqliteDataReader reader,
            int index)
        {
            long value = reader.GetInt64(index);

            if (value < 1 || value > int.MaxValue)
            {
                throw new InvalidDataException(
                    "Позиция композиции в альбоме " +
                    "находится вне допустимого диапазона.");
            }

            return (int)value;
        }


        private static uint? ReadNullableUInt32(
            SqliteDataReader reader,
            int index)
        {
            if (reader.IsDBNull(index))
                return null;

            long value = reader.GetInt64(index);

            if (value < 0 || value > uint.MaxValue)
            {
                throw new InvalidDataException(
                    "Номер диска или композиции " +
                    "выходит за диапазон UInt32.");
            }

            return (uint)value;
        }
    }
}
