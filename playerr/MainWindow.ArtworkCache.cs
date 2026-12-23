using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using playerr.Controls;
using playerr.Library;

namespace playerr
{
    public partial class MainWindow
    {
        private const int VisibleArtworkRefreshIntervalMilliseconds = 120;
        private const int ArtworkThumbnailDecodePixelWidth = 152;
        private const int ArtworkPreloadExtraRows = 3;

        private DispatcherTimer? _visibleArtworkRefreshTimer;
        private bool _visibleArtworkPreloadWorkerRunning;
        private bool _visibleArtworkLayoutPrepared;
        private int _lastArtworkFirstRealizedIndex = -1;
        private int _lastArtworkLastRealizedIndex = -1;
        private int _visibleArtworkGeneration;

        private readonly Dictionary<string, BitmapSource> _visibleArtworkByHash =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<Guid, TrackArtworkLoadResult> _visibleArtworkByTrackId = new();
        private readonly Dictionary<Guid, TrackArtworkLoadResult> _visibleArtworkByAlbumId = new();
        private readonly HashSet<Guid> _visibleArtworkTrackIds = new();
        private readonly HashSet<Guid> _visibleArtworkAlbumIds = new();
        private readonly HashSet<Guid> _visibleArtworkInFlightAlbumIds = new();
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
            // Состав элементов на тех же индексах может измениться при
            // замене списка, поэтому следующий тик обязан перечитать диапазон.
            _lastArtworkFirstRealizedIndex = -1;
            _lastArtworkLastRealizedIndex = -1;

            if (_visibleArtworkRefreshTimer == null ||
                _visibleArtworkRefreshTimer.IsEnabled)
                return;

            _visibleArtworkRefreshTimer.Start();
        }


        private void VisibleArtworkRefreshTimer_Tick(object? sender, EventArgs e)
        {
            if (_isSwitchingList)
            {
                // Во время перестроения последовательности источники строк
                // меняются. Переход завершится и сам запросит новый диапазон.
                _visibleArtworkRefreshTimer?.Stop();
                return;
            }

            // Проверка диапазона недорогая и выполняется лишь 8 раз в секунду.
            // Сами изображения по-прежнему читаются и декодируются в фоне.
            // Это позволяет заранее загрузить строки во время прокрутки
            // и открытия пластинки, а не ждать окончания движения.
            RefreshVisibleArtworkBindings();
            StartVisibleArtworkPreloadIfNeeded();

            bool keepRunning =
                _renderingScrollActive ||
                _isVinylAnimating ||
                _visibleArtworkPreloadWorkerRunning;

            if (!keepRunning)
                _visibleArtworkRefreshTimer?.Stop();
        }


        private List<LibraryItem> GetVisibleTrackArtworkItems(
            out int firstRealizedIndex,
            out int lastRealizedIndex)
        {
            var result = new List<LibraryItem>();
            firstRealizedIndex = -1;
            lastRealizedIndex = -1;

            if (!TrackList.IsLoaded || TrackList.Items.Count == 0)
                return result;

            if (!_visibleArtworkLayoutPrepared)
            {
                TrackList.UpdateLayout();
                _visibleArtworkLayoutPrepared = true;
            }

            ArcTrackPanel? panel = FindVisualChild<ArcTrackPanel>(TrackList);
            if (panel == null ||
                !panel.TryGetArtworkPreloadRange(
                    TrackList.Items.Count,
                    ArtworkPreloadExtraRows,
                    out firstRealizedIndex,
                    out lastRealizedIndex))
            {
                return result;
            }

            // Для предзагрузки не требуется визуальный контейнер.
            // Берём данные по индексу: это позволяет загрузить изображения
            // ещё до первого открытия пластинки и до появления строки
            // из-за края экрана. Вне расширенного диапазона данные и кеш
            // будут освобождены при следующем обновлении.
            var indexedItems = new List<(int Index, LibraryItem Item)>();

            for (int i = firstRealizedIndex; i <= lastRealizedIndex; i++)
            {
                if (TrackList.Items[i] is not LibraryItem item)
                    continue;

                bool hasArtworkSource = item.IsAlbumEntry
                    ? Guid.TryParse(item.AlbumId, out _) &&
                      item.ArtworkSourceTrackIds.Count > 0
                    : item.TrackId.HasValue;

                if (hasArtworkSource)
                    indexedItems.Add((i, item));
            }

            // Сначала загружаются изображения около центра пластинки,
            // затем запасные строки в порядке приближения к экрану.
            double centerIndex = panel.CenterItemIndex;

            result.AddRange(
                indexedItems
                    .OrderBy(item => Math.Abs(item.Index - centerIndex))
                    .Select(item => item.Item));

            return result;
        }


