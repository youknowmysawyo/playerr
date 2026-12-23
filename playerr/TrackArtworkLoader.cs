using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;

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
    /// Извлекает встроенную обложку из аудиофайла и загружает
    /// её через локальный файловый кеш.
    ///
    /// Исходные музыкальные файлы открываются только для чтения.
    /// Изменение тегов или сохранение файла не выполняется.
    /// Вызывать Load следует из фонового потока.
    /// </summary>
    internal static class TrackArtworkLoader
    {
        private const int MaximumArtworkBytes =
            32 * 1024 * 1024;

        private const long MaximumCacheBytes =
            512L * 1024L * 1024L;

        private const int DecodePixelWidth = 920;

        private static readonly object CacheLock = new();


        public static TrackArtworkLoadResult Load(
            string filePath,
            string? currentContentHash,
            Func<string, BitmapSource?>? cachedArtworkLookup = null,
            int decodePixelWidth = DecodePixelWidth)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException(
                    "Путь к музыкальному файлу не может быть пустым.",
                    nameof(filePath));
            }

            string normalizedPath = Path.GetFullPath(filePath);

            using TagLib.File mediaFile =
                TagLib.File.Create(normalizedPath);

            TagLib.IPicture[] pictures =
                mediaFile.Tag?.Pictures ?? Array.Empty<TagLib.IPicture>();

            TagLib.IPicture? selectedPicture =
                pictures.FirstOrDefault(picture =>
                    picture != null &&
                    picture.Type == TagLib.PictureType.FrontCover &&
                    picture.Data != null &&
                    picture.Data.Data.Length > 0);

            selectedPicture ??=
                pictures.FirstOrDefault(picture =>
                    picture != null &&
                    picture.Data != null &&
                    picture.Data.Data.Length > 0);

            if (selectedPicture == null)
            {
                return new TrackArtworkLoadResult(
                    contentHash: null,
                    image: null,
                    isSameAsCurrent: false,
                    hasEmbeddedArtwork: false);
            }

            byte[] imageBytes =
                selectedPicture.Data.Data;

            string contentHash =
                Convert.ToHexString(
                    SHA256.HashData(imageBytes));

            if (string.Equals(
                contentHash,
                currentContentHash,
                StringComparison.OrdinalIgnoreCase))
            {
                return new TrackArtworkLoadResult(
                    contentHash,
                    image: null,
                    isSameAsCurrent: true,
                    hasEmbeddedArtwork: true);
            }

            // Повторно используем уже декодированное изображение с тем же SHA-256.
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

            if (imageBytes.Length == 0 ||
                imageBytes.Length > MaximumArtworkBytes)
            {
                // Не заменяем текущую обложку неподходящим или
                // чрезмерно большим изображением.
                return new TrackArtworkLoadResult(
                    contentHash,
                    image: null,
                    isSameAsCurrent: false,
                    hasEmbeddedArtwork: true);
            }

            string cachePath =
                GetCacheFilePath(contentHash);

            EnsureCachedImage(
                cachePath,
                imageBytes);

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


        private static string GetCacheFilePath(
            string contentHash)
        {
            string localAppData =
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData);

            if (string.IsNullOrWhiteSpace(localAppData))
            {
                throw new InvalidOperationException(
                    "Не удалось определить папку локальных данных приложения.");
            }

            string cacheDirectory =
                Path.Combine(
                    localAppData,
                    "playerr",
                    "ArtworkCache");

            return Path.Combine(
                cacheDirectory,
                contentHash + ".art");
        }


        private static void EnsureCachedImage(
            string cachePath,
            byte[] imageBytes)
        {
            string? directory =
                Path.GetDirectoryName(cachePath);

            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new InvalidOperationException(
                    "Не удалось определить папку кеша обложек.");
            }

            lock (CacheLock)
            {
                Directory.CreateDirectory(directory);

                bool cacheNeedsWrite =
                    !File.Exists(cachePath) ||
                    new FileInfo(cachePath).Length != imageBytes.Length;

                if (cacheNeedsWrite)
                {
                    string temporaryPath =
                        cachePath +
                        "." +
                        Guid.NewGuid().ToString("N") +
                        ".tmp";

                    try
                    {
                        File.WriteAllBytes(
                            temporaryPath,
                            imageBytes);

                        File.Move(
                            temporaryPath,
                            cachePath,
                            overwrite: true);
                    }
                    finally
                    {
                        if (File.Exists(temporaryPath))
                            File.Delete(temporaryPath);
                    }
                }

                File.SetLastWriteTimeUtc(
                    cachePath,
                    DateTime.UtcNow);

                PruneCache(directory, cachePath);
            }
        }


        private static void PruneCache(
            string cacheDirectory,
            string currentCachePath)
        {
            FileInfo[] cachedFiles;

            try
            {
                cachedFiles =
                    new DirectoryInfo(cacheDirectory)
                        .GetFiles("*.art", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                return;
            }

            long totalBytes = cachedFiles.Sum(file => file.Length);

            if (totalBytes <= MaximumCacheBytes)
                return;

            foreach (FileInfo file in cachedFiles
                .OrderBy(item => item.LastWriteTimeUtc))
            {
                if (string.Equals(
                    file.FullName,
                    currentCachePath,
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    long fileLength = file.Length;
                    file.Delete();
                    totalBytes -= fileLength;
                }
                catch
                {
                    // Проблема очистки кеша не должна мешать воспроизведению.
                }

                if (totalBytes <= MaximumCacheBytes)
                    break;
            }
        }
    }
}