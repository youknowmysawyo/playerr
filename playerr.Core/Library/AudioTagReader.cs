
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace playerr.Library
{
    /// <summary>
    /// Содержит метаданные, прочитанные из музыкального файла.
    ///
    /// Отсутствующие или пустые теги представлены значением null
    /// либо пустым списком.
    ///
    /// Результат не связан с SQLite и не изменяет исходный файл.
    /// </summary>
    public sealed class AudioTagReadResult
    {
        public string? Title { get; init; }

        public IReadOnlyList<string> ArtistNames { get; init; }
            = Array.Empty<string>();

        public string? AlbumTitle { get; init; }

        public IReadOnlyList<string> AlbumArtistNames { get; init; }
            = Array.Empty<string>();

        public uint? Year { get; init; }

        public IReadOnlyList<string> GenreNames { get; init; }
            = Array.Empty<string>();

        public IReadOnlyList<string> ComposerNames { get; init; }
            = Array.Empty<string>();

        public string? Comment { get; init; }

        public uint? TagTrackNumber { get; init; }

        public uint? TagTrackCount { get; init; }

        public uint? DiscNumber { get; init; }

        public uint? DiscCount { get; init; }

        public TimeSpan? Duration { get; init; }

        public uint? BitrateKbps { get; init; }

        public uint? SampleRateHz { get; init; }

        public ushort? Channels { get; init; }
    }


    /// <summary>
    /// Читает музыкальные теги и технические характеристики
    /// поддерживаемых TagLibSharp форматов.
    ///
    /// Для ID3v2.3 дополнительно читает исходные кадры TPE1
    /// и TPE2, чтобы TagLibSharp не разделял имена исполнителей
    /// по символу '/'.
    ///
    /// Не изменяет теги и не сохраняет изменения в файле.
    /// Не обращается к SQLite.
    /// Не вычисляет SHA-256.
    ///
    /// Вызывать из фонового рабочего процесса.
    /// </summary>
    public sealed class AudioTagReader
    {
        private const int MaximumId3TagSize =
            64 * 1024 * 1024;

        private static readonly Regex
            CollaborationSeparatorRegex =
                new Regex(
                    @"\s+&\s+|\s+[xх]\s+",
                    RegexOptions.IgnoreCase |
                    RegexOptions.CultureInvariant |
                    RegexOptions.Compiled);


        // ------------------------------------------------------------
        // ВНУТРЕННЯЯ МОДЕЛЬ ИСХОДНЫХ КАДРОВ ID3v2.3
        // ------------------------------------------------------------

        private sealed class Id3v23ArtistFrames
        {
            public IReadOnlyList<string> PerformerNames { get; }

            public IReadOnlyList<string> AlbumArtistNames { get; }

            public Id3v23ArtistFrames(
                IReadOnlyList<string> performerNames,
                IReadOnlyList<string> albumArtistNames)
            {
                PerformerNames = performerNames;
                AlbumArtistNames = albumArtistNames;
            }
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ТЕГОВ
        // ------------------------------------------------------------

        /// <summary>
        /// Читает теги и технические характеристики одного файла.
        ///
        /// Тип файла определяется TagLibSharp автоматически.
        ///
        /// Для ID3v2.3 кадры TPE1 и TPE2 дополнительно читаются
        /// непосредственно из исходных данных файла.
        ///
        /// Если специальное чтение ID3v2.3 невозможно,
        /// используется стандартное чтение TagLibSharp.
        ///
        /// Если файл отсутствует, повреждён или имеет
        /// неподдерживаемый формат, исходная ошибка передаётся
        /// вызывающему коду.
        /// </summary>
        public AudioTagReadResult Read(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException(
                    "Путь к музыкальному файлу не может быть пустым.",
                    nameof(filePath));
            }

            string normalizedPath =
                Path.GetFullPath(filePath);


            // Читаем исходные TPE1/TPE2 до обращения
            // к TagLibSharp.Performers и AlbumArtists.
            //
            // Это важно: обращение к этим свойствам запускает
            // автоматическое разделение TPE1/TPE2 по '/'.

            Id3v23ArtistFrames? rawArtistFrames =
                TryReadId3v23ArtistFrames(
                    normalizedPath);


            using TagLib.File mediaFile =
                TagLib.File.Create(normalizedPath);

            TagLib.Tag? tag = mediaFile.Tag;

            TagLib.Properties? properties =
                mediaFile.Properties;


            // --------------------------------------------------------
            // ИСПОЛНИТЕЛИ КОМПОЗИЦИИ
            // --------------------------------------------------------

            IReadOnlyList<string> artistNames;

            if (rawArtistFrames != null &&
                rawArtistFrames.PerformerNames.Count > 0)
            {
                // Используем исходные значения TPE1.
                //
                // "/" остаётся частью имени исполнителя.
                // "&", "x" и "х" с пробелами вокруг них
                // обозначают совместное исполнение.

                artistNames =
                    ParseTrackArtistCredits(
                        rawArtistFrames.PerformerNames);
            }
            else
            {
                // Для остальных форматов и случаев,
                // когда исходный TPE1 отсутствует или
                // его чтение не удалось, используем TagLibSharp.

                artistNames =
                    ReadStringArray(
                        tag?.Performers);
            }


            // --------------------------------------------------------
            // ИСПОЛНИТЕЛИ АЛЬБОМА
            // --------------------------------------------------------

            IReadOnlyList<string> albumArtistNames;

            if (rawArtistFrames != null &&
                rawArtistFrames.AlbumArtistNames.Count > 0)
            {
                // Сохраняем исходные значения TPE2 без разделения.
                //
                // Например:
                // "25/17" остаётся одним именем.
                // "Liaze, equal" остаётся одним исходным кредитом.
                //
                // Разбор составных имён альбома выполняет
                // LibraryAlbumBuilder.

                albumArtistNames =
                    ReadStringArray(
                        rawArtistFrames.AlbumArtistNames);
            }
            else
            {
                albumArtistNames =
                    ReadStringArray(
                        tag?.AlbumArtists);
            }


            // --------------------------------------------------------
            // ИТОГОВЫЙ РЕЗУЛЬТАТ
            // --------------------------------------------------------

            return new AudioTagReadResult
            {
                Title =
                    NormalizeText(tag?.Title),

                ArtistNames =
                    artistNames,

                AlbumTitle =
                    NormalizeText(tag?.Album),

                AlbumArtistNames =
                    albumArtistNames,

                Year =
                    tag != null
                        ? PositiveOrNull(tag.Year)
                        : null,

                GenreNames =
                    ReadStringArray(tag?.Genres),

                ComposerNames =
                    ReadStringArray(tag?.Composers),

                Comment =
                    NormalizeText(tag?.Comment),

                TagTrackNumber =
                    tag != null
                        ? PositiveOrNull(tag.Track)
                        : null,

                TagTrackCount =
                    tag != null
                        ? PositiveOrNull(tag.TrackCount)
                        : null,

                DiscNumber =
                    tag != null
                        ? PositiveOrNull(tag.Disc)
                        : null,

                DiscCount =
                    tag != null
                        ? PositiveOrNull(tag.DiscCount)
                        : null,

                Duration =
                    ReadDuration(properties),

                BitrateKbps =
                    ReadPositiveUInt32(
                        properties?.AudioBitrate ?? 0),

                SampleRateHz =
                    ReadPositiveUInt32(
                        properties?.AudioSampleRate ?? 0),

                Channels =
                    ReadChannels(
                        properties?.AudioChannels ?? 0)
            };
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ИСХОДНЫХ КАДРОВ ID3v2.3
        // ------------------------------------------------------------

        /// <summary>
        /// Извлекает исходные TPE1 и TPE2 из ID3v2.3.
        ///
        /// Не использует TagLibSharp.Performers, поскольку
        /// это свойство уже возвращает разделённые значения.
        ///
        /// При неподдерживаемой структуре возвращает null:
        /// вызывающий код использует обычный TagLibSharp.
        /// </summary>
        private static Id3v23ArtistFrames?
            TryReadId3v23ArtistFrames(string filePath)
        {
            try
            {
                using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite);

                byte[] header = new byte[10];

                if (!ReadExactly(stream, header))
                    return null;

                if (header[0] != (byte)'I' ||
                    header[1] != (byte)'D' ||
                    header[2] != (byte)'3')
                {
                    return null;
                }

                byte majorVersion = header[3];

                // Специальная обработка предназначена
                // только для ID3v2.3.

                if (majorVersion != 3)
                    return null;

                byte headerFlags = header[5];

                // Reserved bits не должны быть установлены.
                if ((headerFlags & 0x1F) != 0)
                    return null;


                // Размер ID3-тега задаётся четырьмя syncsafe-байтами.

                for (int i = 6; i <= 9; i++)
                {
                    if ((header[i] & 0x80) != 0)
                        return null;
                }

                int tagSize =
                    (header[6] << 21) |
                    (header[7] << 14) |
                    (header[8] << 7) |
                    header[9];

                if (tagSize < 0 ||
                    tagSize > MaximumId3TagSize ||
                    tagSize > stream.Length - stream.Position)
                {
                    return null;
                }


                // В ID3v2.3 без unsynchronisation можно читать
                // заголовки кадров прямо из файла. Большие APIC
                // и другие бинарные кадры пропускаются через Seek:
                // в памяти остаются только нужные TPE1/TPE2.
                //
                // При unsynchronisation сохраняем прежний путь:
                // сначала нормализуем всё тело тега, затем разбираем
                // кадры. Это не меняет обработку таких тегов.

                if ((headerFlags & 0x80) != 0)
                {
                    byte[] body = new byte[tagSize];

                    if (!ReadExactly(stream, body))
                        return null;

                    body = RemoveUnsynchronisation(body);

                    return ParseId3v23ArtistFramesFromBuffer(
                        body,
                        (headerFlags & 0x40) != 0);
                }

                return ParseId3v23ArtistFramesFromStream(
                    stream,
                    tagSize,
                    (headerFlags & 0x40) != 0);
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is ArgumentException ||
                ex is OverflowException)
            {
                // Специальное чтение является дополнительным.
                // При ошибке основной TagLibSharp-путь остаётся доступен.

                return null;
            }
        }


        private static Id3v23ArtistFrames?
            ParseId3v23ArtistFramesFromStream(
                FileStream stream,
                int tagSize,
                bool hasExtendedHeader)
        {
            int remaining = tagSize;

            // --------------------------------------------------------
            // EXTENDED HEADER
            // --------------------------------------------------------

            if (hasExtendedHeader)
            {
                if (remaining < 4)
                    return null;

                byte[] extendedHeaderSizeBytes = new byte[4];

                if (!ReadExactly(
                    stream,
                    extendedHeaderSizeBytes))
                {
                    return null;
                }

                remaining -= 4;

                uint extendedHeaderPayloadSize =
                    ReadUInt32BigEndian(
                        extendedHeaderSizeBytes,
                        0);

                if (extendedHeaderPayloadSize > int.MaxValue ||
                    extendedHeaderPayloadSize > remaining)
                {
                    return null;
                }

                stream.Seek(
                    extendedHeaderPayloadSize,
                    SeekOrigin.Current);

                remaining -=
                    (int)extendedHeaderPayloadSize;
            }


            // --------------------------------------------------------
            // ЧТЕНИЕ ТОЛЬКО TPE1 И TPE2
            // --------------------------------------------------------

            var performerNames =
                new List<string>();

            var albumArtistNames =
                new List<string>();

            byte[] frameHeader = new byte[10];

            while (remaining >= 10)
            {
                if (!ReadExactly(stream, frameHeader))
                    return null;

                remaining -= 10;

                // Нулевой байт означает начало padding.
                if (frameHeader[0] == 0)
                    break;

                string frameId =
                    Encoding.ASCII.GetString(
                        frameHeader,
                        0,
                        4);

                if (!IsValidFrameIdentifier(frameId))
                    return null;

                uint frameSize =
                    ReadUInt32BigEndian(
                        frameHeader,
                        4);

                if (frameSize > int.MaxValue ||
                    frameSize > remaining)
                {
                    return null;
                }

                int frameDataLength =
                    (int)frameSize;

                byte formatFlags =
                    frameHeader[9];

                bool isPerformerFrame =
                    frameId == "TPE1";

                bool isAlbumArtistFrame =
                    frameId == "TPE2";

                if (!isPerformerFrame &&
                    !isAlbumArtistFrame)
                {
                    // APIC с обложкой и все остальные ненужные
                    // кадры не загружаются в managed-массивы.
                    stream.Seek(
                        frameDataLength,
                        SeekOrigin.Current);

                    remaining -= frameDataLength;
                    continue;
                }

                // TagLibSharp не сможет корректно предоставить
                // исходный текст кадра, если он сжат или зашифрован.
                // В таком случае используем обычное чтение TagLibSharp.
                if ((formatFlags & 0xC0) != 0)
                    return null;

                byte[] frameData =
                    new byte[frameDataLength];

                if (!ReadExactly(stream, frameData))
                    return null;

                remaining -= frameDataLength;

                int dataOffset = 0;
                int dataLength = frameDataLength;

                // Grouping identity:
                // первый байт данных — идентификатор группы.
                if ((formatFlags & 0x20) != 0)
                {
                    if (dataLength < 1)
                        return null;

                    dataOffset++;
                    dataLength--;
                }

                if (dataLength <= 0)
                    continue;

                string value =
                    DecodeId3v23Text(
                        frameData,
                        dataOffset,
                        dataLength);

                if (string.IsNullOrWhiteSpace(value))
                    continue;

                if (isPerformerFrame)
                    performerNames.Add(value);
                else
                    albumArtistNames.Add(value);
            }

            return new Id3v23ArtistFrames(
                performerNames.ToArray(),
                albumArtistNames.ToArray());
        }


        private static Id3v23ArtistFrames?
            ParseId3v23ArtistFramesFromBuffer(
                byte[] body,
                bool hasExtendedHeader)
        {
            // Буферный путь остаётся для ID3v2.3 с
            // unsynchronisation. Его поведение сохранено.

            int offset = 0;

            if (hasExtendedHeader)
            {
                if (body.Length < 4)
                    return null;

                uint extendedHeaderPayloadSize =
                    ReadUInt32BigEndian(
                        body,
                        0);

                long totalExtendedHeaderSize =
                    4L + extendedHeaderPayloadSize;

                if (totalExtendedHeaderSize > body.Length)
                    return null;

                offset =
                    (int)totalExtendedHeaderSize;
            }

            var performerNames =
                new List<string>();

            var albumArtistNames =
                new List<string>();

            while (offset + 10 <= body.Length)
            {
                if (body[offset] == 0)
                    break;

                string frameId =
                    Encoding.ASCII.GetString(
                        body,
                        offset,
                        4);

                if (!IsValidFrameIdentifier(frameId))
                    return null;

                uint frameSize =
                    ReadUInt32BigEndian(
                        body,
                        offset + 4);

                if (frameSize > int.MaxValue)
                    return null;

                int frameDataLength =
                    (int)frameSize;

                if (frameDataLength >
                    body.Length - offset - 10)
                {
                    return null;
                }

                byte formatFlags =
                    body[offset + 9];

                bool isPerformerFrame =
                    frameId == "TPE1";

                bool isAlbumArtistFrame =
                    frameId == "TPE2";

                if (isPerformerFrame ||
                    isAlbumArtistFrame)
                {
                    if ((formatFlags & 0xC0) != 0)
                        return null;

                    int dataOffset =
                        offset + 10;

                    int dataLength =
                        frameDataLength;

                    if ((formatFlags & 0x20) != 0)
                    {
                        if (dataLength < 1)
                            return null;

                        dataOffset++;
                        dataLength--;
                    }

                    if (dataLength > 0)
                    {
                        string value =
                            DecodeId3v23Text(
                                body,
                                dataOffset,
                                dataLength);

                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            if (isPerformerFrame)
                                performerNames.Add(value);
                            else
                                albumArtistNames.Add(value);
                        }
                    }
                }

                offset += 10 + frameDataLength;
            }

            return new Id3v23ArtistFrames(
                performerNames.ToArray(),
                albumArtistNames.ToArray());
        }


        // ------------------------------------------------------------
        // СНЯТИЕ UNSYNCHRONISATION
        // ------------------------------------------------------------

        private static byte[] RemoveUnsynchronisation(
            byte[] data)
        {
            var result =
                new List<byte>(data.Length);

            for (int i = 0; i < data.Length; i++)
            {
                byte current = data[i];

                result.Add(current);

                // В ID3 unsynchronisation после 0xFF
                // вставляется дополнительный 0x00.
                if (current == 0xFF &&
                    i + 1 < data.Length &&
                    data[i + 1] == 0x00)
                {
                    i++;
                }
            }

            return result.ToArray();
        }


        // ------------------------------------------------------------
        // ДЕКОДИРОВАНИЕ ТЕКСТОВОГО КАДРА ID3v2.3
        // ------------------------------------------------------------

        private static string DecodeId3v23Text(
            byte[] data,
            int offset,
            int length)
        {
            if (length <= 0 ||
                offset < 0 ||
                offset + length > data.Length)
            {
                throw new InvalidDataException(
                    "Пустое или некорректное содержимое текстового кадра.");
            }

            byte encoding = data[offset];

            int textOffset = offset + 1;
            int textLength = length - 1;

            string result;

            switch (encoding)
            {
                case 0:
                    // ISO-8859-1.
                    result =
                        Encoding.Latin1.GetString(
                            data,
                            textOffset,
                            textLength);
                    break;


                case 1:
                    // UTF-16 с BOM.

                    if (textLength < 2)
                    {
                        throw new InvalidDataException(
                            "UTF-16 кадр не содержит BOM.");
                    }

                    Encoding decoder;

                    if (data[textOffset] == 0xFF &&
                        data[textOffset + 1] == 0xFE)
                    {
                        decoder = Encoding.Unicode;

                        textOffset += 2;
                        textLength -= 2;
                    }
                    else if (data[textOffset] == 0xFE &&
                             data[textOffset + 1] == 0xFF)
                    {
                        decoder = Encoding.BigEndianUnicode;

                        textOffset += 2;
                        textLength -= 2;
                    }
                    else
                    {
                        throw new InvalidDataException(
                            "В UTF-16 кадре отсутствует распознанный BOM.");
                    }

                    if (textLength % 2 != 0)
                    {
                        throw new InvalidDataException(
                            "Некорректная длина UTF-16 кадра.");
                    }

                    result =
                        decoder.GetString(
                            data,
                            textOffset,
                            textLength);

                    break;


                default:
                    throw new InvalidDataException(
                        "Неподдерживаемый тип кодировки ID3v2.3: " +
                        encoding + ".");
            }

            return result
                .TrimEnd('\0')
                .Trim();
        }


        // ------------------------------------------------------------
        // ПРОВЕРКА ИДЕНТИФИКАТОРА КАДРА
        // ------------------------------------------------------------

        private static bool IsValidFrameIdentifier(
            string frameId)
        {
            if (frameId.Length != 4)
                return false;

            foreach (char character in frameId)
            {
                bool isUppercaseLetter =
                    character >= 'A' &&
                    character <= 'Z';

                bool isDigit =
                    character >= '0' &&
                    character <= '9';

                if (!isUppercaseLetter && !isDigit)
                    return false;
            }

            return true;
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ 32-БИТНОГО BIG-ENDIAN ЧИСЛА
        // ------------------------------------------------------------

        private static uint ReadUInt32BigEndian(
            byte[] data,
            int offset)
        {
            if (offset < 0 ||
                offset + 4 > data.Length)
            {
                throw new InvalidDataException(
                    "Недостаточно данных для чтения 32-битного числа.");
            }

            return
                ((uint)data[offset] << 24) |
                ((uint)data[offset + 1] << 16) |
                ((uint)data[offset + 2] << 8) |
                data[offset + 3];
        }


        // ------------------------------------------------------------
        // ПОЛНОЕ ЧТЕНИЕ БЛОКА ИЗ ПОТОКА
        // ------------------------------------------------------------

        private static bool ReadExactly(
            Stream stream,
            byte[] buffer)
        {
            int offset = 0;

            while (offset < buffer.Length)
            {
                int read = stream.Read(
                    buffer,
                    offset,
                    buffer.Length - offset);

                if (read <= 0)
                    return false;

                offset += read;
            }

            return true;
        }


        // ------------------------------------------------------------
        // РАЗБОР СОВМЕСТНОГО ИСПОЛНЕНИЯ TPE1
        // ------------------------------------------------------------

        /// <summary>
        /// Разбирает совместное исполнение внутри одного значения TPE1.
        ///
        /// Поддерживаются:
        /// - "Исполнитель 1 & Исполнитель 2";
        /// - "Исполнитель 1 x Исполнитель 2";
        /// - "Исполнитель 1 х Исполнитель 2".
        ///
        /// Символ '/' намеренно не является разделителем.
        /// Запятая тоже не разделяет TPE1 автоматически.
        ///
        /// Порядок исходных значений и повторения сохраняются.
        /// </summary>
        private static IReadOnlyList<string>
            ParseTrackArtistCredits(
                IEnumerable<string> values)
        {
            var result =
                new List<string>();

            foreach (string? sourceValue in values)
            {
                if (string.IsNullOrWhiteSpace(sourceValue))
                    continue;

                string[] parts =
                    CollaborationSeparatorRegex.Split(
                        sourceValue);

                foreach (string part in parts)
                {
                    string normalized =
                        part.Trim();

                    if (normalized.Length > 0)
                    {
                        result.Add(normalized);
                    }
                }
            }

            return Array.AsReadOnly(
                result.ToArray());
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


        // ------------------------------------------------------------
        // ЧТЕНИЕ МАССИВОВ ТЕГОВ
        // ------------------------------------------------------------

        /// <summary>
        /// Убирает только пустые значения и крайние пробелы.
        ///
        /// Порядок элементов и повторяющиеся значения сохраняются.
        /// </summary>
        private static IReadOnlyList<string> ReadStringArray(
            IEnumerable<string>? values)
        {
            if (values == null)
                return Array.Empty<string>();

            string[] result = values
                .Select(NormalizeText)
                .Where(value => value != null)
                .Select(value => value!)
                .ToArray();

            return Array.AsReadOnly(result);
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ЧИСЛОВЫХ ПОЛЕЙ ТЕГОВ
        // ------------------------------------------------------------

        private static uint? PositiveOrNull(uint value)
        {
            return value > 0
                ? value
                : null;
        }


        // ------------------------------------------------------------
        // ЧТЕНИЕ ТЕХНИЧЕСКИХ ХАРАКТЕРИСТИК
        // ------------------------------------------------------------

        private static TimeSpan? ReadDuration(
            TagLib.Properties? properties)
        {
            if (properties == null)
                return null;

            TimeSpan duration =
                properties.Duration;

            return duration > TimeSpan.Zero
                ? duration
                : null;
        }


        private static uint? ReadPositiveUInt32(
            int value)
        {
            if (value <= 0)
                return null;

            return (uint)value;
        }


        private static ushort? ReadChannels(int value)
        {
            if (value <= 0 ||
                value > ushort.MaxValue)
            {
                return null;
            }

            return (ushort)value;
        }
    }
}
