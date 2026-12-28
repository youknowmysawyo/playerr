using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using playerr.Animation;
using Windows.Foundation;

namespace playerr.WinUI.Layouts;

/// <summary>
/// Виртуализированная дуговая раскладка.
/// Положение и прозрачность реализованных строк обновляются в ArrangeOverride
/// по дробным координатам Rect. Measure повторяется только при изменении
/// диапазона виртуализации.
/// </summary>
public sealed class ArcTrackLayout : VirtualizingLayout
{
    private const double ItemWidth = 470.0;
    private const double ItemHeight = 96.0;
    private const double ThumbnailRadius = 38.0;
    private const double TrackPathRadius = 362.0;

    private const double CenterX = 750.0;
    private const double CenterY = 750.0;
    private const double StartY = 402.0;
    private const double EndY = 1002.0;

    private const double FadeStart = 350.0;
    private const double FadeEnd = 500.0;
    private const double CacheRows = 1.0;

    private sealed class RealizedRow
    {
        public required UIElement Element { get; init; }
        public int ItemIndex { get; init; }
    }

    private sealed class TitleWidthCache
    {
        public bool IsInitialized { get; set; }
        public string Text { get; set; } = string.Empty;
        public double FontSize { get; set; }
        public double Width { get; set; }
    }

    private readonly List<RealizedRow> _realizedRows = new();

    private readonly ConditionalWeakTable<TextBlock, TitleWidthCache>
        _titleWidthCache = new();

    private double _verticalOffset;
    private int _realizedItemCount;
    private int _realizedFirstIndex = -1;
    private int _realizedLastIndex = -1;

    private Compositor? _compositor;
    private CompositionPropertySet? _motionProperties;

    public CompositionPropertySet MotionProperties =>
        _motionProperties ??
        throw new InvalidOperationException(
            "Composition layout is not initialized.");

    public void InitializeComposition()
    {
        if (_motionProperties != null)
            return;

        _compositor = CompositionTarget.GetCompositorForCurrentThread();
        _motionProperties = _compositor.CreatePropertySet();
        _motionProperties.InsertScalar("SpinAngle", 0.0f);
    }

    public void SetSpinAngle(double angle)
    {
        _motionProperties?.InsertScalar("SpinAngle", (float)angle);
    }

    public double VerticalOffset
    {
        get => _verticalOffset;
        set
        {
            if (!double.IsFinite(value) ||
                Math.Abs(_verticalOffset - value) < 0.000001)
            {
                return;
            }

            _verticalOffset = value;

            if (_realizedItemCount <= 0)
            {
                InvalidateMeasure();
                return;
            }

            GetRealizedRange(
                _realizedItemCount,
                _verticalOffset,
                out int firstIndex,
                out int lastIndex);

            if (firstIndex < 0 || lastIndex < firstIndex)
            {
                if (_realizedFirstIndex >= 0)
                    InvalidateMeasure();

                return;
            }

            // Как и WPF ArcTrackPanel с AffectsArrange, при обычной
            // прокрутке повторяем только Arrange-проход. Это сохраняет
            // дробные координаты Rect и не запускает повторный Measure.
            if (_realizedFirstIndex < 0 ||
                _realizedLastIndex < 0 ||
                firstIndex < _realizedFirstIndex ||
                lastIndex > _realizedLastIndex)
            {
                InvalidateMeasure();
            }
            else if (_realizedRows.Count == 0)
            {
                // На первом проходе элементы измерены, но ещё не размещены.
                InvalidateArrange();
            }
            else
            {
                // Обновляем только визуальные смещения, не запуская новый layout-проход.
                UpdateRealizedRows();
            }
        }
    }

    public double TrackSpacing => (EndY - StartY) / 6.0;

    public double TrackPathRadiusValue => TrackPathRadius;

    public double GetMaximumOffset(int itemCount)
    {
        return Math.Max(0, (itemCount - 7) * TrackSpacing);
    }

    protected override Size MeasureOverride(
        VirtualizingLayoutContext context,
        Size availableSize)
    {
        _realizedItemCount = context.ItemCount;

        GetRealizedRange(
            _realizedItemCount,
            VerticalOffset,
            out int firstIndex,
            out int lastIndex);

        _realizedFirstIndex = firstIndex;
        _realizedLastIndex = lastIndex;

        if (firstIndex >= 0 && lastIndex >= firstIndex)
        {
            var itemSize = new Size(ItemWidth, ItemHeight);

            for (int index = firstIndex; index <= lastIndex; index++)
            {
                UIElement element = context.GetOrCreateElementAt(index);
                element.Measure(itemSize);

                // Titles use their full measured text width instead of the
                // fixed width of the surrounding list column. This prevents
                // the trailing glyph from being cut by layout rounding.
                if (PrepareTrackTitleTextBlocks(element))
                {
                    element.Measure(
                        new Size(
                            GetElementWidth(element),
                            ItemHeight));
                }
            }
        }

        return new Size(1500.0, 1500.0);
    }