        private void RefreshVisibleArtworkBindings()
        {
            List<LibraryItem> visibleItems =
                GetVisibleTrackArtworkItems(
                    out int firstRealizedIndex,
                    out int lastRealizedIndex);

            // Пока состав виртуализированных строк не изменился, не трогаем
            // словари и WPF-привязки на каждом тике прокрутки.
            if (firstRealizedIndex == _lastArtworkFirstRealizedIndex &&
                lastRealizedIndex == _lastArtworkLastRealizedIndex)
            {
                return;
            }

            _lastArtworkFirstRealizedIndex = firstRealizedIndex;
            _lastArtworkLastRealizedIndex = lastRealizedIndex;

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
                .Where(item => !item.IsAlbumEntry && item.TrackId.HasValue)
                .Select(item => item.TrackId!.Value)
                .ToHashSet();

            var visibleAlbumIds = visibleItems
                .Where(item => item.IsAlbumEntry &&
                    Guid.TryParse(item.AlbumId, out _))
                .Select(item => Guid.Parse(item.AlbumId!))
                .ToHashSet();

            _visibleArtworkTrackIds.Clear();
            _visibleArtworkTrackIds.UnionWith(visibleTrackIds);
            _visibleArtworkAlbumIds.Clear();
            _visibleArtworkAlbumIds.UnionWith(visibleAlbumIds);

            foreach (Guid trackId in _visibleArtworkByTrackId.Keys
                .Where(id => !visibleTrackIds.Contains(id)).ToArray())
            {
                _visibleArtworkByTrackId.Remove(trackId);
            }

            foreach (Guid albumId in _visibleArtworkByAlbumId.Keys
                .Where(id => !visibleAlbumIds.Contains(id)).ToArray())
            {
                _visibleArtworkByAlbumId.Remove(albumId);
            }

            // Подхватываем миниатюры, перенесённые вместе с элементами
            // списка при переходах и поиске. Общий SHA-кеш не дублирует
            // один и тот же BitmapSource для треков и альбомов.
            foreach (LibraryItem item in visibleItems)
            {
                if (item.ArtworkImage == null ||
                    string.IsNullOrWhiteSpace(item.ArtworkContentHash))
                {
                    continue;
                }

                Guid cacheId;
                Dictionary<Guid, TrackArtworkLoadResult> targetCache;

                if (item.IsAlbumEntry)
                {
                    if (!Guid.TryParse(item.AlbumId, out cacheId))
                        continue;

                    targetCache = _visibleArtworkByAlbumId;
                }
                else
                {
                    if (!item.TrackId.HasValue)
                        continue;

                    cacheId = item.TrackId.Value;
                    targetCache = _visibleArtworkByTrackId;
                }

                if (targetCache.ContainsKey(cacheId))
                    continue;

                string hash = item.ArtworkContentHash;
                if (!_visibleArtworkByHash.TryGetValue(
                    hash, out BitmapSource? sharedImage))
                {
                    sharedImage = item.ArtworkImage;
                    _visibleArtworkByHash[hash] = sharedImage;
                }

                targetCache[cacheId] =
                    new TrackArtworkLoadResult(
                        hash,
                        sharedImage,
                        false,
                        true,
                        isThumbnail: true);
            }

            var usedHashes = _visibleArtworkByTrackId.Values
                .Concat(_visibleArtworkByAlbumId.Values)
                .Where(result => result.Image != null &&
                    !string.IsNullOrWhiteSpace(result.ContentHash))
                .Select(result => result.ContentHash!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string hash in _visibleArtworkByHash.Keys
                .Where(hash => !usedHashes.Contains(hash)).ToArray())
            {
                _visibleArtworkByHash.Remove(hash);
            }

            foreach (LibraryItem item in visibleItems)
            {
                TrackArtworkLoadResult? result = null;

                if (item.IsAlbumEntry)
                {
                    if (Guid.TryParse(item.AlbumId, out Guid albumId))
                        _visibleArtworkByAlbumId.TryGetValue(albumId, out result);
                }
                else if (item.TrackId.HasValue)
                {
                    _visibleArtworkByTrackId.TryGetValue(
                        item.TrackId.Value, out result);
                }

                item.ArtworkImage = result?.Image;
                item.ArtworkContentHash = result?.ContentHash;
            }
        }


