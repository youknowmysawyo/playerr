using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace playerr.Artwork;

/// <summary>
/// Результат извлечения встроенной обложки без привязки к UI-платформе.
/// ImageBytes присутствует только когда изображение отличается от текущего.
/// </summary>
public sealed class TrackArtworkSourceResult
{
    public string? ContentHash { get; }

    public byte[]? ImageBytes { get; }

    public bool IsSameAsCurrent { get; }

    public bool HasEmbeddedArtwork { get; }

    internal TrackArtworkSourceResult(
        string? contentHash,
        byte[]? imageBytes,
        bool isSameAsCurrent,
        bool hasEmbeddedArtwork)
    {
        ContentHash = contentHash;
        ImageBytes = imageBytes;
        IsSameAsCurrent = isSameAsCurrent;
        HasEmbeddedArtwork = hasEmbeddedArtwork;
    }
}

/// <summary>
/// Извлекает встроенные обложки и обслуживает общий файловый кеш.
/// Не использует WPF, WinUI или другие UI-типы.
/// Исходные музыкальные файлы открываются только для чтения.
/// </summary>
public static class TrackArtworkSourceLoader
{
    private const int MaximumArtworkBytes = 32 * 1024 * 1024;
    private const long MaximumCacheBytes = 512L * 1024L * 1024L;
    private const int CacheWritesPerPrune = 8;

    private static readonly object CacheLock = new();

    // Счётчик изменяется только под CacheLock. Полное перечисление папки
    // выполняется после серии новых файлов, а не на каждом cache hit.
    private static int _newCacheFilesSincePrune;

    /// <summary>
    /// Извлекает данные обложки и рассчитывает SHA-256.
    /// При совпадении с currentContentHash байты не возвращаются.
    /// Вызывать из фонового потока.
    /// </summary>
    public static TrackArtworkSourceResult Extract(
        string filePath,
        string? currentContentHash)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException(
                "Путь к музыкальному файлу не может быть пустым.",
                nameof(filePath));
        }

        string normalizedPath = Path.GetFullPath(filePath);

        using TagLib.File mediaFile = TagLib.File.Create(normalizedPath);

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
            return new TrackArtworkSourceResult(
                contentHash: null,
                imageBytes: null,
                isSameAsCurrent: false,
                hasEmbeddedArtwork: false);
        }

        byte[] imageBytes = selectedPicture.Data.Data;

        string contentHash =
            Convert.ToHexString(SHA256.HashData(imageBytes));

        if (string.Equals(
            contentHash,
            currentContentHash,
            StringComparison.OrdinalIgnoreCase))
        {
            return new TrackArtworkSourceResult(
                contentHash,
                imageBytes: null,
                isSameAsCurrent: true,
                hasEmbeddedArtwork: true);
        }

        return new TrackArtworkSourceResult(
            contentHash,
            imageBytes,
            isSameAsCurrent: false,
            hasEmbeddedArtwork: true);
    }

    /// <summary>
    /// Создаёт или обновляет файл кеша и возвращает его путь.
    /// Возвращает null для отсутствующей, пустой или слишком большой обложки.
    /// </summary>
    public static string? EnsureCachedFile(
        TrackArtworkSourceResult artwork)
    {
        ArgumentNullException.ThrowIfNull(artwork);

        byte[]? imageBytes = artwork.ImageBytes;

        if (!artwork.HasEmbeddedArtwork ||
            artwork.IsSameAsCurrent ||
            string.IsNullOrWhiteSpace(artwork.ContentHash) ||
            imageBytes == null ||
            imageBytes.Length == 0 ||
            imageBytes.Length > MaximumArtworkBytes)
        {
            return null;
        }

        string cachePath = GetCacheFilePath(artwork.ContentHash);

        EnsureCachedFile(cachePath, imageBytes);

        return cachePath;
    }

    private static string GetCacheFilePath(string contentHash)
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

    private static void EnsureCachedFile(
        string cachePath,
        byte[] imageBytes)
    {
        string? directory = Path.GetDirectoryName(cachePath);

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

                _newCacheFilesSincePrune++;

                if (_newCacheFilesSincePrune >= CacheWritesPerPrune)
                {
                    _newCacheFilesSincePrune = 0;
                    PruneCache(directory, cachePath);
                }
            }

            // Сохраняем прежнюю LRU-семантику: используемый файл получает
            // актуальное время даже при повторном обращении к кешу.
            File.SetLastWriteTimeUtc(
                cachePath,
                DateTime.UtcNow);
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

        long totalBytes = 0;

        foreach (FileInfo file in cachedFiles)
        {
            try
            {
                totalBytes += file.Length;
            }
            catch
            {
                // Файл мог исчезнуть во время обслуживания кеша.
            }
        }

        if (totalBytes <= MaximumCacheBytes)
            return;

        Array.Sort(
            cachedFiles,
            static (left, right) =>
                left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc));

        foreach (FileInfo file in cachedFiles)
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
                // Ошибка очистки кеша не должна мешать воспроизведению.
            }

            if (totalBytes <= MaximumCacheBytes)
                break;
        }
    }
}
