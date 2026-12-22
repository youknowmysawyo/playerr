using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using playerr.Library;

namespace playerr
{
    public partial class MainWindow
    {
        private const int VisibleArtworkRefreshIntervalMilliseconds = 120;

        private DispatcherTimer? _visibleArtworkRefreshTimer;
        private bool _visibleArtworkPreloadWorkerRunning;
        private int _visibleArtworkGeneration;

        private readonly Dictionary<string, BitmapSource> _visibleArtworkByHash =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<Guid, TrackArtworkLoadResult> _visibleArtworkByTrackId = new();
        private readonly HashSet<Guid> _visibleArtworkTrackIds = new();
        private readonly HashSet<Guid> _visibleArtworkInFlightTrackIds = new();

        private readonly Dictionary<Guid, TaskCompletionSource<TrackArtworkLoadResult>> _visibleArtworkPendingTasks = new();
        private readonly List<LibraryItem> _visibleArtworkItems = new();


        private void InitializeVisibleArtworkPreloading()
        {
            if (_visibleArtworkRefreshTimer != null)
                return;

            _visibleArtworkRefreshTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(VisibleArtworkRefreshIntervalMilliseconds)
            };
            _visibleArtworkRefreshTimer.Tick += VisibleArtworkRefreshTimer_Tick;

            TrackList.ItemContainerGenerator.ItemsChanged +=
                (sender, args) => RequestVisibleArtworkRefresh();

            MainRootGrid.SizeChanged +=
                (sender, args) => RequestVisibleArtworkRefresh();
        }


        private void RequestVisibleArtworkRefresh()
        {
            if (_visibleArtworkRefreshTimer == null ||
                _visibleArtworkRefreshTimer.IsEnabled)
                return;

            _visibleArtworkRefreshTimer.Start();
        }


        private void VisibleArtworkRefreshTimer_Tick(object? sender, EventArgs e)
        {
            RefreshVisibleArtworkBindings();
            StartVisibleArtworkPreloadIfNeeded();

            bool keepRunning =
                _renderingScrollActive ||
                _isSwitchingList ||
                _isVinylAnimating ||
                _visibleArtworkPreloadWorkerRunning;

            if (!keepRunning)
                _visibleArtworkRefreshTimer?.Stop();
        }


        private List<LibraryItem> GetVisibleTrackArtworkItems()
        {
            var result = new List<LibraryItem>();

            if (Content is not FrameworkElement root ||
                root.ActualWidth <= 0 ||
                root.ActualHeight <= 0 ||
                TrackList.Items.Count == 0)
                return result;

            if (!TryGetVisibleItemRange(
                TrackList.Items.Count,
                out int firstVisibleIndex,
                out int lastVisibleIndex))
                return result;

            for (int i = firstVisibleIndex; i <= lastVisibleIndex; i++)
            {
                if (TrackList.Items[i] is not LibraryItem item ||
                    item.IsAlbumEntry ||
                    !item.TrackId.HasValue)
                    continue;

                if (TrackList.ItemContainerGenerator.ContainerFromIndex(i)
                    is not FrameworkElement container)
                    continue;

                TextBlock? titleBlock = FindTitleTextBlock(container, item.Title);

                if (titleBlock == null ||
                    !titleBlock.IsVisible ||
                    titleBlock.ActualWidth <= 0 ||
                    titleBlock.ActualHeight <= 0 ||
                    !IsTitleActuallyVisible(titleBlock, root))
                    continue;

                if (!result.Any(existing => ReferenceEquals(existing, item)))
                    result.Add(item);
            }

            return result;
        }