        private TrackArtworkLoadResult CacheVisibleArtworkResult(
            Guid trackId,
            TrackArtworkLoadResult result)
        {
            result = DeduplicateVisibleArtworkResult(result);

            _visibleArtworkByTrackId[trackId] = result;

            foreach (LibraryItem item in _visibleArtworkItems)
            {
                if (!item.IsAlbumEntry && item.TrackId == trackId)
                {
                    item.ArtworkImage = result.Image;
                    item.ArtworkContentHash = result.ContentHash;
                }
            }

            return result;
        }


        private TrackArtworkLoadResult CacheVisibleAlbumArtworkResult(
            Guid albumId,
            TrackArtworkLoadResult result)
        {
            result = DeduplicateVisibleArtworkResult(result);

            _visibleArtworkByAlbumId[albumId] = result;

            foreach (LibraryItem item in _visibleArtworkItems)
            {
                if (item.IsAlbumEntry &&
                    Guid.TryParse(item.AlbumId, out Guid itemAlbumId) &&
                    itemAlbumId == albumId)
                {
                    item.ArtworkImage = result.Image;
                    item.ArtworkContentHash = result.ContentHash;
                }
            }

            return result;
        }


        private TrackArtworkLoadResult DeduplicateVisibleArtworkResult(
            TrackArtworkLoadResult result)
        {
            if (result.Image == null ||
                string.IsNullOrWhiteSpace(result.ContentHash))
            {
                return result;
            }

            string hash = result.ContentHash;
            if (_visibleArtworkByHash.TryGetValue(
                hash, out BitmapSource? sharedImage))
            {
                return new TrackArtworkLoadResult(
                    hash,
                    sharedImage,
                    false,
                    true,
                    isThumbnail: result.IsThumbnail);
            }

            _visibleArtworkByHash[hash] = result.Image;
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
            _visibleArtworkByAlbumId.Clear();
            _visibleArtworkAlbumIds.Clear();
            _visibleArtworkInFlightAlbumIds.Clear();
            _visibleArtworkByHash.Clear();
        }


        private void StopVisibleArtworkPreloading()
        {
            ClearVisibleArtworkMemoryCache();
        }


