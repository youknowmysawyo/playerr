
using System;

namespace playerr.Library
{
    /// <summary>
    /// Представляет музыкальный альбом в каталоге библиотеки.
    ///
    /// AlbumId сохраняется при повторном построении каталога,
    /// если альбом удаётся сопоставить с существующей записью.
    /// </summary>
    public sealed class AlbumRecord
    {
        public Guid AlbumId { get; init; }

        public string Title { get; init; } = string.Empty;

        public string? SortTitle { get; init; }

        public uint? Year { get; init; }

        public string? EditionDescription { get; init; }

        public string? ReleaseCountry { get; init; }

        public string? RecordLabel { get; init; }

        public string? CatalogNumber { get; init; }

        public string? Barcode { get; init; }

        public bool IsCompilation { get; init; }

        public string? MusicBrainzReleaseId { get; init; }

        public string? MusicBrainzReleaseGroupId { get; init; }

        public string? Comment { get; init; }

        public DateTimeOffset AddedUtc { get; init; }

        public DateTimeOffset? LastUpdatedUtc { get; init; }

        /// <summary>
        /// Максимальный числовой префикс FileOrderNumber
        /// среди всех физических файлов альбома.
        ///
        /// Копии тоже участвуют в вычислении.
        /// Значение не зависит от того, какой физический файл
        /// выбран представителем композиции в AlbumTracks.
        /// </summary>
        public long? MaxPhysicalFileOrderNumber { get; init; }
    }
}
