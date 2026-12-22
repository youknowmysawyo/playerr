using System;
using System.IO;
using System.Threading;

namespace playerr.Library
{
    /// <summary>
    /// Сообщает, что в музыкальной папке обнаружена серия изменений.
    /// </summary>
    public sealed class LibraryFileSystemChangeEventArgs : EventArgs
    {
        public string Reason { get; }

        public DateTimeOffset DetectedUtc { get; }

        internal LibraryFileSystemChangeEventArgs(string reason)
        {
            Reason = reason;
            DetectedUtc = DateTimeOffset.UtcNow;
        }
    }


    /// <summary>
    /// Наблюдает за музыкальной папкой и объединяет частые уведомления
    /// файловой системы в один запрос полной синхронизации.
    ///
    /// Сам класс не изменяет SQLite и не выполняет операции
    /// над музыкальными файлами.
    /// </summary>
    public sealed class LibraryFileSystemWatcher : IDisposable
    {
        private static readonly TimeSpan DebounceDelay =
            TimeSpan.FromMilliseconds(1400);

        private readonly object _syncRoot = new();
        private readonly Timer _debounceTimer;

        private FileSystemWatcher? _watcher;
        private string? _rootDirectory;
        private string _pendingReason = string.Empty;
        private bool _disposed;

        public event EventHandler<LibraryFileSystemChangeEventArgs>?
            ChangeDetected;

        public bool IsRunning
        {
            get
            {
                lock (_syncRoot)
                {
                    return !_disposed &&
                           _watcher != null &&
                           _watcher.EnableRaisingEvents;
                }
            }
        }

        public LibraryFileSystemWatcher()
        {
            _debounceTimer =
                new Timer(
                    DebounceTimer_Tick,
                    null,
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
        }


        // ------------------------------------------------------------
        // ЗАПУСК И ОСТАНОВКА НАБЛЮДЕНИЯ
        // ------------------------------------------------------------

        public void Start(string rootDirectory)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException(
                    "Путь к музыкальной папке не может быть пустым.",
                    nameof(rootDirectory));
            }

            string normalizedRoot =
                Path.GetFullPath(rootDirectory);

            if (!Directory.Exists(normalizedRoot))
            {
                throw new DirectoryNotFoundException(
                    "Музыкальная папка не найдена или недоступна:\n" +
                    normalizedRoot);
            }

            lock (_syncRoot)
            {
                ThrowIfDisposed();

                StopWatcherCore();

                _rootDirectory = normalizedRoot;
                _watcher = CreateWatcher(normalizedRoot);
                _watcher.EnableRaisingEvents = true;
            }
        }


        public void Stop()
        {
            lock (_syncRoot)
            {
                if (_disposed)
                    return;

                _debounceTimer.Change(
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);

                StopWatcherCore();
                _rootDirectory = null;
                _pendingReason = string.Empty;
            }
        }


        // ------------------------------------------------------------
        // СОЗДАНИЕ FILESYSTEMWATCHER
        // ------------------------------------------------------------

        private FileSystemWatcher CreateWatcher(string rootDirectory)
        {
            var watcher =
                new FileSystemWatcher(rootDirectory)
                {
                    IncludeSubdirectories = true,
                    Filter = "*",
                    NotifyFilter =
                        NotifyFilters.FileName |
                        NotifyFilters.DirectoryName |
                        NotifyFilters.LastWrite |
                        NotifyFilters.Size |
                        NotifyFilters.CreationTime,
                    InternalBufferSize = 32 * 1024,
                    EnableRaisingEvents = false
                };

            watcher.Created += Watcher_Changed;
            watcher.Changed += Watcher_Changed;
            watcher.Deleted += Watcher_Changed;
            watcher.Renamed += Watcher_Renamed;
            watcher.Error += Watcher_Error;

            return watcher;
        }


        private void StopWatcherCore()
        {
            FileSystemWatcher? watcher = _watcher;
            _watcher = null;

            if (watcher == null)
                return;

            watcher.EnableRaisingEvents = false;

            watcher.Created -= Watcher_Changed;
            watcher.Changed -= Watcher_Changed;
            watcher.Deleted -= Watcher_Changed;
            watcher.Renamed -= Watcher_Renamed;
            watcher.Error -= Watcher_Error;

            watcher.Dispose();
        }


        // ------------------------------------------------------------
        // ОБРАБОТКА СОБЫТИЙ ФАЙЛОВОЙ СИСТЕМЫ
        // ------------------------------------------------------------

        private void Watcher_Changed(
            object sender,
            FileSystemEventArgs e)
        {
            ScheduleSynchronization(
                "Обнаружено изменение в музыкальной папке.");
        }


        private void Watcher_Renamed(
            object sender,
            RenamedEventArgs e)
        {
            ScheduleSynchronization(
                "Обнаружено переименование или перемещение файла.");
        }


        private void Watcher_Error(
            object sender,
            ErrorEventArgs e)
        {
            string reason =
                e.GetException() is InternalBufferOverflowException
                    ? "Очередь уведомлений файловой системы переполнена. " +
                      "Требуется полная проверка музыкальной папки."
                    : "Наблюдение за музыкальной папкой сообщило об ошибке. " +
                      "Требуется полная проверка.";

            // При потере части уведомлений пересоздаём наблюдатель.
            // Проверку запускаем независимо от результата пересоздания.
            TryRestartWatcher();

            ScheduleSynchronization(reason);
        }


        private void ScheduleSynchronization(string reason)
        {
            lock (_syncRoot)
            {
                if (_disposed)
                    return;

                _pendingReason = reason;

                _debounceTimer.Change(
                    DebounceDelay,
                    Timeout.InfiniteTimeSpan);
            }
        }


        private void DebounceTimer_Tick(object? state)
        {
            string reason;

            lock (_syncRoot)
            {
                if (_disposed ||
                    string.IsNullOrWhiteSpace(_pendingReason))
                {
                    return;
                }

                reason = _pendingReason;
                _pendingReason = string.Empty;
            }

            try
            {
                ChangeDetected?.Invoke(
                    this,
                    new LibraryFileSystemChangeEventArgs(reason));
            }
            catch
            {
                // Ошибка подписчика не должна завершить поток таймера
                // или остановить последующее наблюдение за папкой.
            }
        }


        // ------------------------------------------------------------
        // ВОССТАНОВЛЕНИЕ НАБЛЮДАТЕЛЯ
        // ------------------------------------------------------------

        private void TryRestartWatcher()
        {
            lock (_syncRoot)
            {
                if (_disposed ||
                    string.IsNullOrWhiteSpace(_rootDirectory))
                {
                    return;
                }

                try
                {
                    string root = _rootDirectory;

                    StopWatcherCore();

                    if (!Directory.Exists(root))
                        return;

                    _watcher = CreateWatcher(root);
                    _watcher.EnableRaisingEvents = true;
                }
                catch
                {
                    // Полная синхронизация всё равно будет запрошена.
                    // При следующем событии или перезапуске приложения
                    // наблюдатель будет создан повторно.
                    StopWatcherCore();
                }
            }
        }


        // ------------------------------------------------------------
        // ОСВОБОЖДЕНИЕ РЕСУРСОВ
        // ------------------------------------------------------------

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(
                    nameof(LibraryFileSystemWatcher));
            }
        }


        public void Dispose()
        {
            lock (_syncRoot)
            {
                if (_disposed)
                    return;

                _disposed = true;

                _debounceTimer.Change(
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);

                StopWatcherCore();
                _rootDirectory = null;
                _pendingReason = string.Empty;
            }

            _debounceTimer.Dispose();
        }
    }
}
