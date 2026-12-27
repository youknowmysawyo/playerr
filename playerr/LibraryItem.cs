using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using playerr.Library;

namespace playerr
{
    /// <summary>
    /// WPF-адаптер элемента библиотеки.
    /// Музыкальные данные хранятся в LibraryItemData (Core),
    /// а здесь остаются только WPF-визуальные свойства и совместимость
    /// с существующим ItemsControl и Freezable-анимациями.
    /// </summary>
    public class LibraryItem : Animatable, INotifyPropertyChanged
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

        private readonly LibraryItemData _data;

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>
        /// Платформенно-независимая модель этого элемента.
        /// WinUI сможет использовать LibraryItemData напрямую,
        /// не создавая WPF-адаптер.
        /// </summary>
        public LibraryItemData Data => _data;

        public string Title
        {
            get => _data.Title;
            set => _data.Title = value;
        }

        public string Subtitle
        {
            get => _data.Subtitle;
            set => _data.Subtitle = value;
        }

        public Guid? TrackId
        {
            get => _data.TrackId;
            set => _data.TrackId = value;
        }

        public Guid? AlbumTrackId
        {
            get => _data.AlbumTrackId;
            set => _data.AlbumTrackId = value;
        }

        public string? AlbumId
        {
            get => _data.AlbumId;
            set => _data.AlbumId = value;
        }

        public string? ArtistId
        {
            get => _data.ArtistId;
            set => _data.ArtistId = value;
        }

        public IReadOnlyList<string> AlbumIds
        {
            get => _data.AlbumIds;
            set => _data.AlbumIds = value;
        }

        public IReadOnlyList<string> ArtistIds
        {
            get => _data.ArtistIds;
            set => _data.ArtistIds = value;
        }

        public IReadOnlyList<ArtistCredit> ArtistCredits
        {
            get => _data.ArtistCredits;
            set => _data.ArtistCredits = value;
        }

        public bool IsAlbumEntry
        {
            get => _data.IsAlbumEntry;
            set => _data.IsAlbumEntry = value;
        }

        public bool IsActive
        {
            get => _data.IsActive;
            set => _data.IsActive = value;
        }

        public BitmapSource? ArtworkImage
        {
            get => (BitmapSource?)GetValue(ArtworkImageProperty);
            set => SetValue(ArtworkImageProperty, value);
        }

        public string? ArtworkContentHash
        {
            get => _data.ArtworkContentHash;
            set => _data.ArtworkContentHash = value;
        }

        public IReadOnlyList<Guid> ArtworkSourceTrackIds
        {
            get => _data.ArtworkSourceTrackIds;
            set => _data.ArtworkSourceTrackIds = value;
        }

        // Эти свойства принадлежат только WPF-представлению.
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
            : this(new LibraryItemData())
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
            : this(new LibraryItemData(
                title,
                subtitle,
                isActive,
                albumId,
                artistId,
                isAlbumEntry,
                trackId,
                artistIds,
                albumIds,
                albumTrackId))
        {
            ItemOpacity = itemOpacity;
        }

        public LibraryItem(LibraryItemData data)
        {
            _data = data ?? throw new ArgumentNullException(nameof(data));
            _data.PropertyChanged += Data_PropertyChanged;
        }

        private void Data_PropertyChanged(
            object? sender,
            PropertyChangedEventArgs e)
        {
            PropertyChanged?.Invoke(this, e);

            if (e.PropertyName == nameof(LibraryItemData.IsActive))
            {
                PropertyChanged?.Invoke(
                    this,
                    new PropertyChangedEventArgs(nameof(ItemCursor)));
            }
        }

        protected override Freezable CreateInstanceCore()
        {
            return new LibraryItem();
        }
    }
}
