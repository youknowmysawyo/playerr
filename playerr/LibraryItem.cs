
using playerr.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace playerr
{
    public class LibraryItem : Animatable
    {
        public static readonly DependencyProperty ItemOpacityProperty =
            DependencyProperty.Register(
                nameof(ItemOpacity),
                typeof(double),
                typeof(LibraryItem),
                new PropertyMetadata(1.0));

        public string Title { get; set; } = string.Empty;

        public string Subtitle { get; set; } = string.Empty;

        public string? AlbumId { get; set; }

        public string? ArtistId { get; set; }

        public bool IsAlbumEntry { get; set; } = false;

        public bool IsActive { get; set; } = true;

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
            bool isAlbumEntry = false)
        {
            Title = title;
            Subtitle = subtitle;
            IsActive = isActive;
            ItemOpacity = itemOpacity;
            AlbumId = albumId;
            ArtistId = artistId;
            IsAlbumEntry = isAlbumEntry;
        }

        protected override Freezable CreateInstanceCore()
        {
            return new LibraryItem();
        }
    }
}
