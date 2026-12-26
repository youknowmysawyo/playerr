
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
    public partial class MainWindow
    {
        // ------------------------------------------------------------
        // ПОЛУЧЕНИЕ ПЕРВОЙ ВИДИМОЙ СТРОКИ
        // ------------------------------------------------------------

        private int GetPreviousSequenceStartIndex(int itemCount)
        {
            if (itemCount <= 0)
                return 0;

            if (!_isVinylOpen && _hasClosedListFirstVisibleIndex)
            {
                _hasClosedListFirstVisibleIndex = false;

                return Math.Max(
                    0,
                    Math.Min(
                        _closedListFirstVisibleIndex,
                        itemCount - 1));
            }

            return GetFirstVisibleItemIndex(itemCount);
        }

        private int GetFirstVisibleItemIndex(int itemCount)
        {
            if (itemCount <= 0)
                return 0;

            TrackList.UpdateLayout();

            if (Content is not FrameworkElement root ||
                root.ActualWidth <= 0 ||
                root.ActualHeight <= 0)
            {
                return 0;
            }

            ArcTrackPanel? panel =
                FindVisualChild<ArcTrackPanel>(TrackList);

            if (panel == null ||
                !panel.TryGetRealizedItemRange(
                    itemCount,
                    out int firstRealizedIndex,
                    out int lastRealizedIndex))
            {
                return 0;
            }

            // Виртуализированная панель не создаёт контейнеры для остального
            // списка. Поэтому достаточно проверять только её реализованный
            // диапазон, а не перебирать все 2220+ записей.
            for (int i = firstRealizedIndex;
                 i <= lastRealizedIndex;
                 i++)
            {
                if (TrackList.Items[i] is not LibraryItem item)
                    continue;

                if (TrackList.ItemContainerGenerator
                    .ContainerFromIndex(i) is not FrameworkElement container)
                {
                    continue;
                }

                TextBlock? titleBlock =
                    FindTitleTextBlock(container, item.Title);

                if (titleBlock == null ||
                    !titleBlock.IsVisible ||
                    titleBlock.ActualWidth <= 0 ||
                    titleBlock.ActualHeight <= 0)
                {
                    continue;
                }

                if (IsTitleActuallyVisible(titleBlock, root))
                    return i;
            }

            return 0;
        }

        private bool TryGetVisibleItemRange(
            int itemCount,
            out int firstVisibleIndex,
            out int lastVisibleIndex)
        {
            firstVisibleIndex = -1;
            lastVisibleIndex = -1;

            if (itemCount <= 0 || Content is not FrameworkElement root)
                return false;

            TrackList.UpdateLayout();

            for (int i = 0; i < itemCount; i++)
            {
                if (TrackList.Items[i] is not LibraryItem item)
                    continue;

                if (TrackList.ItemContainerGenerator
                    .ContainerFromIndex(i) is not FrameworkElement container)
                {
                    continue;
                }

                TextBlock? titleBlock =
                    FindTitleTextBlock(container, item.Title);

                if (titleBlock == null ||
                    !titleBlock.IsVisible ||
                    titleBlock.ActualWidth <= 0 ||
                    titleBlock.ActualHeight <= 0 ||
                    !IsTitleActuallyVisible(titleBlock, root))
                {
                    continue;
                }

                if (firstVisibleIndex < 0)
                    firstVisibleIndex = i;

                lastVisibleIndex = i;
            }

            return firstVisibleIndex >= 0 &&
                   lastVisibleIndex >= firstVisibleIndex;
        }

        private static TextBlock? FindTitleTextBlock(
            DependencyObject parent,
            string title)
        {
            if (parent is TextBlock textBlock &&
                string.Equals(
                    textBlock.Text,
                    title,
                    StringComparison.Ordinal))
            {
                return textBlock;
            }

            int count = VisualTreeHelper.GetChildrenCount(parent);

            for (int i = 0; i < count; i++)
            {
                DependencyObject child =
                    VisualTreeHelper.GetChild(parent, i);

                TextBlock? result =
                    FindTitleTextBlock(child, title);

                if (result != null)
                    return result;
            }

            return null;
        }

        private static double GetEffectiveOpacity(
            DependencyObject element,
            DependencyObject stopAt)
        {
            double opacity = 1.0;
            DependencyObject? current = element;

            while (current != null)
            {
                if (current is UIElement uiElement)
                    opacity *= uiElement.Opacity;

                if (ReferenceEquals(current, stopAt))
                    break;

                current = VisualTreeHelper.GetParent(current);
            }

            return opacity;
        }

        private bool IsTitleActuallyVisible(
            TextBlock titleBlock,
            FrameworkElement root)
        {
            double effectiveOpacity =
                GetEffectiveOpacity(titleBlock, TrackList);

            if (effectiveOpacity < 0.08)
                return false;

            try
            {
                Rect viewport = new Rect(
                    0,
                    0,
                    root.ActualWidth,
                    root.ActualHeight);

                GeneralTransform titleToRoot =
                    titleBlock.TransformToAncestor(root);

                Rect titleBounds =
                    titleToRoot.TransformBounds(
                        new Rect(
                            new Point(0, 0),
                            titleBlock.RenderSize));

                Rect visibleBounds = titleBounds;
                visibleBounds.Intersect(viewport);

                if (visibleBounds.IsEmpty ||
                    visibleBounds.Width <= 1)
                {
                    return false;
                }

                double minimumVisibleHeight =
                    Math.Max(
                        8.0,
                        titleBlock.ActualHeight * 0.30);

                if (visibleBounds.Height < minimumVisibleHeight)
                    return false;

                if (VinylPanel.Clip is not EllipseGeometry ellipse)
                    return true;

                GeneralTransform titleToVinyl =
                    titleBlock.TransformToAncestor(VinylPanel);

                Rect titleBoundsOnVinyl =
                    titleToVinyl.TransformBounds(
                        new Rect(
                            new Point(0, 0),
                            titleBlock.RenderSize));

                GeneralTransform vinylToRoot =
                    VinylPanel.TransformToAncestor(root);

                int visibleSamples = 0;

                const int columns = 16;
                const int rows = 5;

                for (int row = 0; row < rows; row++)
                {
                    for (int column = 0; column < columns; column++)
                    {
                        double x =
                            titleBoundsOnVinyl.Left +
                            titleBoundsOnVinyl.Width *
                            (column + 0.5) / columns;

                        double y =
                            titleBoundsOnVinyl.Top +
                            titleBoundsOnVinyl.Height *
                            (row + 0.5) / rows;

                        Point pointOnVinyl = new Point(x, y);

                        if (!ellipse.FillContains(pointOnVinyl))
                            continue;

                        Point pointOnScreen =
                            vinylToRoot.Transform(pointOnVinyl);

                        if (viewport.Contains(pointOnScreen))
                            visibleSamples++;
                    }
                }

                return visibleSamples >= 2;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        // ------------------------------------------------------------
        // ФОРМИРОВАНИЕ СПИСКОВ
        // ------------------------------------------------------------

        private List<LibraryItem> GetDisplayedItems()
        {
            var result = new List<LibraryItem>();

            foreach (object item in TrackList.Items)
            {
                if (item is LibraryItem libraryItem)
                    result.Add(libraryItem);
            }

            return result;
        }

        private static LibraryItem CopyLibraryItem(
            LibraryItem source,
            bool isActive,
            double opacity)
        {
            var copy = new LibraryItem(
                source.Title,
                source.Subtitle,
                isActive,
                opacity,
                source.AlbumId,
                source.ArtistId,
                source.IsAlbumEntry,
                source.TrackId,
                source.ArtistIds,
                source.AlbumIds,
                source.AlbumTrackId);

            // Во время перехода сохраняем готовую миниатюру и её хеш.
            copy.ArtworkImage = source.ArtworkImage;
            copy.ArtworkContentHash = source.ArtworkContentHash;
            copy.ArtworkSourceTrackIds = source.ArtworkSourceTrackIds;
            copy.ArtistCredits = source.ArtistCredits;

            // При копировании переходного буфера сохраняем текущий X-сдвиг.
            // Это важно, когда плавное появление строки ещё не завершилось.
            copy.EntryTransform.X = source.EntryTransform.X;

            return copy;
        }

        private List<LibraryItem> CreateFinalSequence(
            IList<LibraryItem> activeItems,
            List<LibraryItem> previousSequence,
            int previousStartIndex,
            ArcTrackPanel panel,
            bool includeContinuation = true,
            bool preserveContinuationOpacity = false)
        {
            var result = new List<LibraryItem>();

            // Альбомы из активного списка не должны повторяться
            // в хвосте, который переносится из предыдущего списка.
            // Проверяем AlbumId, чтобы не скрывать разные издания
            // с одинаковым отображаемым названием.
            var usedAlbumIds = activeItems
                .Where(item =>
                    item.IsAlbumEntry &&
                    !string.IsNullOrWhiteSpace(item.AlbumId))
                .Select(item => item.AlbumId!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (LibraryItem item in activeItems)
            {
                result.Add(
                    CopyLibraryItem(
                        item,
                        true,
                        1.0));
            }

            if (!includeContinuation)
                return result;

            int requiredContinuationCount =
                GetRequiredContinuationCount(
                    activeItems.Count,
                    panel);

            int startIndex = Math.Max(
                0,
                Math.Min(
                    previousStartIndex,
                    previousSequence.Count));

            int addedContinuationCount = 0;

            for (int i = startIndex;
                 i < previousSequence.Count &&
                 addedContinuationCount < requiredContinuationCount;
                 i++)
            {
                LibraryItem item = previousSequence[i];

                // Старый альбом, который уже есть в целевом списке,
                // нельзя повторно добавлять как продолжение перехода.
                if (item.IsAlbumEntry &&
                    !string.IsNullOrWhiteSpace(item.AlbumId) &&
                    !usedAlbumIds.Add(item.AlbumId))
                {
                    continue;
                }

                result.Add(
                    CopyLibraryItem(
                        item,
                        false,
                        preserveContinuationOpacity
                            ? item.ItemOpacity
                            : ContinuationOpacity));

                addedContinuationCount++;
            }

            return result;
        }

        private int GetRequiredContinuationCount(
            int activeItemCount,
            ArcTrackPanel panel)
        {
            double spacing =
                (panel.EndY - panel.StartY) / 6.0;

            int overscrollRows =
                spacing > 0
                    ? (int)Math.Ceiling(MaxOverscroll / spacing)
                    : 1;

            return Math.Max(
                2,
                VisibleRows + overscrollRows + 1 - activeItemCount);
        }
    }
}
