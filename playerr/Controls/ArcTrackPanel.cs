
using System;
using System.Collections.Specialized;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace playerr.Controls
{
    public class ArcTrackPanel : VirtualizingPanel
    {
        private const double ItemWidth = 470.0;
        private const double ItemHeight = 96.0;
        private const double ThumbnailRadius = 38.0;
        private const double TrackPathRadiusAddition = 14.0;

        private const double FadeStart = 350.0;
        private const double FadeEnd = 500.0;

        private const double CacheRows = 1.0;
        private const double DiscRadius = 750.0;

        private const double TitleEdgeClearance = 20.0;
        private const double TitleFadeWidth = 40.0;
        private const double OriginalTextColumnWidth = 350.0;

        private const double TitleWidthTolerance = 1.5;

        private int _realizedFirstIndex = -1;
        private int _realizedLastIndex = -1;

        private bool _titleLayoutRetryQueued;

        private readonly ConditionalWeakTable<TextBlock, TitleWidthCache>
            _titleWidthCache = new();


        private readonly struct TitleOpacityMaskKey : IEquatable<TitleOpacityMaskKey>
        {
            public TitleOpacityMaskKey(
                double width,
                double height,
                double dpiScaleX,
                double dpiScaleY,
                double centerX,
                double centerY,
                Point origin,
                Point unitX,
                Point unitY)
            {
                Width = width;
                Height = height;
                DpiScaleX = dpiScaleX;
                DpiScaleY = dpiScaleY;
                CenterX = centerX;
                CenterY = centerY;
                Origin = origin;
                UnitX = unitX;
                UnitY = unitY;
            }

            private double Width { get; }
            private double Height { get; }
            private double DpiScaleX { get; }
            private double DpiScaleY { get; }
            private double CenterX { get; }
            private double CenterY { get; }
            private Point Origin { get; }
            private Point UnitX { get; }
            private Point UnitY { get; }

            public bool Equals(TitleOpacityMaskKey other)
            {
                return Width.Equals(other.Width) &&
                       Height.Equals(other.Height) &&
                       DpiScaleX.Equals(other.DpiScaleX) &&
                       DpiScaleY.Equals(other.DpiScaleY) &&
                       CenterX.Equals(other.CenterX) &&
                       CenterY.Equals(other.CenterY) &&
                       Origin.Equals(other.Origin) &&
                       UnitX.Equals(other.UnitX) &&
                       UnitY.Equals(other.UnitY);
            }

            public override bool Equals(object? obj) =>
                obj is TitleOpacityMaskKey other && Equals(other);

            public override int GetHashCode() =>
                HashCode.Combine(
                    HashCode.Combine(
                        Width,
                        Height,
                        DpiScaleX,
                        DpiScaleY,
                        CenterX,
                        CenterY,
                        Origin,
                        UnitX),
                    UnitY);
        }


        private sealed class TitleWidthCache
        {
            public bool IsInitialized { get; set; }
            public string Text { get; set; } = string.Empty;
            public double FontSize { get; set; }
            public FontFamily? FontFamily { get; set; }
            public FontWeight FontWeight { get; set; }
            public FontStyle FontStyle { get; set; }
            public FontStretch FontStretch { get; set; }
            public FlowDirection FlowDirection { get; set; }
            public double PixelsPerDip { get; set; }
            public double Width { get; set; }

            public bool HasOpacityMaskCache { get; set; }
            public TitleOpacityMaskKey OpacityMaskKey { get; set; }
            public Brush? OpacityMask { get; set; }

            public int RetryCount { get; set; }
        }


        public static readonly DependencyProperty CenterXProperty =
            DependencyProperty.Register(
                nameof(CenterX),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    750.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty CenterYProperty =
            DependencyProperty.Register(
                nameof(CenterY),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    750.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange,
                    OnRealizationGeometryChanged));

        public static readonly DependencyProperty RadiusProperty =
            DependencyProperty.Register(
                nameof(Radius),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    310.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty StartYProperty =
            DependencyProperty.Register(
                nameof(StartY),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    402.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange,
                    OnRealizationGeometryChanged));

        public static readonly DependencyProperty EndYProperty =
            DependencyProperty.Register(
                nameof(EndY),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    1002.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange,
                    OnRealizationGeometryChanged));

        public static readonly DependencyProperty VerticalOffsetProperty =
            DependencyProperty.Register(
                nameof(VerticalOffset),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    0.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange,
                    OnVerticalOffsetChanged));


        public double CenterX
        {
            get => (double)GetValue(CenterXProperty);
            set => SetValue(CenterXProperty, value);
        }

        public double CenterY
        {
            get => (double)GetValue(CenterYProperty);
            set => SetValue(CenterYProperty, value);
        }

        public double Radius
        {
            get => (double)GetValue(RadiusProperty);
            set => SetValue(RadiusProperty, value);
        }

        public double TrackPathRadius =>
            Radius + ThumbnailRadius + TrackPathRadiusAddition;

        public double StartY
        {
            get => (double)GetValue(StartYProperty);
            set => SetValue(StartYProperty, value);
        }

        public double EndY
        {
            get => (double)GetValue(EndYProperty);
            set => SetValue(EndYProperty, value);
        }

        public double VerticalOffset
        {
            get => (double)GetValue(VerticalOffsetProperty);
            set => SetValue(VerticalOffsetProperty, value);
        }


        private static void OnRealizationGeometryChanged(
            DependencyObject d,
            DependencyPropertyChangedEventArgs e)
        {
            if (d is ArcTrackPanel panel)
                panel.InvalidateMeasure();
        }


        private static void OnVerticalOffsetChanged(
            DependencyObject d,
            DependencyPropertyChangedEventArgs e)
        {
            if (d is ArcTrackPanel panel)
                panel.InvalidateMeasureIfRangeChanged();
        }


        private void InvalidateMeasureIfRangeChanged()
        {
            ItemsControl? owner = ItemsControl.GetItemsOwner(this);

            if (owner == null)
                return;

            GetRealizedRange(
                owner.Items.Count,
                out int firstIndex,
                out int lastIndex);

            if (firstIndex < 0 || lastIndex < firstIndex)
            {
                if (InternalChildren.Count > 0)
                    InvalidateMeasure();

                return;
            }

            if (_realizedFirstIndex < 0 ||
                _realizedLastIndex < 0 ||
                firstIndex < _realizedFirstIndex ||
                lastIndex > _realizedLastIndex)
            {
                InvalidateMeasure();
            }
        }


        private void GetRealizedRange(
            int itemCount,
            out int firstIndex,
            out int lastIndex)
        {
            firstIndex = -1;
            lastIndex = -1;

            if (itemCount <= 0)
                return;

            double spacing = (EndY - StartY) / 6.0;

            if (!double.IsFinite(spacing) || spacing <= 0)
            {
                firstIndex = 0;
                lastIndex = itemCount - 1;
                return;
            }

            double baseDistance =
                StartY +
                ItemHeight / 2.0 -
                CenterY -
                VerticalOffset;

            if (!double.IsFinite(baseDistance))
            {
                firstIndex = 0;
                lastIndex = itemCount - 1;
                return;
            }

            double realizationDistance =
                FadeEnd + spacing * CacheRows;

            double firstCandidate =
                Math.Ceiling(
                    (-realizationDistance - baseDistance) / spacing);

            double lastCandidate =
                Math.Floor(
                    (realizationDistance - baseDistance) / spacing);

            if (lastCandidate < 0 ||
                firstCandidate > itemCount - 1)
            {
                return;
            }

            firstIndex = firstCandidate <= 0
                ? 0
                : (int)firstCandidate;

            lastIndex = lastCandidate >= itemCount - 1
                ? itemCount - 1
                : (int)lastCandidate;

            if (firstIndex > lastIndex)
            {
                firstIndex = -1;
                lastIndex = -1;
            }
        }


        public double CenterItemIndex
        {
            get
            {
                double spacing = (EndY - StartY) / 6.0;
                if (!double.IsFinite(spacing) || spacing <= 0)
                    return 0;

                return (
                    CenterY -
                    StartY -
                    ItemHeight / 2.0 +
                    VerticalOffset) / spacing;
            }
        }


        public bool TryGetRealizedItemRange(
            int itemCount,
            out int firstIndex,
            out int lastIndex)
        {
            GetRealizedRange(
                itemCount,
                out firstIndex,
                out lastIndex);

            return firstIndex >= 0 &&
                   lastIndex >= firstIndex;
        }


        public bool TryGetArtworkPreloadRange(
            int itemCount,
            int additionalRows,
            out int firstIndex,
            out int lastIndex)
        {
            GetRealizedRange(
                itemCount,
                out firstIndex,
                out lastIndex);

            if (firstIndex < 0 ||
                lastIndex < firstIndex)
            {
                return false;
            }

            int buffer = Math.Max(0, additionalRows);
            firstIndex = Math.Max(0, firstIndex - buffer);
            lastIndex = Math.Min(
                itemCount - 1,
                lastIndex + buffer);

            return firstIndex <= lastIndex;
        }


        protected override Size MeasureOverride(Size availableSize)
        {
            long diagnosticStart = VinylMotionDiagnostics.StartOperation();
            long scrollDiagnosticStart = playerr.ScrollStartupDiagnostics.StartOperation();

            try
            {
                return MeasureOverrideCore(availableSize);
            }
            finally
            {
                playerr.ScrollStartupDiagnostics.RecordPanelMeasure(scrollDiagnosticStart);
                if (diagnosticStart != 0)
                {
                    int itemCount = 0;

                    try
                    {
                        itemCount =
                            ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;
                    }
                    catch
                    {
                        // Диагностика не должна влиять на измерение панели.
                    }

                    VinylMotionDiagnostics.RecordPanelMeasure(
                        diagnosticStart,
                        itemCount,
                        InternalChildren.Count);
                }
            }
        }


        private Size MeasureOverrideCore(Size availableSize)
        {
            ItemsControl? owner = ItemsControl.GetItemsOwner(this);
            IItemContainerGenerator? generator = ItemContainerGenerator;

            if (owner == null || generator == null)
            {
                if (InternalChildren.Count > 0)
                    RemoveInternalChildRange(0, InternalChildren.Count);

                ResetRealizedRange();

                return CreatePanelSize(availableSize);
            }

            int itemCount = owner.Items.Count;

            GetRealizedRange(
                itemCount,
                out int firstIndex,
                out int lastIndex);

            RemoveChildrenOutsideRange(
                generator,
                firstIndex,
                lastIndex);

            if (firstIndex >= 0 && lastIndex >= firstIndex)
            {
                Size childSize = new Size(
                    ItemWidth,
                    ItemHeight);

                GeneratorPosition startPosition =
                    generator.GeneratorPositionFromIndex(firstIndex);

                int childIndex =
                    startPosition.Offset == 0
                        ? startPosition.Index
                        : startPosition.Index + 1;

                using (generator.StartAt(
                    startPosition,
                    GeneratorDirection.Forward,
                    true))
                {
                    for (int itemIndex = firstIndex;
                         itemIndex <= lastIndex;
                         itemIndex++)
                    {
                        bool newlyRealized;

                        UIElement? child =
                            generator.GenerateNext(
                                out newlyRealized) as UIElement;

                        if (child == null)
                            break;

                        EnsureChildAtIndex(
                            generator,
                            child,
                            ref childIndex,
                            newlyRealized);

                        child.Measure(childSize);

                        // ПОДГОТОВКА ДО ПЕРВОГО ОТОБРАЖЕНИЯ:
                        // сначала задаём TextBlock полную ширину,
                        // затем повторно измеряем элемент.
                        // Поэтому первый ArrangeOverride уже получает
                        // готовую разметку названия.
                        if (PrepareTitleTextBlocks(child))
                            child.Measure(childSize);

                        childIndex++;
                    }
                }
            }

            UpdateRealizedRange(generator);

            return CreatePanelSize(availableSize);
        }


        private void EnsureChildAtIndex(
            IItemContainerGenerator generator,
            UIElement child,
            ref int childIndex,
            bool newlyRealized)
        {
            int existingIndex =
                InternalChildren.IndexOf(child);

            if (existingIndex == childIndex)
            {
                if (newlyRealized)
                    generator.PrepareItemContainer(child);

                return;
            }

            if (existingIndex >= 0)
            {
                RemoveInternalChildRange(existingIndex, 1);

                if (existingIndex < childIndex)
                    childIndex--;
            }

            int insertionIndex = Math.Max(
                0,
                Math.Min(childIndex, InternalChildren.Count));

            if (insertionIndex >= InternalChildren.Count)
                AddInternalChild(child);
            else
                InsertInternalChild(insertionIndex, child);

            generator.PrepareItemContainer(child);
        }


        private void RemoveChildrenOutsideRange(
            IItemContainerGenerator generator,
            int firstIndex,
            int lastIndex)
        {
            IRecyclingItemContainerGenerator? recyclingGenerator =
                generator as IRecyclingItemContainerGenerator;

            for (int childIndex = InternalChildren.Count - 1;
                 childIndex >= 0;
                 childIndex--)
            {
                var position =
                    new GeneratorPosition(childIndex, 0);

                int itemIndex =
                    generator.IndexFromGeneratorPosition(position);

                if (itemIndex >= firstIndex &&
                    itemIndex <= lastIndex)
                {
                    continue;
                }

                if (itemIndex < 0)
                {
                    RemoveInternalChildRange(childIndex, 1);
                    continue;
                }

                if (recyclingGenerator != null)
                {
                    recyclingGenerator.Recycle(position, 1);
                    RemoveInternalChildRange(childIndex, 1);
                }
                else
                {
                    RemoveInternalChildRange(childIndex, 1);
                    generator.Remove(position, 1);
                }
            }
        }


        private void UpdateRealizedRange(
            IItemContainerGenerator generator)
        {
            int count = InternalChildren.Count;

            if (count == 0)
            {
                ResetRealizedRange();
                return;
            }

            _realizedFirstIndex =
                generator.IndexFromGeneratorPosition(
                    new GeneratorPosition(0, 0));

            _realizedLastIndex =
                generator.IndexFromGeneratorPosition(
                    new GeneratorPosition(count - 1, 0));

            if (_realizedFirstIndex < 0 ||
                _realizedLastIndex < _realizedFirstIndex)
            {
                ResetRealizedRange();
            }
        }


        private void ResetRealizedRange()
        {
            _realizedFirstIndex = -1;
            _realizedLastIndex = -1;
        }


        private static Size CreatePanelSize(Size availableSize)
        {
            return new Size(
                double.IsInfinity(availableSize.Width)
                    ? 1500
                    : availableSize.Width,

                double.IsInfinity(availableSize.Height)
                    ? 1500
                    : availableSize.Height);
        }


        private const double OuterSpacingEndRatio = 0.70;
        private const double OuterSpacingTransitionRows = 3.0;


        private static double CompressOuterVerticalDistance(
            double distance,
            double spacing)
        {
            if (!double.IsFinite(distance) ||
                !double.IsFinite(spacing) ||
                spacing <= 0)
            {
                return distance;
            }

            double absoluteDistance = Math.Abs(distance);

            // Центральные строки 3-4-5 сохраняют исходное положение.
            if (absoluteDistance <= spacing)
                return distance;

            double rowDistance = absoluteDistance / spacing;

            // По мере удаления от центра шаг плавно уменьшается:
            // 100%, 95%, 85%, 75%, затем стабилизируется на 70%.
            double transitionProgress = Math.Min(
                rowDistance - 1.0,
                OuterSpacingTransitionRows);

            double ratioDrop =
                (1.0 - OuterSpacingEndRatio) /
                OuterSpacingTransitionRows;

            double compressedRowDistance =
                1.0 +
                transitionProgress -
                0.5 * ratioDrop *
                transitionProgress *
                transitionProgress;

            double transitionEndRow =
                1.0 + OuterSpacingTransitionRows;

            if (rowDistance > transitionEndRow)
            {
                compressedRowDistance +=
                    OuterSpacingEndRatio *
                    (rowDistance - transitionEndRow);
            }

            double compressedDistance =
                compressedRowDistance * spacing;

            return distance < 0
                ? -compressedDistance
                : compressedDistance;
        }


        private static double CalculateHorizontalDistance(
            double absoluteDistance,
            double pathRadius)
        {
            const double joinDistance = 280.0;
            const double continuationRadius = 1500.0;

            if (absoluteDistance <= joinDistance)
            {
                return Math.Sqrt(
                    Math.Max(
                        0,
                        pathRadius * pathRadius -
                        absoluteDistance * absoluteDistance));
            }

            double joinX = Math.Sqrt(
                Math.Max(
                    0,
                    pathRadius * pathRadius -
                    joinDistance * joinDistance));

            double continuationCenterX =
                joinX -
                continuationRadius * joinX / pathRadius;

            double continuationCenterY =
                joinDistance -
                continuationRadius * joinDistance / pathRadius;

            double distanceFromContinuationCenter =
                absoluteDistance - continuationCenterY;

            double remainingRadiusSquared =
                continuationRadius * continuationRadius -
                distanceFromContinuationCenter *
                distanceFromContinuationCenter;

            if (remainingRadiusSquared <= 0)
                return continuationCenterX;

            return continuationCenterX +
                Math.Sqrt(remainingRadiusSquared);
        }


        protected override Size ArrangeOverride(Size finalSize)
        {
            long diagnosticStart = VinylMotionDiagnostics.StartOperation();
            long scrollDiagnosticStart = playerr.ScrollStartupDiagnostics.StartOperation();

            try
            {
                return ArrangeOverrideCore(finalSize);
            }
            finally
            {
                playerr.ScrollStartupDiagnostics.RecordPanelArrange(scrollDiagnosticStart);
                if (diagnosticStart != 0)
                {
                    int itemCount = 0;

                    try
                    {
                        itemCount =
                            ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;
                    }
                    catch
                    {
                        // Диагностика не должна влиять на расположение панели.
                    }

                    VinylMotionDiagnostics.RecordPanelArrange(
                        diagnosticStart,
                        itemCount,
                        InternalChildren.Count);
                }
            }
        }


        private Size ArrangeOverrideCore(Size finalSize)
        {
            int count = InternalChildren.Count;

            if (count == 0)
                return finalSize;

            IItemContainerGenerator? generator = ItemContainerGenerator;

            if (generator == null)
                return finalSize;

            double spacing = (EndY - StartY) / 6.0;
            double pathRadius = TrackPathRadius;

            for (int i = 0; i < count; i++)
            {
                UIElement child = InternalChildren[i];

                int itemIndex =
                    generator.IndexFromGeneratorPosition(
                        new GeneratorPosition(i, 0));

                if (itemIndex < 0)
                {
                    child.Opacity = 0;
                    child.Arrange(new Rect(0, 0, 0, 0));
                    continue;
                }

                double rowCenterY =
                    StartY +
                    itemIndex * spacing -
                    VerticalOffset +
                    ItemHeight / 2.0;

                double distanceY =
                    rowCenterY - CenterY;

                double absoluteDistance =
                    Math.Abs(distanceY);

                double horizontalDistance =
                    CalculateHorizontalDistance(
                        absoluteDistance,
                        pathRadius);

                double x =
                    CenterX +
                    horizontalDistance -
                    ThumbnailRadius -
                    42.0;

                // Горизонтальная координата выше остаётся исходной.
                // Сжимаем только вертикальное расстояние от центра пластинки.
                double visualDistanceY =
                    CompressOuterVerticalDistance(
                        distanceY,
                        spacing);

                double y =
                    CenterY +
                    visualDistanceY -
                    ItemHeight / 2.0;

                double opacity = 1.0;

                if (absoluteDistance > FadeStart)
                {
                    double progress =
                        (absoluteDistance - FadeStart) /
                        (FadeEnd - FadeStart);

                    progress = Math.Max(
                        0,
                        Math.Min(1, progress));

                    double smoothProgress =
                        progress * progress *
                        (3.0 - 2.0 * progress);

                    opacity = 1.0 - smoothProgress;
                }

                if (absoluteDistance >= FadeEnd)
                    opacity = 0;

                double edgeProgress =
                    (absoluteDistance - 220.0) / 80.0;

                edgeProgress =
                    Math.Max(0, Math.Min(1, edgeProgress));

                double edgeSmooth =
                    edgeProgress * edgeProgress *
                    (3.0 - 2.0 * edgeProgress);

                double edgeOpacity =
                    1.0 - 0.16 * edgeSmooth;

                opacity *= edgeOpacity;

                child.Opacity = opacity;

                child.Arrange(
                    new Rect(
                        x,
                        y,
                        ItemWidth,
                        ItemHeight));

                UpdateTitleTextBlocks(child);
            }

            return finalSize;
        }


        // ------------------------------------------------------------
        // ПОДГОТОВКА НАЗВАНИЙ ДО ПЕРВОГО ОТОБРАЖЕНИЯ
        // ------------------------------------------------------------

        private bool PrepareTitleTextBlocks(
            DependencyObject root)
        {
            bool layoutChanged = false;

            if (root is TextBlock textBlock &&
                IsTrackTitleTextBlock(textBlock))
            {
                TitleWidthCache cache =
                    _titleWidthCache.GetValue(
                        textBlock,
                        static _ => new TitleWidthCache());

                if (PrepareTrackTitleLayout(
                    textBlock,
                    cache))
                {
                    layoutChanged = true;
                }
            }

            int childCount =
                VisualTreeHelper.GetChildrenCount(root);

            for (int i = 0; i < childCount; i++)
            {
                if (PrepareTitleTextBlocks(
                    VisualTreeHelper.GetChild(root, i)))
                {
                    layoutChanged = true;
                }
            }

            return layoutChanged;
        }


        // ------------------------------------------------------------
        // ОБНОВЛЕНИЕ МАСКИ ПОСЛЕ ARRANGE
        // ------------------------------------------------------------

        private void UpdateTitleTextBlocks(
            DependencyObject root)
        {
            if (root is TextBlock textBlock &&
                IsTrackTitleTextBlock(textBlock))
            {
                UpdateTrackTitle(textBlock);
            }

            int childCount =
                VisualTreeHelper.GetChildrenCount(root);

            for (int i = 0; i < childCount; i++)
            {
                UpdateTitleTextBlocks(
                    VisualTreeHelper.GetChild(root, i));
            }
        }


        private static bool IsTrackTitleTextBlock(
            TextBlock textBlock)
        {
            BindingExpression? binding =
                BindingOperations.GetBindingExpression(
                    textBlock,
                    TextBlock.TextProperty);

            string? bindingPath =
                binding?.ParentBinding.Path?.Path;

            return string.Equals(
                bindingPath,
                "Title",
                StringComparison.Ordinal);
        }


        // ------------------------------------------------------------
        // ВЫРАВНИВАНИЕ НАЗВАНИЯ И ИСПОЛНИТЕЛЯ
        // ------------------------------------------------------------

        private static StackPanel? FindTextStack(
            TextBlock title)
        {
            DependencyObject? current =
                VisualTreeHelper.GetParent(title);

            while (current != null)
            {
                if (current is StackPanel stack)
                    return stack;

                current =
                    VisualTreeHelper.GetParent(current);
            }

            return null;
        }


        private static bool PreserveTitleAndArtistAlignment(
            TextBlock title)
        {
            bool changed = false;

            StackPanel? textStack =
                FindTextStack(title);

            if (textStack == null)
                return false;

            if (!double.IsFinite(textStack.Width) ||
                Math.Abs(
                    textStack.Width - OriginalTextColumnWidth) > 0.1)
            {
                textStack.SetCurrentValue(
                    FrameworkElement.WidthProperty,
                    OriginalTextColumnWidth);

                changed = true;
            }

            if (textStack.HorizontalAlignment != HorizontalAlignment.Left)
            {
                textStack.SetCurrentValue(
                    FrameworkElement.HorizontalAlignmentProperty,
                    HorizontalAlignment.Left);

                changed = true;
            }

            if (textStack.ClipToBounds)
            {
                textStack.ClipToBounds = false;
                changed = true;
            }

            foreach (UIElement child in textStack.Children)
            {
                if (child is TextBlock line)
                {
                    if (line.HorizontalAlignment != HorizontalAlignment.Left)
                    {
                        line.SetCurrentValue(
                            FrameworkElement.HorizontalAlignmentProperty,
                            HorizontalAlignment.Left);

                        changed = true;
                    }
                }

                if (child is Canvas canvas)
                {
                    if (canvas.ClipToBounds)
                    {
                        canvas.ClipToBounds = false;
                        changed = true;
                    }

                    if (canvas.HorizontalAlignment != HorizontalAlignment.Left)
                    {
                        canvas.SetCurrentValue(
                            FrameworkElement.HorizontalAlignmentProperty,
                            HorizontalAlignment.Left);

                        changed = true;
                    }
                }
            }

            return changed;
        }


        // ------------------------------------------------------------
        // ИЗМЕРЕНИЕ ПОЛНОЙ ШИРИНЫ НАЗВАНИЯ
        // ------------------------------------------------------------

        private bool PrepareTrackTitleLayout(
            TextBlock title,
            TitleWidthCache cache)
        {
            bool layoutChanged =
                PreserveTitleAndArtistAlignment(title);

            if (title.TextTrimming != TextTrimming.None)
            {
                title.SetCurrentValue(
                    TextBlock.TextTrimmingProperty,
                    TextTrimming.None);

                layoutChanged = true;
            }

            if (title.TextWrapping != TextWrapping.NoWrap)
            {
                title.SetCurrentValue(
                    TextBlock.TextWrappingProperty,
                    TextWrapping.NoWrap);

                layoutChanged = true;
            }

            if (!double.IsPositiveInfinity(title.MaxWidth))
            {
                title.SetCurrentValue(
                    FrameworkElement.MaxWidthProperty,
                    double.PositiveInfinity);

                layoutChanged = true;
            }

            if (title.HorizontalAlignment != HorizontalAlignment.Left)
            {
                title.SetCurrentValue(
                    FrameworkElement.HorizontalAlignmentProperty,
                    HorizontalAlignment.Left);

                layoutChanged = true;
            }

            if (title.ClipToBounds)
            {
                title.ClipToBounds = false;
                layoutChanged = true;
            }


            double pixelsPerDip =
                VisualTreeHelper.GetDpi(title).PixelsPerDip;

            bool cacheChanged =
                !cache.IsInitialized ||
                !string.Equals(
                    cache.Text,
                    title.Text,
                    StringComparison.Ordinal) ||
                cache.FontSize != title.FontSize ||
                !Equals(cache.FontFamily, title.FontFamily) ||
                cache.FontWeight != title.FontWeight ||
                cache.FontStyle != title.FontStyle ||
                cache.FontStretch != title.FontStretch ||
                cache.FlowDirection != title.FlowDirection ||
                cache.PixelsPerDip != pixelsPerDip;

            if (cacheChanged)
            {
                cache.RetryCount = 0;

                cache.Text = title.Text ?? string.Empty;
                cache.FontSize = title.FontSize;
                cache.FontFamily = title.FontFamily;
                cache.FontWeight = title.FontWeight;
                cache.FontStyle = title.FontStyle;
                cache.FontStretch = title.FontStretch;
                cache.FlowDirection = title.FlowDirection;
                cache.PixelsPerDip = pixelsPerDip;

                cache.Width =
                    MeasureFullTitleWidth(
                        title,
                        pixelsPerDip);

                cache.IsInitialized = true;
            }


            if (!double.IsFinite(title.Width) ||
                Math.Abs(title.Width - cache.Width) > 0.1)
            {
                title.SetCurrentValue(
                    FrameworkElement.WidthProperty,
                    cache.Width);

                layoutChanged = true;
            }

            return layoutChanged;
        }


        private static double MeasureFullTitleWidth(
            TextBlock title,
            double pixelsPerDip)
        {
            string text =
                title.Text ?? string.Empty;

            if (text.Length == 0)
                return 1.0;

            var typeface =
                new Typeface(
                    title.FontFamily,
                    title.FontStyle,
                    title.FontWeight,
                    title.FontStretch);

            var formattedText =
                new FormattedText(
                    text,
                    CultureInfo.CurrentUICulture,
                    title.FlowDirection,
                    typeface,
                    title.FontSize,
                    title.Foreground ?? Brushes.White,
                    pixelsPerDip);

            return Math.Max(
                1.0,
                Math.Ceiling(
                    formattedText.WidthIncludingTrailingWhitespace + 1.0));
        }


        // ------------------------------------------------------------
        // ОБНОВЛЕНИЕ НАЗВАНИЯ И МАСКИ
        // ------------------------------------------------------------

        private void UpdateTrackTitle(
            TextBlock title)
        {
            TitleWidthCache cache =
                _titleWidthCache.GetValue(
                    title,
                    static _ => new TitleWidthCache());

            // Если после изменения данных разметка ещё не готова,
            // не снимаем существующую маску.
            if (PrepareTrackTitleLayout(title, cache))
            {
                QueueTitleLayoutRetry(cache);
                return;
            }

            double actualWidth =
                title.ActualWidth;

            if (!double.IsFinite(actualWidth) ||
                actualWidth <= 0 ||
                Math.Abs(actualWidth - cache.Width) >
                    TitleWidthTolerance)
            {
                // Раньше здесь маска сбрасывалась в null.
                // Из-за этого длинный текст успевал показаться целиком.
                // Теперь оставляем прежнее состояние до готовности разметки.
                QueueTitleLayoutRetry(cache);
                return;
            }


            if (!TryCreateTitleOpacityMaskKey(
                title,
                actualWidth,
                out TitleOpacityMaskKey maskKey))
            {
                QueueTitleLayoutRetry(cache);
                return;
            }

            if (cache.HasOpacityMaskCache &&
                cache.OpacityMaskKey.Equals(maskKey))
            {
                cache.RetryCount = 0;

                if (!ReferenceEquals(
                    title.OpacityMask,
                    cache.OpacityMask))
                {
                    title.SetCurrentValue(
                        UIElement.OpacityMaskProperty,
                        cache.OpacityMask);
                }

                VinylMotionDiagnostics.RecordTitleMaskCacheHit();
                return;
            }

            Brush? opacityMask =
                CreateTitleOpacityMask(
                    title,
                    actualWidth,
                    out bool maskIsReady);

            if (!maskIsReady)
            {
                // Временная невозможность вычислить координаты
                // не должна превращать текст в полностью видимый.
                QueueTitleLayoutRetry(cache);
                return;
            }

            cache.RetryCount = 0;
            cache.OpacityMaskKey = maskKey;
            cache.OpacityMask = opacityMask;
            cache.HasOpacityMaskCache = true;

            title.SetCurrentValue(
                UIElement.OpacityMaskProperty,
                opacityMask);
        }


        // ------------------------------------------------------------
        // ПОВТОР ПОСЛЕ НЕГОТОВНОЙ РАЗМЕТКИ
        // ------------------------------------------------------------

        private void QueueTitleLayoutRetry(
            TitleWidthCache cache)
        {
            // Ограничиваем число автоматических повторов,
            // чтобы не создавать бесконечный цикл разметки.
            if (cache.RetryCount >= 2)
                return;

            cache.RetryCount++;

            if (_titleLayoutRetryQueued)
                return;

            _titleLayoutRetryQueued = true;

            Dispatcher.BeginInvoke(
                DispatcherPriority.Render,
                new Action(() =>
                {
                    _titleLayoutRetryQueued = false;

                    InvalidateMeasure();
                    InvalidateArrange();
                }));
        }


        // ------------------------------------------------------------
        // КЕШ ГЕОМЕТРИИ МАСКИ
        // ------------------------------------------------------------

        private bool TryCreateTitleOpacityMaskKey(
            TextBlock title,
            double actualWidth,
            out TitleOpacityMaskKey key)
        {
            key = default;

            double height = title.ActualHeight;

            if (!double.IsFinite(actualWidth) ||
                !double.IsFinite(height) ||
                actualWidth <= 0 ||
                height <= 0)
            {
                return false;
            }

            GeneralTransform localToPanel;

            try
            {
                localToPanel = title.TransformToAncestor(this);
            }
            catch (InvalidOperationException)
            {
                return false;
            }

            Point origin = localToPanel.Transform(new Point(0, 0));
            Point unitX = localToPanel.Transform(new Point(1, 0));
            Point unitY = localToPanel.Transform(new Point(0, 1));

            if (!IsFinite(origin) ||
                !IsFinite(unitX) ||
                !IsFinite(unitY))
            {
                return false;
            }

            DpiScale dpi = VisualTreeHelper.GetDpi(title);

            key = new TitleOpacityMaskKey(
                actualWidth,
                height,
                dpi.DpiScaleX,
                dpi.DpiScaleY,
                CenterX,
                CenterY,
                origin,
                unitX,
                unitY);

            return true;
        }


        private static bool IsFinite(Point point) =>
            double.IsFinite(point.X) &&
            double.IsFinite(point.Y);


        // ------------------------------------------------------------
        // НЕПРЕРЫВНАЯ ПОПИКСЕЛЬНАЯ МАСКА ПРОЗРАЧНОСТИ
        // ------------------------------------------------------------

        private Brush? CreateTitleOpacityMask(
            TextBlock title,
            double actualWidth,
            out bool isReady)
        {
            long diagnosticStart = VinylMotionDiagnostics.StartOperation();
            long scrollDiagnosticStart = playerr.ScrollStartupDiagnostics.StartOperation();

            try
            {
                return CreateTitleOpacityMaskCore(
                    title,
                    actualWidth,
                    out isReady);
            }
            finally
            {
                playerr.ScrollStartupDiagnostics.RecordTitleMask(scrollDiagnosticStart);
                VinylMotionDiagnostics.RecordTitleMask(diagnosticStart);
            }
        }


        private Brush? CreateTitleOpacityMaskCore(
            TextBlock title,
            double actualWidth,
            out bool isReady)
        {
            isReady = false;

            double width =
                Math.Max(1.0, actualWidth);

            double height =
                title.ActualHeight;

            if (!double.IsFinite(width) ||
                !double.IsFinite(height) ||
                height <= 0)
            {
                return null;
            }

            GeneralTransform localToPanel;

            try
            {
                localToPanel =
                    title.TransformToAncestor(this);
            }
            catch (InvalidOperationException)
            {
                return null;
            }

            GeneralTransform? panelToLocal =
                localToPanel.Inverse;

            if (panelToLocal == null)
                return null;

            DpiScale dpi =
                VisualTreeHelper.GetDpi(title);

            double scaleX =
                Math.Max(1.0, dpi.DpiScaleX);

            double scaleY =
                Math.Max(1.0, dpi.DpiScaleY);

            int pixelWidth =
                Math.Max(
                    1,
                    (int)Math.Ceiling(width * scaleX));

            int pixelHeight =
                Math.Max(
                    1,
                    (int)Math.Ceiling(height * scaleY));

            double rowHeight =
                height / pixelHeight;

            double lastLocalX =
                (pixelWidth - 0.5) *
                width /
                pixelWidth;

            // Быстрая проверка: если правый край каждой строки остаётся
            // полностью непрозрачным, маска этому названию не нужна.
            bool maskIsRequired = false;

            for (int pixelY = 0;
                 pixelY < pixelHeight;
                 pixelY++)
            {
                double localY =
                    (pixelY + 0.5) * rowHeight;

                Point panelRowPoint =
                    localToPanel.Transform(
                        new Point(0, localY));

                double distanceY =
                    panelRowPoint.Y - CenterY;

                double remainingRadiusSquared =
                    DiscRadius * DiscRadius -
                    distanceY * distanceY;

                if (remainingRadiusSquared <= 0)
                {
                    maskIsRequired = true;
                    break;
                }

                double discRightEdge =
                    CenterX +
                    Math.Sqrt(remainingRadiusSquared);

                double fadeEndPanelX =
                    discRightEdge -
                    TitleEdgeClearance;

                double fadeStartPanelX =
                    fadeEndPanelX -
                    TitleFadeWidth;

                if (!panelToLocal.TryTransform(
                    new Point(
                        fadeStartPanelX,
                        panelRowPoint.Y),
                    out Point localFadeStart))
                {
                    return null;
                }

                if (!panelToLocal.TryTransform(
                    new Point(
                        fadeEndPanelX,
                        panelRowPoint.Y),
                    out Point localFadeEnd))
                {
                    return null;
                }

                double startX = localFadeStart.X;
                double endX = localFadeEnd.X;

                if (!double.IsFinite(startX) ||
                    !double.IsFinite(endX) ||
                    endX <= startX)
                {
                    return null;
                }

                if (lastLocalX <= startX)
                    continue;

                byte lastAlpha =
                    lastLocalX >= endX
                        ? (byte)0
                        : GetFadeAlpha(
                            (lastLocalX - startX) /
                            (endX - startX));

                if (lastAlpha < 255)
                {
                    maskIsRequired = true;
                    break;
                }
            }

            if (!maskIsRequired)
            {
                isReady = true;
                return null;
            }

            // Вместо выделения массива RGBA и создания новой WriteableBitmap
            // каждый кадр строим лёгкую векторную маску из горизонтальных
            // полос. Профиль alpha повторяет исходные четыре участка кривой.
            var drawingGroup = new DrawingGroup();

            // Фиксируем полную область маски, в том числе прозрачные строки.
            drawingGroup.Children.Add(
                new GeometryDrawing(
                    Brushes.Transparent,
                    null,
                    new RectangleGeometry(
                        new Rect(0, 0, width, height))));

            var gradientStops = new[]
            {
                new GradientStop(
                    Color.FromArgb(255, 255, 255, 255), 0.0),
                new GradientStop(
                    Color.FromArgb(215, 255, 255, 255), 0.25),
                new GradientStop(
                    Color.FromArgb(128, 255, 255, 255), 0.50),
                new GradientStop(
                    Color.FromArgb(40, 255, 255, 255), 0.75),
                new GradientStop(
                    Color.FromArgb(0, 255, 255, 255), 1.0)
            };

            for (int pixelY = 0;
                 pixelY < pixelHeight;
                 pixelY++)
            {
                double localY =
                    (pixelY + 0.5) * rowHeight;

                Point panelRowPoint =
                    localToPanel.Transform(
                        new Point(0, localY));

                double distanceY =
                    panelRowPoint.Y - CenterY;

                double remainingRadiusSquared =
                    DiscRadius * DiscRadius -
                    distanceY * distanceY;

                Rect rowRect =
                    new Rect(
                        0,
                        pixelY * rowHeight,
                        width,
                        rowHeight);

                if (remainingRadiusSquared <= 0)
                    continue;

                double discRightEdge =
                    CenterX +
                    Math.Sqrt(remainingRadiusSquared);

                double fadeEndPanelX =
                    discRightEdge -
                    TitleEdgeClearance;

                double fadeStartPanelX =
                    fadeEndPanelX -
                    TitleFadeWidth;

                if (!panelToLocal.TryTransform(
                    new Point(
                        fadeStartPanelX,
                        panelRowPoint.Y),
                    out Point localFadeStart))
                {
                    return null;
                }

                if (!panelToLocal.TryTransform(
                    new Point(
                        fadeEndPanelX,
                        panelRowPoint.Y),
                    out Point localFadeEnd))
                {
                    return null;
                }

                double startX = localFadeStart.X;
                double endX = localFadeEnd.X;

                if (!double.IsFinite(startX) ||
                    !double.IsFinite(endX) ||
                    endX <= startX)
                {
                    return null;
                }

                if (lastLocalX <= startX)
                {
                    drawingGroup.Children.Add(
                        new GeometryDrawing(
                            Brushes.White,
                            null,
                            new RectangleGeometry(rowRect)));

                    continue;
                }

                var rowGradient =
                    new LinearGradientBrush
                    {
                        MappingMode =
                            BrushMappingMode.RelativeToBoundingBox,
                        StartPoint =
                            new Point(startX / width, 0.5),
                        EndPoint =
                            new Point(endX / width, 0.5),
                        SpreadMethod =
                            GradientSpreadMethod.Pad
                    };

                foreach (GradientStop stop in gradientStops)
                {
                    rowGradient.GradientStops.Add(
                        new GradientStop(
                            stop.Color,
                            stop.Offset));
                }

                rowGradient.Freeze();

                drawingGroup.Children.Add(
                    new GeometryDrawing(
                        rowGradient,
                        null,
                        new RectangleGeometry(rowRect)));
            }

            drawingGroup.Freeze();

            var opacityMask =
                new DrawingBrush(drawingGroup)
                {
                    Stretch = Stretch.Fill,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top,
                    TileMode = TileMode.None,
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(0, 0, width, height),
                    ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
                    Viewport = new Rect(0, 0, 1, 1)
                };

            if (opacityMask.CanFreeze)
                opacityMask.Freeze();

            isReady = true;
            return opacityMask;
        }


        private static byte GetFadeAlpha(
            double progress)
        {
            progress =
                Math.Max(
                    0,
                    Math.Min(1, progress));

            double alpha;

            if (progress <= 0.25)
            {
                double localProgress =
                    progress / 0.25;

                alpha =
                    255.0 +
                    (215.0 - 255.0) * localProgress;
            }
            else if (progress <= 0.50)
            {
                double localProgress =
                    (progress - 0.25) / 0.25;

                alpha =
                    215.0 +
                    (128.0 - 215.0) * localProgress;
            }
            else if (progress <= 0.75)
            {
                double localProgress =
                    (progress - 0.50) / 0.25;

                alpha =
                    128.0 +
                    (40.0 - 128.0) * localProgress;
            }
            else
            {
                double localProgress =
                    (progress - 0.75) / 0.25;

                alpha =
                    40.0 +
                    (0.0 - 40.0) * localProgress;
            }

            return (byte)Math.Max(
                0,
                Math.Min(
                    255,
                    Math.Round(alpha)));
        }


        // ------------------------------------------------------------
        // ИЗМЕНЕНИЕ СПИСКА
        // ------------------------------------------------------------

        protected override void OnItemsChanged(
            object sender,
            ItemsChangedEventArgs args)
        {
            base.OnItemsChanged(sender, args);

            switch (args.Action)
            {
                case NotifyCollectionChangedAction.Reset:

                    if (InternalChildren.Count > 0)
                    {
                        RemoveInternalChildRange(
                            0,
                            InternalChildren.Count);
                    }

                    ResetRealizedRange();
                    break;


                case NotifyCollectionChangedAction.Remove:

                    RemoveChildRange(
                        args.Position,
                        args.ItemUICount);

                    ResetRealizedRange();
                    break;


                case NotifyCollectionChangedAction.Move:

                    RemoveChildRange(
                        args.OldPosition,
                        args.ItemUICount);

                    ResetRealizedRange();
                    break;


                case NotifyCollectionChangedAction.Replace:

                    ReplaceRealizedChildren(args);

                    ResetRealizedRange();
                    break;


                default:

                    ResetRealizedRange();
                    break;
            }

            InvalidateMeasure();
        }


        private void RemoveChildRange(
            GeneratorPosition position,
            int itemUICount)
        {
            if (itemUICount <= 0)
                return;

            int childIndex = position.Index;

            if (position.Offset > 0)
                childIndex++;

            if (childIndex < 0 ||
                childIndex >= InternalChildren.Count)
            {
                return;
            }

            int removeCount = Math.Min(
                itemUICount,
                InternalChildren.Count - childIndex);

            if (removeCount > 0)
            {
                RemoveInternalChildRange(
                    childIndex,
                    removeCount);
            }
        }


        private void ReplaceRealizedChildren(
            ItemsChangedEventArgs args)
        {
            if (args.ItemUICount <= 0)
                return;

            IItemContainerGenerator? generator =
                ItemContainerGenerator;

            if (generator == null)
                return;

            int childIndex = args.Position.Index;

            if (args.Position.Offset > 0)
                childIndex++;

            using (generator.StartAt(
                args.Position,
                GeneratorDirection.Forward,
                true))
            {
                for (int i = 0; i < args.ItemUICount; i++)
                {
                    bool newlyRealized;

                    UIElement? child =
                        generator.GenerateNext(
                            out newlyRealized) as UIElement;

                    if (child == null)
                        break;

                    int existingIndex =
                        InternalChildren.IndexOf(child);

                    if (existingIndex != childIndex)
                    {
                        if (existingIndex >= 0)
                        {
                            RemoveInternalChildRange(
                                existingIndex,
                                1);

                            if (existingIndex < childIndex)
                                childIndex--;
                        }

                        int insertionIndex = Math.Max(
                            0,
                            Math.Min(
                                childIndex,
                                InternalChildren.Count));

                        if (insertionIndex >= InternalChildren.Count)
                            AddInternalChild(child);
                        else
                            InsertInternalChild(
                                childIndex,
                                child);
                    }

                    generator.PrepareItemContainer(child);

                    childIndex++;
                }
            }
        }


        protected override void OnClearChildren()
        {
            base.OnClearChildren();

            ResetRealizedRange();
        }
    }
}