        private void RefreshVisibleArtworkBindings()
        {
            List<LibraryItem> visibleItems = GetVisibleTrackArtworkItems();

            foreach (LibraryItem previousItem in _visibleArtworkItems)
            {
                if (!visibleItems.Any(item => ReferenceEquals(item, previousItem)))
                {
                    previousItem.ArtworkImage = null;
                    previousItem.ArtworkContentHash = null;
                }
            }

            _visibleArtworkItems.Clear();
            _visibleArtworkItems.AddRange(visibleItems);

            var visibleTrackIds = visibleItems
                .Where(item => item.TrackId.HasValue)
                .Select(item => item.TrackId!.Value)
                .ToHashSet();

            _visibleArtworkTrackIds.Clear();
            _visibleArtworkTrackIds.UnionWith(visibleTrackIds);

            foreach (Guid trackId in _visibleArtworkByTrackId.Keys
                .Where(id => !visibleTrackIds.Contains(id)).ToArray())
                _visibleArtworkByTrackId.Remove(trackId);

            foreach (LibraryItem item in visibleItems)
            {
                if (!item.TrackId.HasValue ||
                    item.ArtworkImage == null ||
                    string.IsNullOrWhiteSpace(item.ArtworkContentHash))
                    continue;

                Guid trackId = item.TrackId.Value;
                if (_visibleArtworkByTrackId.ContainsKey(trackId))
                    continue;

                string hash = item.ArtworkContentHash;
                if (!_visibleArtworkByHash.TryGetValue(hash, out BitmapSource? sharedImage))
                {
                    sharedImage = item.ArtworkImage;
                    _visibleArtworkByHash[hash] = sharedImage;
                }

                _visibleArtworkByTrackId[trackId] =
                    new TrackArtworkLoadResult(hash, sharedImage, false, true);
            }

            var usedHashes = _visibleArtworkByTrackId.Values
                .Where(result => result.Image != null &&
                    !string.IsNullOrWhiteSpace(result.ContentHash))
                .Select(result => result.ContentHash!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string hash in _visibleArtworkByHash.Keys
                .Where(hash => !usedHashes.Contains(hash)).ToArray())
                _visibleArtworkByHash.Remove(hash);

            foreach (LibraryItem item in visibleItems)
            {
                if (!item.TrackId.HasValue)
                    continue;

                if (_visibleArtworkByTrackId.TryGetValue(
                    item.TrackId.Value, out TrackArtworkLoadResult? result))
                {
                    item.ArtworkImage = result.Image;
                    item.ArtworkContentHash = result.ContentHash;
                }
                else
                {
                    item.ArtworkImage = null;
                    item.ArtworkContentHash = null;
                }
            }
        }


        private TrackArtworkLoadResult CacheVisibleArtworkResult(
            Guid trackId,
            TrackArtworkLoadResult result)
        {
            if (result.Image != null &&
                !string.IsNullOrWhiteSpace(result.ContentHash))
            {
                string hash = result.ContentHash;
                if (_visibleArtworkByHash.TryGetValue(hash, out BitmapSource? sharedImage))
                    result = new TrackArtworkLoadResult(hash, sharedImage, false, true);
                else
                    _visibleArtworkByHash[hash] = result.Image;
            }

            _visibleArtworkByTrackId[trackId] = result;

            foreach (LibraryItem item in _visibleArtworkItems)
            {
                if (item.TrackId == trackId)
                {
                    item.ArtworkImage = result.Image;
                    item.ArtworkContentHash = result.ContentHash;
                }
            }

            return result;
        }


        private void ClearVisibleArtworkMemoryCache()
        {
            _visibleArtworkGeneration++;
            _visibleArtworkRefreshTimer?.Stop();

            foreach (LibraryItem item in _visibleArtworkItems)
            {
                item.ArtworkImage = null;
                item.ArtworkContentHash = null;
            }

            _visibleArtworkItems.Clear();
            _visibleArtworkTrackIds.Clear();
            _visibleArtworkByTrackId.Clear();
            _visibleArtworkByHash.Clear();
        }


        private void StopVisibleArtworkPreloading()
        {
            ClearVisibleArtworkMemoryCache();
        }


        private void StartVisibleArtworkPreloadIfNeeded()
        {
            if (_visibleArtworkPreloadWorkerRunning)
                return;

            Guid[] trackIds = _visibleArtworkTrackIds
                .Where(id => !_visibleArtworkByTrackId.ContainsKey(id) &&
                    !_visibleArtworkInFlightTrackIds.Contains(id))
                .ToArray();

            if (trackIds.Length == 0)
                return;

            foreach (Guid trackId in trackIds)
            {
                _visibleArtworkInFlightTrackIds.Add(trackId);
                _visibleArtworkPendingTasks[trackId] =
                    new TaskCompletionSource<TrackArtworkLoadResult>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
            }

            var existingImages = new Dictionary<string, BitmapSource>(
                _visibleArtworkByHash, StringComparer.OrdinalIgnoreCase);

            _visibleArtworkPreloadWorkerRunning = true;
            LoadVisibleArtworkBatchAsync(trackIds, existingImages, _visibleArtworkGeneration);
        }


