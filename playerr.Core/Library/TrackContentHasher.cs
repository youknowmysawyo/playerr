
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace playerr.Library
{
    /// <summary>
    /// Вычисляет SHA-256 полного содержимого физического
    /// музыкального файла.
    ///
    /// Хеш не зависит от имени файла, его расположения,
    /// названия композиции, исполнителя или тегов.
    ///
    /// Файл читается асинхронно потоком, поэтому его содержимое
    /// не загружается целиком в оперативную память.
    ///
    /// Сервис не обращается к SQLite и не изменяет файлы.
    /// Сохранение полученного хеша выполняет вызывающий код
    /// через TrackRepository.
    /// </summary>
    public sealed class TrackContentHasher
    {
        private const int BufferSize = 128 * 1024;


        // ------------------------------------------------------------
        // ВЫЧИСЛЕНИЕ SHA-256
        // ------------------------------------------------------------

        /// <summary>
        /// Асинхронно вычисляет SHA-256 полного содержимого файла.
        ///
        /// Результат:
        /// строка из 64 шестнадцатеричных символов
        /// в верхнем регистре.
        ///
        /// Во время чтения файл открыт только для чтения.
        /// Это предотвращает его одновременное изменение
        /// или удаление на время вычисления хеша.
        ///
        /// При отмене операции выбрасывается OperationCanceledException.
        ///
        /// Если файл отсутствует или недоступен,
        /// исходная ошибка файловой системы передаётся вызывающему коду.
        /// </summary>
        public async Task<string> ComputeSha256Async(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException(
                    "Путь к музыкальному файлу не может быть пустым.",
                    nameof(filePath));
            }

            cancellationToken.ThrowIfCancellationRequested();

            string normalizedPath =
                Path.GetFullPath(filePath);

            await using var stream = new FileStream(
                normalizedPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
                FileOptions.Asynchronous |
                FileOptions.SequentialScan);

            byte[] hash = await SHA256.HashDataAsync(
                stream,
                cancellationToken).ConfigureAwait(false);

            return Convert.ToHexString(hash);
        }
    }
}
