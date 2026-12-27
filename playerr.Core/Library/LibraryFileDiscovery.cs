
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;

namespace playerr.Library
{
    /// <summary>
    /// Представляет найденный музыкальный файл
    /// и его базовые файловые характеристики.
    ///
    /// Пока не содержит прочитанных тегов и SHA-256.
    /// </summary>
    public sealed class DiscoveredAudioFile
    {
        public string FilePath { get; init; } = string.Empty;

        public long? FileOrderNumber { get; init; }

        public long FileSizeBytes { get; init; }

        public DateTimeOffset FileLastWriteTimeUtc { get; init; }

        public string PhysicalFileIdentity { get; init; } = string.Empty;
    }


    /// <summary>
    /// Описывает ошибку доступа к папке или файлу
    /// во время обнаружения музыкальной библиотеки.
    /// </summary>
    public sealed class LibraryFileDiscoveryError
    {
        public string Path { get; init; } = string.Empty;

        public string Message { get; init; } = string.Empty;
    }


    /// <summary>
    /// Результат обнаружения музыкальных файлов.
    /// </summary>
    public sealed class LibraryFileDiscoveryResult
    {
        public IReadOnlyList<DiscoveredAudioFile> Files { get; }

        public IReadOnlyList<LibraryFileDiscoveryError> Errors { get; }

        internal LibraryFileDiscoveryResult(
            IReadOnlyList<DiscoveredAudioFile> files,
            IReadOnlyList<LibraryFileDiscoveryError> errors)
        {
            Files = files;
            Errors = errors;
        }
    }


    /// <summary>
    /// Обнаруживает музыкальные файлы в выбранной папке
    /// и её вложенных каталогах.
    ///
    /// Выполняет только файловое обнаружение:
    /// - находит поддерживаемые музыкальные расширения;
    /// - получает размер файла;
    /// - получает дату последнего изменения;
    /// - извлекает FileOrderNumber из имени файла;
    /// - сортирует результат по основному порядку библиотеки.
    ///
    /// Не читает музыкальные теги.
    /// Не вычисляет SHA-256.
    /// Не обращается к SQLite.
    /// Не изменяет и не удаляет физические файлы.
    ///
    /// Операцию рекомендуется вызывать из фонового рабочего процесса.
    /// </summary>
    public sealed class LibraryFileDiscovery
    {
        // ------------------------------------------------------------
        // ПОДДЕРЖИВАЕМЫЕ РАСШИРЕНИЯ
        // ------------------------------------------------------------

        private static readonly HashSet<string> SupportedExtensions =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ".mp3",
                ".flac",
                ".wav",
                ".wave",
                ".m4a",
                ".m4b",
                ".mp4",
                ".aac",
                ".ogg",
                ".oga",
                ".opus",
                ".wma",
                ".aif",
                ".aiff",
                ".ape",
                ".wv",
                ".tta",
                ".dsf",
                ".dff",
                ".mpc"
            };


        // ------------------------------------------------------------
        // ОБНАРУЖЕНИЕ ФАЙЛОВ
        // ------------------------------------------------------------

        /// <summary>
        /// Обходит выбранную папку и находит музыкальные файлы.
        ///
        /// recursive = true:
        /// проверяет также все вложенные папки.
        ///
        /// recursive = false:
        /// проверяет только файлы непосредственно в выбранной папке.
        ///
        /// Ошибка доступа к отдельной вложенной папке или файлу
        /// не прекращает обнаружение остальных доступных файлов.
        ///
        /// При отмене выбрасывается OperationCanceledException.
        /// </summary>
        public LibraryFileDiscoveryResult Discover(
            string rootDirectory,
            bool recursive = true,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException(
                    "Путь к папке библиотеки не может быть пустым.",
                    nameof(rootDirectory));
            }

            cancellationToken.ThrowIfCancellationRequested();

            string normalizedRoot =
                Path.GetFullPath(rootDirectory);

            if (!Directory.Exists(normalizedRoot))
            {
                throw new DirectoryNotFoundException(
                    "Папка музыкальной библиотеки не найдена: " +
                    normalizedRoot);
            }

            var discoveredFiles =
                new List<DiscoveredAudioFile>();

            var errors =
                new List<LibraryFileDiscoveryError>();