        private void StartVisibleArtworkPreloadIfNeeded()
        {
            if (_visibleArtworkPreloadWorkerRunning ||
                _isSwitchingList)
            {
                return;
            }

            Guid[] trackIds = _visibleArtworkItems
                .Where(item => !item.IsAlbumEntry && item.TrackId.HasValue)
                .Select(item => item.TrackId!.Value)
                .Where(id => !_visibleArtworkByTrackId.ContainsKey(id) &&
                    !_visibleArtworkInFlightTrackIds.Contains(id))
                .Distinct()
                .ToArray();

            (Guid AlbumId, Guid[] TrackIds)[] albumRequests =
                _visibleArtworkItems
                    .Where(item => item.IsAlbumEntry &&
                        Guid.TryParse(item.AlbumId, out _) &&
                        item.ArtworkSourceTrackIds.Count > 0)
                    .Select(item => (
                        AlbumId: Guid.Parse(item.AlbumId!),
                        TrackIds: item.ArtworkSourceTrackIds
                            .Distinct()
                            .Take(8)
                            .ToArray()))
                    .GroupBy(item => item.AlbumId)
                    .Select(group => group.First())
                    .Where(item => !_visibleArtworkByAlbumId.ContainsKey(item.AlbumId) &&
                        !_visibleArtworkInFlightAlbumIds.Contains(item.AlbumId))
                    .ToArray();

            if (trackIds.Length == 0 && albumRequests.Length == 0)
                return;

            foreach (Guid trackId in trackIds)
            {
                _visibleArtworkInFlightTrackIds.Add(trackId);
                _visibleArtworkPendingTasks[trackId] =
                    new TaskCompletionSource<TrackArtworkLoadResult>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
            }

            foreach (var request in albumRequests)
                _visibleArtworkInFlightAlbumIds.Add(request.AlbumId);

            var existingImages = new Dictionary<string, BitmapSource>(
                _visibleArtworkByHash, StringComparer.OrdinalIgnoreCase);

            _visibleArtworkPreloadWorkerRunning = true;
            LoadVisibleArtworkBatchAsync(
                trackIds,
                albumRequests,
                existingImages,
                _visibleArtworkGeneration);
        }


