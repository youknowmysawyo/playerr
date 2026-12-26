using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
        private const int ArtworkPreloadTrackBatchSize = 4;
        private const int ArtworkPreloadAlbumBatchSize = 3;
        private const int ArtworkPreloadAlbumSourceBatchSize = 2;
        private const int ArtworkRecentTrackCacheCapacity = 96;

        private DispatcherTimer? _visibleArtworkRefreshTimer;
        private bool _visibleArtworkPreloadWorkerRunning;
        private bool _visibleArtworkLayoutPrepared;
        private bool _artworkMotionRenderingActive;
        private int _lastArtworkFirstRealizedIndex = -1;
        private int _lastArtworkLastRealizedIndex = -1;
        private int _visibleArtworkGeneration;

        private readonly Dictionary<string, BitmapSource> _visibleArtworkByHash =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<Guid, TrackArtworkLoadResult> _visibleArtworkByTrackId = new();
        private readonly Dictionary<Guid, TrackArtworkLoadResult> _visibleArtworkByAlbumId = new();
        private readonly LinkedList<Guid> _visibleArtworkTrackCacheOrder = new();
        private readonly Dictionary<Guid, LinkedListNode<Guid>> _visibleArtworkTrackCacheNodes = new();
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

            _visibleArtworkRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(VisibleArtworkRefreshIntervalMilliseconds)
            };
            _visibleArtworkRefreshTimer.Tick += VisibleArtworkRefreshTimer_Tick;

            TrackList.ItemContainerGenerator.ItemsChanged +=
                (sender, args) => RequestVisibleArtworkRefresh();

            MainRootGrid.SizeChanged +=
                (sender, args) => RequestVisibleArtworkRefresh();
        }


        private void RequestVisibleArtworkRefresh(
            bool invalidateRealizedRange = true)
        {
            // Изменение состава списка или размера окна требует полного
            // обновления диапазона. Начало/конец прокрутки — нет:
            // таймер сам сравнит фактический диапазон с последним обработанным.
            if (invalidateRealizedRange)
            {
                _lastArtworkFirstRealizedIndex = -1;
                _lastArtworkLastRealizedIndex = -1;
            }

            if (_visibleArtworkRefreshTimer == null ||
                _visibleArtworkRefreshTimer.IsEnabled)
                return;

            _visibleArtworkRefreshTimer.Start();
        }


        private void SetArtworkMotionRendering(bool motionActive)
        {
            if (_artworkMotionRenderingActive == motionActive)
                return;

            _artworkMotionRenderingActive = motionActive;
            ApplyArtworkMotionRendering();
        }


        private void ApplyArtworkMotionRendering()
        {
            long diagnosticStart = VinylMotionDiagnostics.StartOperation();

            try
            {
                ApplyArtworkMotionRenderingCore();
            }
            finally
            {
                VinylMotionDiagnostics.RecordArtworkMotionSetup(diagnosticStart);
            }
        }


        private void ApplyArtworkMotionRenderingCore()
        {
            // Режим масштабирования миниатюр больше не переключаем.
            // Image всегда остаётся HighQuality, а Grid фиксирован (76×76)
            // и не масштабируется. Прежнее переключение HighQuality↔Linear
            // на старте и финише каждого жеста лишь инвалидировало BitmapCache
            // всех реализованных строк и вызывало рывок в начале движения,
            // не давая никакой визуальной пользы.
        }


        private void VisibleArtworkRefreshTimer_Tick(
            object? sender,
            EventArgs e)
        {
            long diagnosticStart = VinylMotionDiagnostics.StartOperation();

            try
            {
                VisibleArtworkRefreshTimer_TickCore(sender, e);
            }
            finally
            {
                VinylMotionDiagnostics.RecordArtworkRefresh(diagnosticStart);
            }
        }


        private void VisibleArtworkRefreshTimer_TickCore(
            object? sender,
            EventArgs e)
        {
            // Таймер остаётся активным и во время перехода между списками:
            // входящие строки должны получить обложки до завершения анимации.

            // Обновление и планирование загрузки нужны только тогда, когда
            // виртуализированный диапазон действительно изменился.
            // На пустом тике не пересобираем список и не обходим кеши.
            if (RefreshVisibleArtworkBindings())
                StartVisibleArtworkPreloadIfNeeded();

            bool keepRunning =
                _renderingScrollActive ||
                _isVinylAnimating ||
                _isSwitchingList ||
                _visibleArtworkPreloadWorkerRunning;

            if (!keepRunning)
                _visibleArtworkRefreshTimer?.Stop();
        }


        private bool TryGetVisibleTrackArtworkRange(
            out ArcTrackPanel? panel,
            out int firstRealizedIndex,
            out int lastRealizedIndex)
        {
            panel = null;
            firstRealizedIndex = -1;
            lastRealizedIndex = -1;

            if (!TrackList.IsLoaded || TrackList.Items.Count == 0)
                return false;

            if (!_visibleArtworkLayoutPrepared)
            {
                long layoutUpdateStarted =
                    VinylMotionDiagnostics.StartOperation();

                try
                {
                    TrackList.UpdateLayout();
                }
                finally
                {
                    VinylMotionDiagnostics.RecordForcedLayoutUpdate(
                        layoutUpdateStarted);
                }

                _visibleArtworkLayoutPrepared = true;
            }

            ArcTrackPanel? realizedPanel =
                FindVisualChild<ArcTrackPanel>(TrackList);

            if (realizedPanel == null ||
                !realizedPanel.TryGetArtworkPreloadRange(
                    TrackList.Items.Count,
                    ArtworkPreloadExtraRows,
                    out firstRealizedIndex,
                    out lastRealizedIndex))
            {
                return false;
            }

            panel = realizedPanel;
            return true;
        }


        private List<LibraryItem> GetVisibleTrackArtworkItems(
            ArcTrackPanel panel,
            int firstRealizedIndex,
            int lastRealizedIndex)
        {
            var result = new List<LibraryItem>();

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
                    .OrderBy(item =>
                        _isSwitchingList && !item.Item.IsActive ? 1 : 0)
                    .ThenBy(item => Math.Abs(item.Index - centerIndex))
                    .Select(item => item.Item));

            return result;
        }


        private bool RefreshVisibleArtworkBindings()
        {
            long diagnosticStart = VinylMotionDiagnostics.StartOperation();

            try
            {
                return RefreshVisibleArtworkBindingsCore();
            }
            finally
            {
                VinylMotionDiagnostics.RecordArtworkBindingRefresh(diagnosticStart);
            }
        }


        private bool RefreshVisibleArtworkBindingsCore()
        {
            TryGetVisibleTrackArtworkRange(
                out ArcTrackPanel? panel,
                out int firstRealizedIndex,
                out int lastRealizedIndex);

            // Пока состав виртуализированных строк не изменился, не создаём
            // временные списки и не сортируем один и тот же диапазон на каждом тике.
            if (firstRealizedIndex == _lastArtworkFirstRealizedIndex &&
                lastRealizedIndex == _lastArtworkLastRealizedIndex)
            {
                return false;
            }

            List<LibraryItem> visibleItems = panel == null
                ? new List<LibraryItem>()
                : GetVisibleTrackArtworkItems(
                    panel,
                    firstRealizedIndex,
                    lastRealizedIndex);

            // Новые строки уже имеют HighQuality из XAML. Во время движения
            // переключаем только те кэши Grid, которые реально появились
            // или ещё не получили Linear.
            if (_artworkMotionRenderingActive)
                ApplyArtworkMotionRendering();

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
                {
                    if (!item.IsAlbumEntry)
                        TouchVisibleArtworkTrack(cacheId);

                    continue;
                }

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

                if (!item.IsAlbumEntry)
                    TouchVisibleArtworkTrack(cacheId);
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
                    if (_visibleArtworkByTrackId.TryGetValue(
                        item.TrackId.Value, out result))
                    {
                        TouchVisibleArtworkTrack(item.TrackId.Value);
                    }
                }

                item.ArtworkImage = result?.Image;
                item.ArtworkContentHash = result?.ContentHash;
            }

            return true;
        }


        private void TouchVisibleArtworkTrack(Guid trackId)
        {
            if (_visibleArtworkTrackCacheNodes.TryGetValue(
                trackId,
                out LinkedListNode<Guid>? existingNode))
            {
                _visibleArtworkTrackCacheOrder.Remove(existingNode);
                _visibleArtworkTrackCacheOrder.AddLast(existingNode);
                return;
            }

            LinkedListNode<Guid> newNode =
                _visibleArtworkTrackCacheOrder.AddLast(trackId);

            _visibleArtworkTrackCacheNodes[trackId] = newNode;

            while (_visibleArtworkTrackCacheOrder.Count >
                   ArtworkRecentTrackCacheCapacity)
            {
                LinkedListNode<Guid>? oldestNode =
                    _visibleArtworkTrackCacheOrder.First;

                if (oldestNode == null)
                    break;

                _visibleArtworkTrackCacheOrder.RemoveFirst();
                _visibleArtworkTrackCacheNodes.Remove(oldestNode.Value);
                _visibleArtworkByTrackId.Remove(oldestNode.Value);
            }
        }


        private TrackArtworkLoadResult CacheVisibleArtworkResult(
            Guid trackId,
            TrackArtworkLoadResult result)
        {
            result = DeduplicateVisibleArtworkResult(result);

            _visibleArtworkByTrackId[trackId] = result;
            TouchVisibleArtworkTrack(trackId);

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
            _visibleArtworkTrackCacheOrder.Clear();
            _visibleArtworkTrackCacheNodes.Clear();
            _visibleArtworkByAlbumId.Clear();
            _visibleArtworkAlbumIds.Clear();
            _visibleArtworkInFlightTrackIds.Clear();
            _visibleArtworkInFlightAlbumIds.Clear();

            var emptyArtwork =
                new TrackArtworkLoadResult(null, null, false, false);

            foreach (TaskCompletionSource<TrackArtworkLoadResult> completion
                in _visibleArtworkPendingTasks.Values)
            {
                completion.TrySetResult(emptyArtwork);
            }

            _visibleArtworkPendingTasks.Clear();
            _visibleArtworkByHash.Clear();
        }


        private void ReattachVisibleArtworkToCurrentItems()
        {
            // Перезагрузка после добавления новых файлов: TrackId существующих
            // композиций не изменились, поэтому возвращаем им уже готовые
            // миниатюры из сохранённого кеша. Следующий жест не декодирует
            // обложки заново и не дёргается на старте.
            foreach (object obj in TrackList.Items)
            {
                if (obj is not LibraryItem item)
                    continue;

                TrackArtworkLoadResult? result = null;

                if (item.IsAlbumEntry)
                {
                    if (Guid.TryParse(item.AlbumId, out Guid albumId))
                        _visibleArtworkByAlbumId.TryGetValue(albumId, out result);
                }
                else if (item.TrackId.HasValue)
                {
                    _visibleArtworkByTrackId.TryGetValue(item.TrackId.Value, out result);
                }

                if (result?.Image != null)
                {
                    item.ArtworkImage = result.Image;
                    item.ArtworkContentHash = result.ContentHash;
                }
            }

            _visibleArtworkItems.Clear();
            _lastArtworkFirstRealizedIndex = -1;
            _lastArtworkLastRealizedIndex = -1;
        }


        private void StopVisibleArtworkPreloading()
        {
            ClearVisibleArtworkMemoryCache();
        }


        private void StartVisibleArtworkPreloadIfNeeded()
        {
            long diagnosticStart = VinylMotionDiagnostics.StartOperation();

            try
            {
                StartVisibleArtworkPreloadIfNeededCore();
            }
            finally
            {
                VinylMotionDiagnostics.RecordArtworkPreloadPlanning(diagnosticStart);
            }
        }


        private void StartVisibleArtworkPreloadIfNeededCore()
        {
            if (_visibleArtworkPreloadWorkerRunning)
                return;

            Guid[] requestedTrackIds = _visibleArtworkItems
                .Where(item => !item.IsAlbumEntry && item.TrackId.HasValue)
                .Select(item => item.TrackId!.Value)
                .Distinct()
                .ToArray();

            foreach (Guid trackId in requestedTrackIds)
            {
                if (_visibleArtworkByTrackId.ContainsKey(trackId))
                    TouchVisibleArtworkTrack(trackId);
            }

            Guid[] trackIds = requestedTrackIds
                .Where(id => !_visibleArtworkByTrackId.ContainsKey(id) &&
                    !_visibleArtworkInFlightTrackIds.Contains(id))
                .Take(ArtworkPreloadTrackBatchSize)
                .ToArray();

            var albumRequestsList =
                new List<(Guid AlbumId, Guid[] TrackIds)>();

            var inspectedAlbumIds = new HashSet<Guid>();

            foreach (LibraryItem item in _visibleArtworkItems)
            {
                if (!item.IsAlbumEntry ||
                    !Guid.TryParse(item.AlbumId, out Guid albumId) ||
                    !inspectedAlbumIds.Add(albumId) ||
                    _visibleArtworkByAlbumId.ContainsKey(albumId) ||
                    _visibleArtworkInFlightAlbumIds.Contains(albumId))
                {
                    continue;
                }

                Guid[] sourceTrackIds = item.ArtworkSourceTrackIds
                    .Distinct()
                    .Take(8)
                    .ToArray();

                if (sourceTrackIds.Length == 0)
                    continue;

                var uncachedTrackIds = new List<Guid>();
                bool allSourcesCached = true;
                bool foundCachedArtwork = false;

                foreach (Guid sourceTrackId in sourceTrackIds)
                {
                    if (_visibleArtworkByTrackId.TryGetValue(
                        sourceTrackId,
                        out TrackArtworkLoadResult? cachedResult))
                    {
                        TouchVisibleArtworkTrack(sourceTrackId);

                        if (cachedResult.Image != null &&
                            !string.IsNullOrWhiteSpace(cachedResult.ContentHash))
                        {
                            CacheVisibleAlbumArtworkResult(
                                albumId,
                                cachedResult);

                            foundCachedArtwork = true;
                            break;
                        }

                        continue;
                    }

                    allSourcesCached = false;

                    if (!_visibleArtworkInFlightTrackIds.Contains(sourceTrackId))
                        uncachedTrackIds.Add(sourceTrackId);
                }

                if (foundCachedArtwork)
                    continue;

                if (allSourcesCached)
                {
                    CacheVisibleAlbumArtworkResult(
                        albumId,
                        new TrackArtworkLoadResult(null, null, false, false));

                    continue;
                }

                // Если источник уже обрабатывается в текущем пакете,
                // повторный запрос не нужен. Следующий проход увидит результат
                // в недавнем кеше треков.
                if (uncachedTrackIds.Count == 0)
                    continue;

                albumRequestsList.Add((
                    albumId,
                    uncachedTrackIds
                        .Take(ArtworkPreloadAlbumSourceBatchSize)
                        .ToArray()));

                if (albumRequestsList.Count >= ArtworkPreloadAlbumBatchSize)
                    break;
            }

            var albumRequests = albumRequestsList.ToArray();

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
            long artworkBatchStarted =
                VinylMotionDiagnostics.StartOperation();

            bool workerFailed = false;

            try
            {
                await Task.Run(() =>
                {
                    ThreadPriority originalThreadPriority =
                        Thread.CurrentThread.Priority;

                    try
                    {
                        Thread.CurrentThread.Priority =
                            ThreadPriority.BelowNormal;
                    }
                    catch
                    {
                        // Невозможность изменить приоритет потока
                        // не должна останавливать загрузку обложек.
                    }

                    try
                    {

                        var workerImageCache =
                            new Dictionary<string, BitmapSource>(
                                existingImages,
                                StringComparer.OrdinalIgnoreCase);

                        var workerTrackResults =
                            new Dictionary<Guid, TrackArtworkLoadResult>();

                        var reportedTrackIds = new HashSet<Guid>();

                        var database = new LibraryDatabase(
                            LibraryDatabase.GetDefaultDatabasePath());

                        var repository = new TrackRepository(database);

                        TrackArtworkLoadResult LoadThumbnail(Guid sourceTrackId)
                        {
                            if (workerTrackResults.TryGetValue(
                                sourceTrackId,
                                out TrackArtworkLoadResult? previousResult))
                            {
                                return previousResult;
                            }

                            TrackArtworkLoadResult loaded;

                            try
                            {
                                TrackRecord? track =
                                    repository.GetTrackById(sourceTrackId);

                                if (track == null ||
                                    !track.IsAvailable ||
                                    string.IsNullOrWhiteSpace(track.FilePath) ||
                                    !File.Exists(track.FilePath))
                                {
                                    loaded = new TrackArtworkLoadResult(
                                        null,
                                        null,
                                        false,
                                        false);
                                }
                                else
                                {
                                    loaded = TrackArtworkLoader.Load(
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
                                }
                            }
                            catch
                            {
                                loaded = new TrackArtworkLoadResult(
                                    null,
                                    null,
                                    false,
                                    false);
                            }

                            workerTrackResults[sourceTrackId] = loaded;
                            return loaded;
                        }

                        void PublishTrackResult(
                            Guid trackId,
                            TrackArtworkLoadResult result)
                        {
                            Dispatcher.BeginInvoke(
                                DispatcherPriority.Background,
                                new Action(() =>
                                {
                                    if (generation != _visibleArtworkGeneration)
                                        return;

                                    _visibleArtworkInFlightTrackIds.Remove(trackId);

                                    TrackArtworkLoadResult cachedResult =
                                        CacheVisibleArtworkResult(
                                            trackId,
                                            result);

                                    if (_visibleArtworkPendingTasks.Remove(
                                        trackId,
                                        out TaskCompletionSource<TrackArtworkLoadResult>? completion))
                                    {
                                        completion.TrySetResult(cachedResult);
                                    }
                                }));
                        }

                        void PublishAlbumResult(
                            Guid albumId,
                            TrackArtworkLoadResult result)
                        {
                            Dispatcher.BeginInvoke(
                                DispatcherPriority.Background,
                                new Action(() =>
                                {
                                    if (generation != _visibleArtworkGeneration)
                                        return;

                                    _visibleArtworkInFlightAlbumIds.Remove(albumId);

                                    if (_visibleArtworkAlbumIds.Contains(albumId))
                                    {
                                        CacheVisibleAlbumArtworkResult(
                                            albumId,
                                            result);
                                    }
                                }));
                        }

                        // Небольшой пакет ограничивает работу по устаревшему
                        // диапазону при быстрой прокрутке. После него UI заново
                        // определит актуальные строки и приоритеты загрузки.
                        foreach (Guid trackId in trackIds)
                        {
                            TrackArtworkLoadResult result =
                                LoadThumbnail(trackId);

                            if (reportedTrackIds.Add(trackId))
                                PublishTrackResult(trackId, result);
                        }

                        foreach (var albumRequest in albumRequests)
                        {
                            TrackArtworkLoadResult albumArtwork =
                                new(null, null, false, false);

                            foreach (Guid sourceTrackId in albumRequest.TrackIds)
                            {
                                TrackArtworkLoadResult candidate =
                                    LoadThumbnail(sourceTrackId);

                                // Сохраняем также результат источника альбома:
                                // при переключении обратно на список треков
                                // эти миниатюры уже не придётся извлекать повторно.
                                if (reportedTrackIds.Add(sourceTrackId))
                                {
                                    PublishTrackResult(
                                        sourceTrackId,
                                        candidate);
                                }

                                if (candidate.Image != null &&
                                    !string.IsNullOrWhiteSpace(candidate.ContentHash))
                                {
                                    albumArtwork = candidate;
                                    break;
                                }
                            }

                            PublishAlbumResult(
                                albumRequest.AlbumId,
                                albumArtwork);
                        }
                    }
                    finally
                    {
                        try
                        {
                            Thread.CurrentThread.Priority =
                                originalThreadPriority;
                        }
                        catch
                        {
                            // Не оставляем изменённый приоритет у потока пула,
                            // если ОС не разрешила восстановить значение.
                        }
                    }
                });
            }
            catch
            {
                workerFailed = true;
            }

            // Все ранее отправленные обновления с приоритетом Background
            // должны примениться до снятия флага работы и запуска нового пакета.
            try
            {
                await Dispatcher.InvokeAsync(
                    static () => { },
                    DispatcherPriority.Background);
            }
            catch
            {
                // Окно может закрываться; в этом случае дальнейшее обновление UI
                // уже не требуется.
            }

            if (workerFailed && generation == _visibleArtworkGeneration)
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

                    if (_visibleArtworkTrackIds.Contains(trackId))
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

                    if (_visibleArtworkAlbumIds.Contains(request.AlbumId))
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
            // Сразу подхватываем актуальные строки, в том числе во время
            // анимации переключения списка.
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

            VinylMotionDiagnostics.RecordArtworkBatch(
                artworkBatchStarted);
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
