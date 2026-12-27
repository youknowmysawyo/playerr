using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace playerr.Library;

/// <summary>
/// Читает основной список композиций для пользовательских интерфейсов.
/// Использует существующие правила порядка и сохраняет каждую физическую копию.
/// </summary>
public sealed class LibraryTrackCatalogReader
{
    /// <summary>
    /// Загружает все композиции в порядке основной библиотеки.
    /// При отсутствии рабочей базы не создаёт пустую базу автоматически.
    /// </summary>
    public IReadOnlyList<LibraryItemData> LoadTracks()
    {
        string databasePath = LibraryDatabase.GetDefaultDatabasePath();

        // Не создаём новую пустую БД, если рабочая библиотека не найдена.
        if (!File.Exists(databasePath))
        {
            throw new FileNotFoundException(
                "Рабочая база музыкальной библиотеки не найдена.",
                databasePath);
        }

        var database = new LibraryDatabase(databasePath);
        database.Initialize();

        var trackRepository = new TrackRepository(database);
        var metadataOverrideRepository =
            new TrackMetadataOverrideRepository(database);

        // includeCopies=true сохраняет каждую физическую копию отдельно.
        IReadOnlyList<TrackRecord> tracks =
            trackRepository.GetTracksOrdered(includeCopies: true);

        IReadOnlyDictionary<Guid, TrackMetadataOverrideRecord> overrides =
            metadataOverrideRepository.GetByTrackIds(
                tracks.Select(track => track.TrackId));

        var result = new List<LibraryItemData>(tracks.Count);

        foreach (TrackRecord track in tracks)
        {
            overrides.TryGetValue(
                track.TrackId,
                out TrackMetadataOverrideRecord? metadataOverride);

            string title =
                metadataOverride?.HasTitleOverride == true
                    ? metadataOverride.TitleOverride ?? string.Empty
                    : track.Title;

            IReadOnlyList<string> artistNames =
                metadataOverride?.HasArtistNamesOverride == true
                    ? metadataOverride.ArtistNamesOverride
                    : track.ArtistNames;

            ArtistCredit[] artistCredits = artistNames
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => new ArtistCredit(name.Trim(), null))
                .ToArray();

            string subtitle = string.Join(
                ", ",
                artistCredits.Select(credit => credit.Name));

            result.Add(
                new LibraryItemData(
                    title: title,
                    subtitle: subtitle,
                    isActive: track.IsAvailable,
                    trackId: track.TrackId)
                {
                    ArtistCredits = artistCredits
                });
        }

        return result;
    }
}
