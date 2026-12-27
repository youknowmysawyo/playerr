
using System;
using System.Collections.Generic;
using System.IO;

namespace playerr.Library
{
    /// <summary>
    /// Представляет одну физическую копию музыкального файла.
    ///
    /// Этот класс не зависит от WPF, TagLibSharp или интерфейса плеера.
    /// Он предназначен для хранения данных музыкальной библиотеки.
    ///
    /// Каждый физический файл получает собственный TrackId.
    /// Совпадающие названия, исполнители и содержимое файлов
    /// не являются основанием для объединения записей.
    /// </summary>
    public sealed class TrackRecord
    {
        // ------------------------------------------------------------
        // УНИКАЛЬНЫЙ ИДЕНТИФИКАТОР
        // ------------------------------------------------------------

        /// <summary>
        /// Постоянный идентификатор физического музыкального файла.
        ///
        /// При первом обнаружении файла создаётся новый GUID.
        /// После сохранения в SQLite идентификатор необходимо
        /// повторно использовать при последующих загрузках.
        /// </summary>
        public Guid TrackId { get; init; } = Guid.NewGuid();


        // ------------------------------------------------------------
        // ФИЗИЧЕСКИЙ ФАЙЛ
        // ------------------------------------------------------------

        /// <summary>
        /// Полный путь к музыкальному файлу.
        /// </summary>
        public string FilePath { get; init; } = string.Empty;

        /// <summary>
        /// Устойчивый идентификатор физического файла в Windows.
        /// Не зависит от имени и пути, поэтому сохраняется при
        /// переименовании и перемещении в пределах одного тома.
        /// Одинаковое содержимое разных физических копий
        /// не приводит к совпадению этого идентификатора.
        /// </summary>
        public string? PhysicalFileIdentity { get; init; }

        /// <summary>
        /// Имя файла вместе с расширением.
        /// Вычисляется из FilePath.
        /// </summary>
        public string FileName => Path.GetFileName(FilePath);

        /// <summary>
        /// Числовой порядок композиции из начала имени файла.
        ///
        /// Например:
        /// "2198. The Strokes - Lonely In The Future.mp3" = 2198.
        /// "1450.1.klas" = 1450.
        ///
        /// Это значение не зависит от номера композиции
        /// в музыкальных тегах.
        /// </summary>
        public long? FileOrderNumber { get; init; }

        /// <summary>
        /// Размер физического файла в байтах.
        /// Используется в том числе для обнаружения изменений файла.
        /// </summary>
        public long? FileSizeBytes { get; init; }

        /// <summary>
        /// Время последнего изменения файла.
        /// Хранится в UTC.
        /// </summary>
        public DateTimeOffset? FileLastWriteTimeUtc { get; init; }

        /// <summary>
        /// SHA-256 полного содержимого физического файла.
        ///
        /// Одинаковый хеш означает побайтно одинаковое содержимое.
        ///
        /// Не используется вместо TrackId:
        /// каждая физическая копия остаётся самостоятельной записью.
        ///
        /// null означает, что хеш ещё не вычислен
        /// или файл не удалось проверить.
        /// </summary>
        public string? ContentHashSha256 { get; init; }

        /// <summary>
        /// Показывает, доступен ли физический файл по сохранённому пути.
        ///
        /// При исчезновении файла запись не удаляется из библиотеки.
        /// </summary>
        public bool IsAvailable { get; init; } = true;


        // ------------------------------------------------------------
        // ОСНОВНЫЕ МЕТАДАННЫЕ
        // ------------------------------------------------------------

        /// <summary>
        /// Название композиции.
        ///
        /// При отсутствии названия в тегах сканер сможет
        /// использовать название, извлечённое из имени файла.
        /// </summary>
        public string Title { get; init; } = string.Empty;

        /// <summary>
        /// Исполнители композиции, прочитанные из тегов.
        ///
        /// Поддерживается несколько исполнителей у одного трека.
        /// Связи с постоянными ArtistId будут храниться отдельно.
        /// </summary>
        public IReadOnlyList<string> ArtistNames { get; init; }
            = Array.Empty<string>();

        /// <summary>
        /// Название альбома из музыкальных тегов.
        ///
        /// Не является постоянным AlbumId:
        /// связь с альбомами будет храниться отдельно
        /// через таблицу AlbumTracks.
        /// </summary>
        public string? AlbumTitle { get; init; }

        /// <summary>
        /// Исполнители альбома из музыкальных тегов.
        /// </summary>
        public IReadOnlyList<string> AlbumArtistNames { get; init; }
            = Array.Empty<string>();

        /// <summary>
        /// Год выпуска.
        /// </summary>
        public uint? Year { get; init; }

        /// <summary>
        /// Музыкальные жанры.
        /// </summary>
        public IReadOnlyList<string> GenreNames { get; init; }
            = Array.Empty<string>();

        /// <summary>
        /// Композиторы.
        /// </summary>
        public IReadOnlyList<string> ComposerNames { get; init; }
            = Array.Empty<string>();

        /// <summary>
        /// Дополнительный комментарий из тегов.
        /// </summary>
        public string? Comment { get; init; }


        // ------------------------------------------------------------
        // НОМЕРА И ПОРЯДОК КОМПОЗИЦИИ В ТЕГАХ
        // ------------------------------------------------------------

        /// <summary>
        /// Номер композиции из музыкальных тегов.
        ///
        /// Не заменяет FileOrderNumber.
        /// </summary>
        public uint? TagTrackNumber { get; init; }

        /// <summary>
        /// Общее количество композиций на диске согласно тегам.
        /// </summary>
        public uint? TagTrackCount { get; init; }

        /// <summary>
        /// Номер диска из музыкальных тегов.
        /// </summary>
        public uint? DiscNumber { get; init; }

        /// <summary>
        /// Общее количество дисков согласно тегам.
        /// </summary>
        public uint? DiscCount { get; init; }


        // ------------------------------------------------------------
        // АУДИОХАРАКТЕРИСТИКИ
        // ------------------------------------------------------------

        /// <summary>
        /// Продолжительность композиции.
        /// </summary>
        public TimeSpan? Duration { get; init; }

        /// <summary>
        /// Битрейт в килобитах в секунду.
        /// </summary>
        public uint? BitrateKbps { get; init; }

        /// <summary>
        /// Частота дискретизации в герцах.
        /// </summary>
        public uint? SampleRateHz { get; init; }

        /// <summary>
        /// Количество аудиоканалов.
        /// </summary>
        public ushort? Channels { get; init; }


        // ------------------------------------------------------------
        // СЛУЖЕБНАЯ ИНФОРМАЦИЯ
        // ------------------------------------------------------------

        /// <summary>
        /// Дата первого добавления физического файла в библиотеку.
        /// </summary>
        public DateTimeOffset AddedUtc { get; init; }
            = DateTimeOffset.UtcNow;

        /// <summary>
        /// Дата последнего успешного сканирования метаданных.
        /// </summary>
        public DateTimeOffset? LastScannedUtc { get; init; }

        /// <summary>
        /// Последняя ошибка чтения файла или его метаданных.
        ///
        /// Ошибка одного файла не должна мешать обработке
        /// остальных композиций.
        /// </summary>
        public string? LastScanError { get; init; }
    }
}
