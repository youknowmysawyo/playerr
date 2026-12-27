using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using playerr.Artwork;
using playerr.Library;

namespace playerr.WinUI;

public sealed partial class MainWindow
{
    private const int ArtworkThumbnailDecodeWidth = 152;
    private const int ArtworkMainCoverDecodeWidth = 920;
    private const int MaximumDecodedArtworkEntries = 48;

    private readonly Dictionary<string, BitmapImage> _decodedArtwork = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _decodedArtworkOrder = new();
    private readonly Dictionary<Guid, Task<ArtworkFile?>> _artworkFileRequests = new();

    private sealed record ArtworkFile(string ContentHash, string CachePath);

    private async void TrackArtworkImage_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is not Image image ||
            image.DataContext is not LibraryItemData item)
        {
            return;
        }

        ApplyRoundedArtworkClip(image);

        try
        {
            BitmapImage? bitmap =
                await LoadArtworkForItemAsync(
                    item,
                    ArtworkThumbnailDecodeWidth);

            if (bitmap != null &&
                image.IsLoaded &&
                ReferenceEquals(image.DataContext, item))
            {
                image.Source = bitmap;
            }
        }
        catch
        {
            // Отсутствующая или повреждённая обложка не должна мешать списку.
        }
    }

    private async Task ApplyMainArtworkAsync(LibraryItemData item)
    {
        try
        {
            BitmapImage? bitmap =
                await LoadArtworkForItemAsync(
                    item,
                    ArtworkMainCoverDecodeWidth);

            if (bitmap == null || !AlbumCoverImage.IsLoaded)
                return;

            AlbumCoverImage.Source = bitmap;
            AlbumCoverImage.Visibility = Visibility.Visible;
            AlbumCoverPlaceholder.Visibility = Visibility.Collapsed;

            VinylCenterImage.Source = bitmap;
            VinylCenterImage.Visibility = Visibility.Visible;
        }
        catch
        {
            // При отсутствии картинки остаётся исходная металлическая заглушка.
        }
    }

    private async Task<BitmapImage?> LoadArtworkForItemAsync(
        LibraryItemData item,
        int decodePixelWidth)
    {
        IEnumerable<Guid> candidates =
            item.ArtworkSourceTrackIds.Count > 0
                ? item.ArtworkSourceTrackIds
                : item.TrackId.HasValue
                    ? new[] { item.TrackId.Value }
                    : Array.Empty<Guid>();

        foreach (Guid trackId in candidates)
        {
            ArtworkFile? artworkFile =
                await GetArtworkFileAsync(trackId);

            if (artworkFile == null)
                continue;

            string cacheKey =
                artworkFile.ContentHash + ":" +
                decodePixelWidth.ToString(
                    System.Globalization.CultureInfo.InvariantCulture);

            if (_decodedArtwork.TryGetValue(cacheKey, out BitmapImage? cached))
                return cached;

            StorageFile file =
                await StorageFile.GetFileFromPathAsync(artworkFile.CachePath);

            using var stream = await file.OpenReadAsync();

            BitmapImage bitmap = new()
            {
                DecodePixelWidth = decodePixelWidth
            };

            await bitmap.SetSourceAsync(stream);

            RememberDecodedArtwork(cacheKey, bitmap);
            return bitmap;
        }

        return null;
    }

    private Task<ArtworkFile?> GetArtworkFileAsync(Guid trackId)
    {
        if (_artworkFileRequests.TryGetValue(
            trackId,
            out Task<ArtworkFile?>? existing))
        {
            return existing;
        }

        Task<ArtworkFile?> request =
            Task.Run(() => ReadArtworkFile(trackId));

        _artworkFileRequests[trackId] = request;

        if (_artworkFileRequests.Count > MaximumDecodedArtworkEntries)
        {
            Guid[] completed = _artworkFileRequests
                .Where(pair => pair.Value.IsCompleted)
                .Select(pair => pair.Key)
                .Take(_artworkFileRequests.Count - MaximumDecodedArtworkEntries)
                .ToArray();

            foreach (Guid completedTrackId in completed)
                _artworkFileRequests.Remove(completedTrackId);
        }

        return request;
    }

    private static ArtworkFile? ReadArtworkFile(Guid trackId)
    {
        try
        {
            string databasePath =
                LibraryDatabase.GetDefaultDatabasePath();

            var database = new LibraryDatabase(databasePath);
            var repository = new TrackRepository(database);
            TrackRecord? track = repository.GetTrackById(trackId);

            if (track == null ||
                !track.IsAvailable ||
                string.IsNullOrWhiteSpace(track.FilePath) ||
                !File.Exists(track.FilePath))
            {
                return null;
            }

            TrackArtworkSourceResult source =
                TrackArtworkSourceLoader.Extract(
                    track.FilePath,
                    currentContentHash: null);

            string? cachePath =
                TrackArtworkSourceLoader.EnsureCachedFile(source);

            if (string.IsNullOrWhiteSpace(source.ContentHash) ||
                string.IsNullOrWhiteSpace(cachePath))
            {
                return null;
            }

            return new ArtworkFile(source.ContentHash, cachePath);
        }
        catch
        {
            return null;
        }
    }

    private void RememberDecodedArtwork(
        string cacheKey,
        BitmapImage bitmap)
    {
        if (_decodedArtwork.ContainsKey(cacheKey))
            return;

        while (_decodedArtwork.Count >= MaximumDecodedArtworkEntries &&
               _decodedArtworkOrder.Count > 0)
        {
            string oldestKey = _decodedArtworkOrder.Dequeue();
            _decodedArtwork.Remove(oldestKey);
        }

        _decodedArtwork[cacheKey] = bitmap;
        _decodedArtworkOrder.Enqueue(cacheKey);
    }
}