    protected override Size ArrangeOverride(
        VirtualizingLayoutContext context,
        Size finalSize)
    {
        int itemCount = context.ItemCount;

        if (_realizedItemCount != itemCount)
        {
            _realizedItemCount = itemCount;

            GetRealizedRange(
                itemCount,
                VerticalOffset,
                out _realizedFirstIndex,
                out _realizedLastIndex);
        }

        int firstIndex = _realizedFirstIndex;
        int lastIndex = _realizedLastIndex;

        _realizedRows.Clear();

        if (firstIndex < 0 || lastIndex < firstIndex)
            return new Size(1500.0, 1500.0);

        for (int index = firstIndex; index <= lastIndex; index++)
        {
            UIElement element = context.GetOrCreateElementAt(index);

            // Перемещение строки будет выполняться пост-layout-механизмом WinUI.
            ElementCompositionPreview.SetIsTranslationEnabled(
                element,
                true);

            element.Arrange(
                new Rect(
                    0.0,
                    0.0,
                    GetElementWidth(element),
                    ItemHeight));

            _realizedRows.Add(
                new RealizedRow
                {
                    Element = element,
                    ItemIndex = index
                });
        }

        UpdateRealizedRows();

        return new Size(1500.0, 1500.0);
    }

    private void UpdateRealizedRows()
    {
        double spacing = TrackSpacing;
        double baseRowCenterY =
            StartY + ItemHeight / 2.0 - CenterY - _verticalOffset;

        foreach (RealizedRow row in _realizedRows)
        {
            double distanceY =
                baseRowCenterY + row.ItemIndex * spacing;

            double absoluteDistance = Math.Abs(distanceY);

            double horizontalDistance =
                ArcLayoutMath.CalculateHorizontalDistance(
                    absoluteDistance,
                    TrackPathRadius);

            double x =
                CenterX +
                horizontalDistance -
                ThumbnailRadius -
                42.0;

            double visualDistanceY =
                ArcLayoutMath.CompressOuterVerticalDistance(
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

                progress = Math.Max(0.0, Math.Min(1.0, progress));

                double smoothProgress =
                    ScrollMotionMath.SmoothStep(progress);

                opacity = 1.0 - smoothProgress;
            }

            if (absoluteDistance >= FadeEnd)
                opacity = 0.0;

            double edgeProgress =
                (absoluteDistance - 220.0) / 80.0;

            edgeProgress =
                Math.Max(0.0, Math.Min(1.0, edgeProgress));

            double edgeSmooth =
                ScrollMotionMath.SmoothStep(edgeProgress);

            double edgeOpacity =
                1.0 - 0.16 * edgeSmooth;

            opacity *= edgeOpacity;

            row.Element.Opacity = (float)opacity;
            row.Element.Translation =
                new Vector3((float)x, (float)y, 0.0f);
        }
    }

    private bool PrepareTrackTitleTextBlocks(UIElement itemRoot)
    {
        return PrepareTrackTitleTextBlocks(itemRoot, itemRoot);
    }

    private bool PrepareTrackTitleTextBlocks(
        UIElement itemRoot,
        UIElement current)
    {
        bool layoutChanged = false;

        if (current is TextBlock title &&
            string.Equals(
                title.Tag as string,
                "TrackTitle",
                StringComparison.Ordinal))
        {
            TitleWidthCache cache =
                _titleWidthCache.GetValue(
                    title,
                    static _ => new TitleWidthCache());

            if (PrepareTrackTitleLayout(title, cache))
                layoutChanged = true;

            // В WinUI Grid и StackPanel клипуют дочернее содержимое.
            // Поэтому вместе с TextBlock расширяем всю цепочку контейнеров
            // до фактической ширины текста. Левое начало строки неизменно.
            if (UpdateTitleContainerWidths(
                itemRoot,
                title,
                cache.Width))
            {
                layoutChanged = true;
            }
        }

        int childCount = VisualTreeHelper.GetChildrenCount(current);

        for (int i = 0; i < childCount; i++)
        {
            if (VisualTreeHelper.GetChild(current, i) is UIElement child &&
                PrepareTrackTitleTextBlocks(itemRoot, child))
            {
                layoutChanged = true;
            }
        }

        return layoutChanged;
    }

