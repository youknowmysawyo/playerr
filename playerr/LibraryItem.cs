
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace playerr
{
    public sealed record ArtistCredit(string Name, string? ArtistId);

    public class LibraryItem : Animatable
    {
        public static readonly DependencyProperty ItemOpacityProperty =
            DependencyProperty.Register(
                nameof(ItemOpacity),
                typeof(double),
                typeof(LibraryItem),
                new PropertyMetadata(1.0));

        public static readonly DependencyProperty ArtworkImageProperty =
            DependencyProperty.Register(
                nameof(ArtworkImage),
                typeof(BitmapSource),
                typeof(LibraryItem),
                new PropertyMetadata(null));

        public string Title { get; set; } = string.Empty;

        public string Subtitle { get; set; } = string.Empty;

        // Идентификаторы сохраняются из SQLite.
        public Guid? TrackId { get; set; }

        public Guid? AlbumTrackId { get; set; }

        // Старые одиночные свойства оставлены для совместимости
        // с существующей логикой интерфейса и поиска.
        public string? AlbumId { get; set; }

        public string? ArtistId { get; set; }

        // Полные наборы связей. Один трек может принадлежать
        // нескольким альбомам и иметь нескольких исполнителей.
        public IReadOnlyList<string> AlbumIds { get; set; }
            = Array.Empty<string>();

        public IReadOnlyList<string> ArtistIds { get; set; }
            = Array.Empty<string>();

        // Порядок и подпись сохраняют связь конкретного имени с ArtistId.
        // Для неразрешённых подписей ArtistId остаётся null.
        public IReadOnlyList<ArtistCredit> ArtistCredits { get; set; }
            = Array.Empty<ArtistCredit>();

        public bool IsAlbumEntry { get; set; } = false;

        public bool IsActive { get; set; } = true;

        public BitmapSource? ArtworkImage
        {
            get => (BitmapSource?)GetValue(ArtworkImageProperty);
            set => SetValue(ArtworkImageProperty, value);
        }

        public string? ArtworkContentHash { get; set; }

        // Композиции альбома, из файлов которых можно получить
        // встроенную обложку для строки альбомного списка.
        public IReadOnlyList<Guid> ArtworkSourceTrackIds { get; set; }
            = Array.Empty<Guid>();

        public TranslateTransform EntryTransform { get; } =
            new TranslateTransform();

        public double ItemOpacity
        {
            get => (double)GetValue(ItemOpacityProperty);
            set => SetValue(ItemOpacityProperty, value);
        }

        public Cursor ItemCursor =>
            IsActive ? Cursors.Hand : Cursors.Arrow;

        public LibraryItem()
        {
        }

        public LibraryItem(
            string title,
            string subtitle,
            bool isActive = true,
            double itemOpacity = 1.0,
            string? albumId = null,
            string? artistId = null,
            bool isAlbumEntry = false,
            Guid? trackId = null,
            IReadOnlyList<string>? artistIds = null,
            IReadOnlyList<string>? albumIds = null,
            Guid? albumTrackId = null)
        {
            Title = title;
            Subtitle = subtitle;
            IsActive = isActive;
            ItemOpacity = itemOpacity;

            AlbumId = albumId;
            ArtistId = artistId;
            IsAlbumEntry = isAlbumEntry;

            TrackId = trackId;
            AlbumTrackId = albumTrackId;

            ArtistIds = artistIds ??
                (string.IsNullOrWhiteSpace(artistId)
                    ? Array.Empty<string>()
                    : new[] { artistId });

            AlbumIds = albumIds ??
                (string.IsNullOrWhiteSpace(albumId)
                    ? Array.Empty<string>()
                    : new[] { albumId });
        }

        protected override Freezable CreateInstanceCore()
        {
            return new LibraryItem();
        }
    }
}
