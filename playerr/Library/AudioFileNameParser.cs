
using System;
using System.IO;

namespace playerr.Library
{
    /// <summary>
    /// Метаданные композиции, извлечённые из имени файла.
    /// </summary>
    public sealed class AudioFileNameMetadata
    {
        public string? ArtistName { get; init; }

        public string? Title { get; init; }
    }


    /// <summary>
    /// Извлекает исполнителя и название композиции
    /// из имени музыкального файла.
    ///
    /// Поддерживаемый формат:
    ///
    /// "2198. The Strokes - Lonely In The Future.mp3"
    ///
    /// Результат:
    /// ArtistName = "The Strokes"
    /// Title = "Lonely In The Future"
    ///
    /// Начальный числовой номер перед первой точкой
    /// удаляется перед разбором.
    ///
    /// Если разделитель " - " отсутствует,
    /// всё оставшееся имя становится названием композиции,
    /// а исполнитель остаётся null.
    ///
    /// Класс не читает теги и не обращается к SQLite.
    /// </summary>
    public sealed class AudioFileNameParser
    {
        private const string ArtistTitleSeparator = " - ";


        // ------------------------------------------------------------
        // РАЗБОР ИМЕНИ ФАЙЛА
        // ------------------------------------------------------------

        public AudioFileNameMetadata Parse(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException(
                    "Имя или путь к музыкальному файлу не может быть пустым.",
                    nameof(filePath));
            }

            string fileName =
                Path.GetFileNameWithoutExtension(filePath);

            if (string.IsNullOrWhiteSpace(fileName))
            {
                return new AudioFileNameMetadata();
            }

            string nameWithoutOrder =
                RemoveLeadingOrderNumber(fileName);

            if (string.IsNullOrWhiteSpace(nameWithoutOrder))
            {
                return new AudioFileNameMetadata();
            }

            int separatorIndex =
                nameWithoutOrder.IndexOf(
                    ArtistTitleSeparator,
                    StringComparison.Ordinal);

            // Если разделитель не найден,
            // всё имя используется как резервное название.
            if (separatorIndex < 0)
            {
                return new AudioFileNameMetadata
                {
                    ArtistName = null,
                    Title = NormalizeText(nameWithoutOrder)
                };
            }

            string artistPart =
                nameWithoutOrder.Substring(
                    0,
                    separatorIndex);

            string titlePart =
                nameWithoutOrder.Substring(
                    separatorIndex + ArtistTitleSeparator.Length);

            string? artistName =
                NormalizeText(artistPart);

            string? title =
                NormalizeText(titlePart);

            // Неполный шаблон не должен создавать
            // ошибочное имя исполнителя.
            if (artistName == null || title == null)
            {
                return new AudioFileNameMetadata
                {
                    ArtistName = null,
                    Title = NormalizeText(nameWithoutOrder)
                };
            }

            return new AudioFileNameMetadata
            {
                ArtistName = artistName,
                Title = title
            };
        }


        // ------------------------------------------------------------
        // УДАЛЕНИЕ НАЧАЛЬНОГО НОМЕРА
        // ------------------------------------------------------------

        /// <summary>
        /// Удаляет только непрерывную последовательность
        /// начальных цифр до первой точки.
        ///
        /// Примеры:
        ///
        /// "2198. The Strokes - Song"
        ///     -> "The Strokes - Song"
        ///
        /// "1450.1.klas"
        ///     -> "1.klas"
        ///
        /// "The Strokes - Song"
        ///     -> "The Strokes - Song"
        ///
        /// Если перед первой точкой находятся не только цифры,
        /// имя остаётся без изменений.
        /// </summary>
        private static string RemoveLeadingOrderNumber(
            string fileName)
        {
            int firstDot =
                fileName.IndexOf('.');

            if (firstDot <= 0)
                return fileName.Trim();

            for (int i = 0; i < firstDot; i++)
            {
                char character = fileName[i];

                if (character < '0' || character > '9')
                    return fileName.Trim();
            }

            return fileName
                .Substring(firstDot + 1)
                .Trim();
        }


        // ------------------------------------------------------------
        // НОРМАЛИЗАЦИЯ ТЕКСТА
        // ------------------------------------------------------------

        private static string? NormalizeText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return value.Trim();
        }
    }
}