            // Корневая папка тоже не должна быть перенаправлением:
            // иначе сканирование фактически может выйти за выбранную
            // пользователем музыкальную папку.
            try
            {
                FileAttributes rootAttributes =
                    File.GetAttributes(normalizedRoot);

                if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
                {
                    AddError(
                        errors,
                        normalizedRoot,
                        "Корневая музыкальная папка является символической " +
                        "ссылкой или перенаправленным каталогом. " +
                        "Полная проверка её содержимого невозможна.");

                    return new LibraryFileDiscoveryResult(
                        discoveredFiles.ToArray(),
                        errors.ToArray());
                }
            }
            catch (Exception exception) when (
                IsFileSystemException(exception))
            {
                AddError(
                    errors,
                    normalizedRoot,
                    exception);

                return new LibraryFileDiscoveryResult(
                    discoveredFiles.ToArray(),
                    errors.ToArray());
            }

            var visitedDirectories =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            var discoveredPaths =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            var directories =
                new Stack<string>();

            directories.Push(normalizedRoot);


            // --------------------------------------------------------
            // ОБХОД КАТАЛОГОВ
            // --------------------------------------------------------

            while (directories.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string currentDirectory =
                    directories.Pop();

                string normalizedDirectory;

                try
                {
                    normalizedDirectory =
                        Path.GetFullPath(currentDirectory);
                }
                catch (Exception exception) when (
                    IsFileSystemException(exception))
                {
                    AddError(
                        errors,
                        currentDirectory,
                        exception);

                    continue;
                }

                // Не обрабатываем один и тот же путь повторно.
                if (!visitedDirectories.Add(normalizedDirectory))
                    continue;


                // ----------------------------------------------------
                // ВЛОЖЕННЫЕ ПАПКИ
                // ----------------------------------------------------

                if (recursive)
                {
                    try
                    {
                        foreach (string subdirectory in
                            Directory.EnumerateDirectories(
                                normalizedDirectory))
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            try
                            {
                                FileAttributes attributes =
                                    File.GetAttributes(subdirectory);

                                // Перенаправленный каталог нельзя
                                // молча пропускать: в нём могут находиться
                                // записи, которые тогда ошибочно сочтутся
                                // удалёнными. Фиксируем ошибку, чтобы вся
                                // синхронизация была отменена.
                                if ((attributes &
                                     FileAttributes.ReparsePoint) != 0)
                                {
                                    AddError(
                                        errors,
                                        subdirectory,
                                        "Вложенная папка является символической " +
                                        "ссылкой или перенаправленным каталогом. " +
                                        "Полная проверка её содержимого невозможна.");

                                    continue;
                                }

                                directories.Push(subdirectory);
                            }
                            catch (Exception exception) when (
                                IsFileSystemException(exception))
                            {
                                AddError(
                                    errors,
                                    subdirectory,
                                    exception);
                            }
                        }
                    }
                    catch (Exception exception) when (
                        IsFileSystemException(exception))
                    {
                        AddError(
                            errors,
                            normalizedDirectory,
                            exception);
                    }
                }


                // ----------------------------------------------------
                // ФАЙЛЫ В ТЕКУЩЕЙ ПАПКЕ
                // ----------------------------------------------------

