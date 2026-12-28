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
using Windows.UI;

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

    // Заголовки должны затухать до того, как круговой Composition-клип
    // VinylPanel отсечёт их по внешнему краю пластинки.
    private const double DiscRadius = 750.0;
    private const double TitleEdgeClearance = 20.0;
    private const double TitleFadeWidth = 40.0;

    private sealed class RealizedRow
    {
        public required UIElement Element { get; init; }
        public int ItemIndex { get; init; }
        public TextBlock? Title { get; init; }
        public TitleWidthCache? TitleCache { get; init; }
        public Point TitleOrigin { get; init; }
        public double TitleWidth { get; init; }
        public double TitleHeight { get; init; }
    }

    private sealed class TitleWidthCache
    {
        public bool IsInitialized { get; set; }
        public string Text { get; set; } = string.Empty;
        public double FontSize { get; set; }
        public double Width { get; set; }

        public Brush? OriginalForeground { get; set; }
        public LinearGradientBrush? EdgeFadeBrush { get; set; }
        public SolidColorBrush? TransparentForeground { get; set; }
        public bool IsFadeApplied { get; set; }
        public bool HasGradientPoints { get; set; }
        public Point LastGradientStart { get; set; }
        public Point LastGradientEnd { get; set; }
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
                    element.Measure(itemSize);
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

            element.Arrange(new Rect(0.0, 0.0, ItemWidth, ItemHeight));

            TextBlock? title = FindTrackTitleTextBlock(element);
            TitleWidthCache? titleCache = null;
            Point titleOrigin = default;
            double titleWidth = 0.0;
            double titleHeight = 0.0;

            if (title != null)
            {
                titleCache = _titleWidthCache.GetValue(
                    title,
                    static _ => new TitleWidthCache());

                titleOrigin = GetTitleOriginInRow(title, element);

                titleWidth = double.IsFinite(title.ActualWidth) &&
                             title.ActualWidth > 0.0
                    ? title.ActualWidth
                    : titleCache.Width;

                titleHeight = double.IsFinite(title.ActualHeight) &&
                              title.ActualHeight > 0.0
                    ? title.ActualHeight
                    : 34.0;

                EnsureTitleFadeBrush(title, titleCache);
            }

            _realizedRows.Add(
                new RealizedRow
                {
                    Element = element,
                    ItemIndex = index,
                    Title = title,
                    TitleCache = titleCache,
                    TitleOrigin = titleOrigin,
                    TitleWidth = titleWidth,
                    TitleHeight = titleHeight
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

            UpdateTrackTitleEdgeFade(row, x, y);
        }
    }

    private bool PrepareTrackTitleTextBlocks(UIElement root)
    {
        bool layoutChanged = false;

        if (root is TextBlock title &&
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
        }

        int childCount = VisualTreeHelper.GetChildrenCount(root);

        for (int i = 0; i < childCount; i++)
        {
            if (VisualTreeHelper.GetChild(root, i) is UIElement child &&
                PrepareTrackTitleTextBlocks(child))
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

    private static Point GetTitleOriginInRow(
        TextBlock title,
        UIElement rowElement)
    {
        try
        {
            GeneralTransform transform = title.TransformToVisual(rowElement);
            return transform.TransformPoint(new Point(0.0, 0.0));
        }
        catch (InvalidOperationException)
        {
            // Геометрия шаблона: колонка обложки 84 px и отступ текста 10 px.
            // Вертикальная позиция Canvas в строке 88 px.
            return new Point(94.0, 15.0);
        }
    }

    private static LinearGradientBrush EnsureTitleFadeBrush(
        TextBlock title,
        TitleWidthCache cache)
    {
        if (cache.EdgeFadeBrush != null)
            return cache.EdgeFadeBrush;

        Brush? originalForeground = title.Foreground;
        Color baseColor = originalForeground is SolidColorBrush solidBrush
            ? solidBrush.Color
            : Color.FromArgb(255, 238, 238, 238);

        cache.OriginalForeground = originalForeground;

        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            SpreadMethod = GradientSpreadMethod.Pad
        };

        brush.GradientStops.Add(new GradientStop
        {
            Color = WithAlpha(baseColor, 255),
            Offset = 0.0
        });
        brush.GradientStops.Add(new GradientStop
        {
            Color = WithAlpha(baseColor, 215),
            Offset = 0.25
        });
        brush.GradientStops.Add(new GradientStop
        {
            Color = WithAlpha(baseColor, 128),
            Offset = 0.50
        });
        brush.GradientStops.Add(new GradientStop
        {
            Color = WithAlpha(baseColor, 40),
            Offset = 0.75
        });
        brush.GradientStops.Add(new GradientStop
        {
            Color = WithAlpha(baseColor, 0),
            Offset = 1.0
        });

        cache.EdgeFadeBrush = brush;
        cache.TransparentForeground = new SolidColorBrush(
            Color.FromArgb(0, baseColor.R, baseColor.G, baseColor.B));

        return brush;
    }

    private static Color WithAlpha(Color color, byte alpha)
    {
        byte combinedAlpha = (byte)(
            (color.A * alpha + 127) / 255);

        return Color.FromArgb(
            combinedAlpha,
            color.R,
            color.G,
            color.B);
    }

    private static void UpdateTrackTitleEdgeFade(
        RealizedRow row,
        double rowX,
        double rowY)
    {
        TextBlock? title = row.Title;
        TitleWidthCache? cache = row.TitleCache;

        if (title == null || cache == null)
            return;

        double width = row.TitleWidth;
        double height = row.TitleHeight;

        if (!double.IsFinite(width) || width <= 0.0 ||
            !double.IsFinite(height) || height <= 0.0)
        {
            return;
        }

        double titleTopY = rowY + row.TitleOrigin.Y;
        double titleCenterY = titleTopY + height * 0.5;
        double distanceY = titleCenterY - CenterY;

        double remainingRadiusSquared =
            DiscRadius * DiscRadius - distanceY * distanceY;

        if (remainingRadiusSquared <= 0.0)
        {
            RestoreTitleForeground(title, cache);
            return;
        }

        double horizontalRadius =
            Math.Sqrt(remainingRadiusSquared);

        double discRightEdge =
            CenterX + horizontalRadius;

        // Касательная аппроксимация окружности на высоте строки.
        // В отличие от горизонтальной полосы она повторяет наклон края круга
        // у верхних и нижних строк, не создавая bitmap на каждом кадре.
        double slope = -distanceY / horizontalRadius;

        double edgeAtTitleTop =
            discRightEdge - slope * height * 0.5;

        double fadeEndAtTitleTop =
            edgeAtTitleTop - TitleEdgeClearance;

        double fadeStartAtTitleTop =
            fadeEndAtTitleTop - TitleFadeWidth;

        double titleLeftX =
            rowX + row.TitleOrigin.X;

        double startLocalX =
            fadeStartAtTitleTop - titleLeftX;

        double endLocalX =
            fadeEndAtTitleTop - titleLeftX;

        // Название целиком заканчивается до зоны затухания.
        if (startLocalX >= width)
        {
            RestoreTitleForeground(title, cache);
            return;
        }

        // Название целиком лежит за зоной затухания и будет скрыто
        // круглым клипом VinylPanel.
        if (endLocalX <= 0.0)
        {
            if (!ReferenceEquals(title.Foreground, cache.TransparentForeground))
                title.Foreground = cache.TransparentForeground;

            cache.IsFadeApplied = false;
            cache.HasGradientPoints = false;
            return;
        }

        LinearGradientBrush fadeBrush =
            EnsureTitleFadeBrush(title, cache);

        var startPoint = new Point(
            startLocalX / width,
            0.0);

        var endPoint = new Point(
            endLocalX / width,
            -slope * TitleFadeWidth / height);

        bool pointsChanged =
            !cache.HasGradientPoints ||
            Math.Abs(cache.LastGradientStart.X - startPoint.X) > 0.0005 ||
            Math.Abs(cache.LastGradientStart.Y - startPoint.Y) > 0.0005 ||
            Math.Abs(cache.LastGradientEnd.X - endPoint.X) > 0.0005 ||
            Math.Abs(cache.LastGradientEnd.Y - endPoint.Y) > 0.0005;

        if (pointsChanged)
        {
            fadeBrush.StartPoint = startPoint;
            fadeBrush.EndPoint = endPoint;

            cache.LastGradientStart = startPoint;
            cache.LastGradientEnd = endPoint;
            cache.HasGradientPoints = true;
        }

        if (!ReferenceEquals(title.Foreground, fadeBrush))
            title.Foreground = fadeBrush;

        cache.IsFadeApplied = true;
    }

    private static void RestoreTitleForeground(
        TextBlock title,
        TitleWidthCache cache)
    {
        // Восстанавливаем также после полностью прозрачного состояния.
        // Оно могло быть назначено, когда строка ушла за fade-зону.
        if (!ReferenceEquals(title.Foreground, cache.OriginalForeground))
            title.Foreground = cache.OriginalForeground;

        cache.IsFadeApplied = false;
        cache.HasGradientPoints = false;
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