    private static bool PrepareTrackTitleLayout(
        TextBlock title,
        TitleWidthCache cache)
    {
        bool layoutChanged = false;

        if (title.TextTrimming != TextTrimming.None)
        {
            title.TextTrimming = TextTrimming.None;
            layoutChanged = true;
        }

        if (title.TextWrapping != TextWrapping.NoWrap)
        {
            title.TextWrapping = TextWrapping.NoWrap;
            layoutChanged = true;
        }

        if (!double.IsPositiveInfinity(title.MaxWidth))
        {
            title.MaxWidth = double.PositiveInfinity;
            layoutChanged = true;
        }

        if (title.HorizontalAlignment != HorizontalAlignment.Left)
        {
            title.HorizontalAlignment = HorizontalAlignment.Left;
            layoutChanged = true;
        }

        bool textChanged =
            !cache.IsInitialized ||
            !string.Equals(
                cache.Text,
                title.Text,
                StringComparison.Ordinal) ||
            cache.FontSize != title.FontSize;

        if (textChanged)
        {
            // Measure without the previous width restriction, then keep
            // one extra pixel so the last glyph is not cut at its edge.
            title.Width = double.NaN;
            title.Measure(
                new Size(
                    double.PositiveInfinity,
                    double.PositiveInfinity));

            double measuredWidth = title.DesiredSize.Width;

            if (!double.IsFinite(measuredWidth) || measuredWidth <= 0)
                return layoutChanged;

            cache.Text = title.Text ?? string.Empty;
            cache.FontSize = title.FontSize;
            cache.Width = Math.Max(
                1.0,
                Math.Ceiling(measuredWidth + 1.0));
            cache.IsInitialized = true;
        }

        if (!double.IsFinite(title.Width) ||
            Math.Abs(title.Width - cache.Width) > 0.1)
        {
            title.Width = cache.Width;
            layoutChanged = true;
        }

        return layoutChanged;
    }

    private static bool UpdateTitleContainerWidths(
        UIElement itemRoot,
        TextBlock title,
        double measuredTitleWidth)
    {
        if (!double.IsFinite(measuredTitleWidth) ||
            measuredTitleWidth <= 0.0 ||
            itemRoot is not FrameworkElement itemButton)
        {
            return false;
        }

        Canvas? titleCanvas = null;
        StackPanel? textStack = null;
        Grid? contentGrid = null;

        DependencyObject? current = title;

        while (current != null && !ReferenceEquals(current, itemRoot))
        {
            current = VisualTreeHelper.GetParent(current);

            if (current is Canvas canvas && titleCanvas == null)
                titleCanvas = canvas;

            if (current is StackPanel stack && textStack == null)
                textStack = stack;

            if (current is Grid grid &&
                grid.ColumnDefinitions.Count == 2 &&
                contentGrid == null)
            {
                contentGrid = grid;
            }
        }

        if (titleCanvas == null ||
            textStack == null ||
            contentGrid == null)
        {
            return false;
        }

        // Исходная ширина 368 px остаётся неизменной для обычных названий.
        // Для длинных рассчитываем ширину по фактической метрике текста.
        double textColumnWidth = Math.Max(368.0, measuredTitleWidth);
        double contentGridWidth = 94.0 + textColumnWidth;
        double buttonWidth = contentGridWidth + 8.0;

        bool changed = false;

        changed |= SetElementWidth(titleCanvas, textColumnWidth);
        changed |= SetElementWidth(textStack, textColumnWidth);
        changed |= SetElementWidth(contentGrid, contentGridWidth);
        changed |= SetElementWidth(itemButton, buttonWidth);

        return changed;
    }

    private static bool SetElementWidth(
        FrameworkElement element,
        double width)
    {
        if (double.IsFinite(element.Width) &&
            Math.Abs(element.Width - width) <= 0.1)
        {
            return false;
        }

        element.Width = width;
        return true;
    }

    private static double GetElementWidth(UIElement element)
    {
        if (element is FrameworkElement frameworkElement &&
            double.IsFinite(frameworkElement.Width) &&
            frameworkElement.Width > ItemWidth)
        {
            return frameworkElement.Width;
        }

        return ItemWidth;
    }

    private static TextBlock? FindTrackTitleTextBlock(UIElement root)
    {
        if (root is TextBlock title &&
            string.Equals(
                title.Tag as string,
                "TrackTitle",
                StringComparison.Ordinal))
        {
            return title;
        }

        int childCount = VisualTreeHelper.GetChildrenCount(root);

        for (int i = 0; i < childCount; i++)
        {
            if (VisualTreeHelper.GetChild(root, i) is UIElement child)
            {
                TextBlock? result = FindTrackTitleTextBlock(child);

                if (result != null)
                    return result;
            }
        }

        return null;
    }

    private void GetRealizedRange(
        int itemCount,
        double verticalOffset,
        out int firstIndex,
        out int lastIndex)
    {
        ArcLayoutMath.GetRealizedRange(
            itemCount,
            StartY,
            EndY,
            CenterY,
            verticalOffset,
            ItemHeight,
            FadeEnd,
            CacheRows,
            out firstIndex,
            out lastIndex);
    }
}