                try
                {
                    foreach (string filePath in
                        Directory.EnumerateFiles(
                            normalizedDirectory))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        string extension =
                            Path.GetExtension(filePath);

                        if (!SupportedExtensions.Contains(extension))
                            continue;

                        string normalizedFilePath;

                        try
                        {
                            normalizedFilePath =
                                Path.GetFullPath(filePath);
                        }
                        catch (Exception exception) when (
                            IsFileSystemException(exception))
                        {
                            AddError(
                                errors,
                                filePath,
                                exception);

                            continue;
                        }

                        // Один и тот же путь не добавляется дважды.
                        if (!discoveredPaths.Add(normalizedFilePath))
                            continue;

                        try
                        {
                            var fileInfo =
                                new FileInfo(normalizedFilePath);

                            fileInfo.Refresh();

                            if (!fileInfo.Exists)
                            {
                                AddError(
                                    errors,
                                    normalizedFilePath,
                                    "Файл исчез во время обнаружения.");

                                continue;
                            }

                            DateTimeOffset lastWriteUtc =
                                new DateTimeOffset(
                                    fileInfo.LastWriteTimeUtc);

                            discoveredFiles.Add(
                                new DiscoveredAudioFile
                                {
                                    FilePath = normalizedFilePath,

                                    FileOrderNumber =
                                        ParseFileOrderNumber(
                                            fileInfo.Name),

                                    FileSizeBytes =
                                        fileInfo.Length,

                                    FileLastWriteTimeUtc =
                                        lastWriteUtc,

                                    PhysicalFileIdentity =
                                        PhysicalFileIdentityReader.Read(
                                            normalizedFilePath)
                                });
                        }
                        catch (Exception exception) when (
                            IsFileSystemException(exception))
                        {
                            AddError(
                                errors,
                                normalizedFilePath,
                                exception);
                        }
                    }
                }
                catch (Exception exception) when (
                    IsFileSystemException(exception))
                {
                    AddError(
                        errors,
                        normalizedDirectory,
                        exception);
                }
            }


            // --------------------------------------------------------
            // СОРТИРОВКА В ОСНОВНОМ ПОРЯДКЕ БИБЛИОТЕКИ
            // --------------------------------------------------------

            discoveredFiles.Sort(CompareFiles);

            return new LibraryFileDiscoveryResult(
                discoveredFiles.ToArray(),
                errors.ToArray());
        }


        // ------------------------------------------------------------
        // ИЗВЛЕЧЕНИЕ НОМЕРА ИЗ ИМЕНИ ФАЙЛА
        // ------------------------------------------------------------

        /// <summary>
        /// Извлекает только непрерывную последовательность
        /// начальных цифр до первой точки в имени файла.
        ///
        /// Примеры:
        ///
        /// "2198. The Strokes - Lonely In The Future.mp3"
        ///     -> 2198
        ///
        /// "1450.1.klas"
        ///     -> 1450
        ///
        /// "The Strokes - Reptilia.mp3"
        ///     -> null
        ///
        /// "1450 Track.mp3"
        ///     -> null
        ///
        /// Если число отсутствует или выходит за диапазон Int64,
        /// возвращается null.
        /// </summary>
        public static long? ParseFileOrderNumber(
            string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return null;

            int firstDot =
                fileName.IndexOf('.');

            if (firstDot <= 0)
                return null;

            ReadOnlySpan<char> digits =
                fileName.AsSpan(0, firstDot);

            for (int i = 0; i < digits.Length; i++)
            {
                if (digits[i] < '0' || digits[i] > '9')
                    return null;
            }

            if (!long.TryParse(
                digits,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out long orderNumber))
            {
                return null;
            }

            return orderNumber;
        }


        // ------------------------------------------------------------
        // ОСНОВНАЯ СОРТИРОВКА
        // ------------------------------------------------------------

        private static int CompareFiles(
            DiscoveredAudioFile? left,
            DiscoveredAudioFile? right)
        {
            if (ReferenceEquals(left, right))
                return 0;

            if (left == null)
                return 1;

            if (right == null)
                return -1;

            // Записи с известным номером идут первыми.
            if (left.FileOrderNumber.HasValue !=
                right.FileOrderNumber.HasValue)
            {
                return left.FileOrderNumber.HasValue
                    ? -1
                    : 1;
            }

            // Основной порядок — по убыванию номера.
            if (left.FileOrderNumber.HasValue)
            {
                int numberComparison =
                    right.FileOrderNumber.Value.CompareTo(
                        left.FileOrderNumber.Value);

                if (numberComparison != 0)
                    return numberComparison;
            }

            // Вторичная сортировка — путь без учёта регистра.
            int pathComparison =
                StringComparer.OrdinalIgnoreCase.Compare(
                    left.FilePath,
                    right.FilePath);

            if (pathComparison != 0)
                return pathComparison;

            // Последний стабильный критерий.
            return StringComparer.Ordinal.Compare(
                left.FilePath,
                right.FilePath);
        }


        // ------------------------------------------------------------
        // КЛАССИФИКАЦИЯ ОШИБОК ФАЙЛОВОЙ СИСТЕМЫ
        // ------------------------------------------------------------

        private static bool IsFileSystemException(
            Exception exception)
        {
            return exception is IOException ||
                   exception is UnauthorizedAccessException ||
                   exception is SecurityException ||
                   exception is ArgumentException ||
                   exception is NotSupportedException;
        }


        // ------------------------------------------------------------
        // СОХРАНЕНИЕ ИНФОРМАЦИИ ОБ ОШИБКЕ
        // ------------------------------------------------------------

        private static void AddError(
            ICollection<LibraryFileDiscoveryError> errors,
            string path,
            Exception exception)
        {
            errors.Add(
                new LibraryFileDiscoveryError
                {
                    Path = path,
                    Message = exception.Message
                });
        }


        private static void AddError(
            ICollection<LibraryFileDiscoveryError> errors,
            string path,
            string message)
        {
            errors.Add(
                new LibraryFileDiscoveryError
                {
                    Path = path,
                    Message = message
                });
        }
    }
}