        private async void LoadVisibleArtworkBatchAsync(
            Guid[] trackIds,
            Dictionary<string, BitmapSource> existingImages,
            int generation)
        {
            List<(Guid TrackId, TrackArtworkLoadResult Result)> results;

            try
            {
                results = await Task.Run(() =>
                {
                    var workerImageCache = new Dictionary<string, BitmapSource>(
                        existingImages, StringComparer.OrdinalIgnoreCase);

                    var loaded = new List<(Guid TrackId, TrackArtworkLoadResult Result)>();
                    var database = new LibraryDatabase(LibraryDatabase.GetDefaultDatabasePath());
                    var repository = new TrackRepository(database);

                    foreach (Guid trackId in trackIds)
                    {
                        TrackArtworkLoadResult result;
                        try
                        {
                            TrackRecord? track = repository.GetTrackById(trackId);
                            if (track == null || !track.IsAvailable ||
                                string.IsNullOrWhiteSpace(track.FilePath) ||
                                !File.Exists(track.FilePath))
                            {
                                result = new TrackArtworkLoadResult(null, null, false, false);
                            }
                            else
                            {
                                result = TrackArtworkLoader.Load(
                                    track.FilePath,
                                    currentContentHash: null,
                                    cachedArtworkLookup: hash =>
                                        workerImageCache.TryGetValue(hash, out BitmapSource? cached)
                                            ? cached
                                            : null);

                                if (result.Image != null &&
                                    !string.IsNullOrWhiteSpace(result.ContentHash))
                                    workerImageCache[result.ContentHash] = result.Image;
                            }
                        }
                        catch
                        {
                            result = new TrackArtworkLoadResult(null, null, false, false);
                        }

                        loaded.Add((trackId, result));
                    }

                    return loaded;
                });
            }
            catch
            {
                results = trackIds.Select(id => (
                    id,
                    new TrackArtworkLoadResult(null, null, false, false))).ToList();
            }

            _visibleArtworkPreloadWorkerRunning = false;
            foreach (Guid trackId in trackIds)
                _visibleArtworkInFlightTrackIds.Remove(trackId);

            foreach (var loaded in results)
            {
                TrackArtworkLoadResult result = loaded.Result;

                if (generation == _visibleArtworkGeneration &&
                    _visibleArtworkTrackIds.Contains(loaded.TrackId))
                    result = CacheVisibleArtworkResult(loaded.TrackId, result);

                if (_visibleArtworkPendingTasks.Remove(
                    loaded.TrackId,
                    out TaskCompletionSource<TrackArtworkLoadResult>? completion))
                    completion.TrySetResult(result);
            }

            // Если кеш очистили при закрытии винила, а новое открытие
            // началось до завершения старого фонового пакета, его результаты
            // не попадут в новый кеш. Но после завершения пакета нужно сразу
            // пересчитать актуальные видимые строки и запустить их загрузку.
            if (_visibleArtworkRefreshTimer?.IsEnabled == true)
            {
                RefreshVisibleArtworkBindings();
                StartVisibleArtworkPreloadIfNeeded();
            }

            bool keepRunning =
                _renderingScrollActive ||
                _isSwitchingList ||
                _isVinylAnimating ||
                _visibleArtworkPreloadWorkerRunning;

            if (!keepRunning)
                _visibleArtworkRefreshTimer?.Stop();
        }


        private bool TryGetVisibleTrackArtwork(
            Guid trackId,
            out TrackArtworkLoadResult result)
        {
            if (_visibleArtworkTrackIds.Contains(trackId) &&
                _visibleArtworkByTrackId.TryGetValue(trackId, out result!))
                return true;

            result = null!;
            return false;
        }


        private bool TryGetPendingVisibleTrackArtwork(
            Guid trackId,
            out Task<TrackArtworkLoadResult> pendingTask)
        {
            if (_visibleArtworkInFlightTrackIds.Contains(trackId) &&
                _visibleArtworkPendingTasks.TryGetValue(
                    trackId, out TaskCompletionSource<TrackArtworkLoadResult>? completion))
            {
                pendingTask = completion.Task;
                return true;
            }

            pendingTask = null!;
            return false;
        }
    }
}
