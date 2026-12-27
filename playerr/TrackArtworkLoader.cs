using System;
using System.IO;
using System.Windows.Media.Imaging;
using playerr.Artwork;

namespace playerr
{
    internal sealed class TrackArtworkLoadResult
    {
        public string? ContentHash { get; }

        public BitmapSource? Image { get; }

        public bool IsSameAsCurrent { get; }

        public bool HasEmbeddedArtwork { get; }

        public bool IsThumbnail { get; }

        public TrackArtworkLoadResult(
            string? contentHash,
            BitmapSource? image,
            bool isSameAsCurrent,
            bool hasEmbeddedArtwork,
            bool isThumbnail = false)
        {
            ContentHash = contentHash;
            Image = image;
            IsSameAsCurrent = isSameAsCurrent;
            HasEmbeddedArtwork = hasEmbeddedArtwork;
            IsThumbnail = isThumbnail;
        }
    }

    /// <summary>
    /// WPF-адаптер: Core извлекает байты и обслуживает файловый кеш,
    /// а этот класс декодирует их в BitmapSource для текущего интерфейса.
    /// Вызывать Load следует из фонового потока.
    /// </summary>
    internal static class TrackArtworkLoader
    {
        private const int DecodePixelWidth = 920;

        public static TrackArtworkLoadResult Load(
            string filePath,
            string? currentContentHash,
            Func<string, BitmapSource?>? cachedArtworkLookup = null,
            int decodePixelWidth = DecodePixelWidth)
        {
            TrackArtworkSourceResult source =
                TrackArtworkSourceLoader.Extract(
                    filePath,
                    currentContentHash);

            if (!source.HasEmbeddedArtwork)
            {
                return new TrackArtworkLoadResult(
                    contentHash: null,
                    image: null,
                    isSameAsCurrent: false,
                    hasEmbeddedArtwork: false);
            }

            if (source.IsSameAsCurrent)
            {
                return new TrackArtworkLoadResult(
                    source.ContentHash,
                    image: null,
                    isSameAsCurrent: true,
                    hasEmbeddedArtwork: true);
            }

            string? contentHash = source.ContentHash;

            if (!string.IsNullOrWhiteSpace(contentHash))
            {
                // Повторно используем уже декодированное WPF-изображение
                // с тем же SHA-256, не открывая файл кеша повторно.
                BitmapSource? cachedImage =
                    cachedArtworkLookup?.Invoke(contentHash);

                if (cachedImage != null)
                {
                    return new TrackArtworkLoadResult(
                        contentHash,
                        cachedImage,
                        isSameAsCurrent: false,
                        hasEmbeddedArtwork: true,
                        isThumbnail: decodePixelWidth < DecodePixelWidth);
                }
            }

            string? cachePath =
                TrackArtworkSourceLoader.EnsureCachedFile(source);

            if (cachePath == null)
            {
                // Сохраняем поведение прежнего загрузчика: непустая, но
                // чрезмерно большая обложка не декодируется и не показывается.
                return new TrackArtworkLoadResult(
                    contentHash,
                    image: null,
                    isSameAsCurrent: false,
                    hasEmbeddedArtwork: true);
            }

            BitmapImage bitmap = new();

            using (FileStream stream = new(
                cachePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = Math.Max(
                    1,
                    Math.Min(
                        DecodePixelWidth,
                        decodePixelWidth));
                bitmap.StreamSource = stream;
                bitmap.EndInit();
            }

            bitmap.Freeze();

            return new TrackArtworkLoadResult(
                contentHash,
                bitmap,
                isSameAsCurrent: false,
                hasEmbeddedArtwork: true,
                isThumbnail: decodePixelWidth < DecodePixelWidth);
        }
    }
}