        private async void LoadVisibleArtworkBatchAsync(
            Guid[] trackIds,
            (Guid AlbumId, Guid[] TrackIds)[] albumRequests,
            Dictionary<string, BitmapSource> existingImages,
            int generation)
        {
            // Отчёты доставляются на UI-поток по мере готовности каждой
            // миниатюры. Поэтому не нужно ждать завершения всего пакета:
            // первые строки получают картинки сразу после декодирования.
            IProgress<(
                Guid? TrackId,
                Guid? AlbumId,
                TrackArtworkLoadResult Result)> progress =
                new Progress<(
                    Guid? TrackId,
                    Guid? AlbumId,
                    TrackArtworkLoadResult Result)>(update =>
                {
                    if (update.TrackId.HasValue)
                    {
                        Guid trackId = update.TrackId.Value;
                        _visibleArtworkInFlightTrackIds.Remove(trackId);

                        TrackArtworkLoadResult result = update.Result;

                        if (generation == _visibleArtworkGeneration &&
                            _visibleArtworkTrackIds.Contains(trackId))
                        {
                            result = CacheVisibleArtworkResult(
                                trackId,
                                result);
                        }

                        if (_visibleArtworkPendingTasks.Remove(
                            trackId,
                            out TaskCompletionSource<TrackArtworkLoadResult>? completion))
                        {
                            completion.TrySetResult(result);
                        }

                        return;
                    }

                    if (update.AlbumId.HasValue)
                    {
                        Guid albumId = update.AlbumId.Value;
                        _visibleArtworkInFlightAlbumIds.Remove(albumId);

                        if (generation == _visibleArtworkGeneration &&
                            _visibleArtworkAlbumIds.Contains(albumId))
                        {
                            CacheVisibleAlbumArtworkResult(
                                albumId,
                                update.Result);
                        }
                    }
                });

            try
            {
                await Task.Run(() =>
                {
                    var workerImageCache = new Dictionary<string, BitmapSource>(
                        existingImages,
                        StringComparer.OrdinalIgnoreCase);

                    var database = new LibraryDatabase(
                        LibraryDatabase.GetDefaultDatabasePath());
                    var repository = new TrackRepository(database);

                    TrackArtworkLoadResult LoadThumbnail(Guid sourceTrackId)
                    {
                        try
                        {
                            TrackRecord? track =
                                repository.GetTrackById(sourceTrackId);

                            if (track == null ||
                                !track.IsAvailable ||
                                string.IsNullOrWhiteSpace(track.FilePath) ||
                                !File.Exists(track.FilePath))
                            {
                                return new TrackArtworkLoadResult(
                                    null,
                                    null,
                                    false,
                                    false);
                            }

                            TrackArtworkLoadResult loaded =
                                TrackArtworkLoader.Load(
                                    track.FilePath,
                                    currentContentHash: null,
                                    cachedArtworkLookup: hash =>
                                        workerImageCache.TryGetValue(
                                            hash,
                                            out BitmapSource? cached)
                                                ? cached
                                                : null,
                                    decodePixelWidth:
                                        ArtworkThumbnailDecodePixelWidth);

                            if (loaded.Image != null &&
                                !string.IsNullOrWhiteSpace(loaded.ContentHash))
                            {
                                workerImageCache[loaded.ContentHash] =
                                    loaded.Image;
                            }

                            return loaded;
                        }
                        catch
                        {
                            return new TrackArtworkLoadResult(
                                null,
                                null,
                                false,
                                false);
                        }
                    }

                    // trackIds уже отсортированы от центра списка наружу:
                    // сначала загружаются изображения строк, которые
                    // пользователь видит сейчас, затем запасные строки.
                    foreach (Guid trackId in trackIds)
                    {
                        progress.Report((
                            trackId,
                            null,
                            LoadThumbnail(trackId)));
                    }

                    foreach (var albumRequest in albumRequests)
                    {
                        TrackArtworkLoadResult albumArtwork =
                            new(null, null, false, false);

                        foreach (Guid sourceTrackId in albumRequest.TrackIds)
                        {
                            TrackArtworkLoadResult candidate =
                                LoadThumbnail(sourceTrackId);

                            if (candidate.Image != null &&
                                !string.IsNullOrWhiteSpace(candidate.ContentHash))
                            {
                                albumArtwork = candidate;
                                break;
                            }
                        }

                        progress.Report((
                            null,
                            albumRequest.AlbumId,
                            albumArtwork));
                    }
                });
            }
            catch
            {
                // Если база или фоновый пакет завершились с общей ошибкой,
                // освобождаем незавершённые элементы и завершаем ожидающие
                // запросы воспроизведения нейтральным результатом.
                foreach (Guid trackId in trackIds)
                {
                    if (!_visibleArtworkInFlightTrackIds.Remove(trackId))
                        continue;

                    var result =
                        new TrackArtworkLoadResult(
                            null,
                            null,
                            false,
                            false);

                    if (generation == _visibleArtworkGeneration &&
                        _visibleArtworkTrackIds.Contains(trackId))
                    {
                        result = CacheVisibleArtworkResult(
                            trackId,
                            result);
                    }

                    if (_visibleArtworkPendingTasks.Remove(
                        trackId,
                        out TaskCompletionSource<TrackArtworkLoadResult>? completion))
                    {
                        completion.TrySetResult(result);
                    }
                }

                foreach (var request in albumRequests)
                {
                    _visibleArtworkInFlightAlbumIds.Remove(
                        request.AlbumId);

                    if (generation == _visibleArtworkGeneration &&
                        _visibleArtworkAlbumIds.Contains(request.AlbumId))
                    {
                        CacheVisibleAlbumArtworkResult(
                            request.AlbumId,
                            new TrackArtworkLoadResult(
                                null,
                                null,
                                false,
                                false));
                    }
                }
            }

            _visibleArtworkPreloadWorkerRunning = false;

            // Диапазон мог измениться, пока фоновый пакет читал теги.
            // Сразу подхватываем новые строки и запускаем следующий пакет,
            // не ожидая очередного пользовательского действия.
            if (_visibleArtworkRefreshTimer?.IsEnabled == true &&
                !_isSwitchingList)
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
