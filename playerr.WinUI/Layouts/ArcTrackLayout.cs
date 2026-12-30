using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using playerr.WinUI;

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

    // Профиль края совпадает с WPF ArcTrackPanel:
    // 20 px до границы диска и 40 px плавного затухания.
    private const double DiscRadius = 750.0;
    private const double TitleEdgeClearance = 20.0;
    private const double TitleFadeWidth = 40.0;

    private sealed class RealizedRow
    {
        public required UIElement Element { get; init; }
        public int ItemIndex { get; init; }
        public double DistanceY { get; init; }
        public double PositionX { get; init; }
        public double PositionY { get; init; }
        public TextBlock? Title { get; init; }
        public TitleWidthCache? TitleCache { get; init; }
        public Point TitleOrigin { get; init; }
        public double TitleWidth { get; init; }
        public double TitleHeight { get; init; }
        public bool HasTitleGeometry { get; init; }
    }

    private sealed class TitleWidthCache
    {
        public bool IsInitialized { get; set; }
        public string Text { get; set; } = string.Empty;
        public double FontSize { get; set; }
        public double Width { get; set; }

        public bool HasOriginalForeground { get; set; }
        public Brush? OriginalForeground { get; set; }
        public LinearGradientBrush? EdgeFadeBrush { get; set; }
        public SolidColorBrush? TransparentForeground { get; set; }

        public bool HasGradientPoints { get; set; }
        public Point LastGradientStart { get; set; }
        public Point LastGradientEnd { get; set; }
        public bool IsTransparent { get; set; }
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
    private ScrollDiagnostics? _diagnostics;

    internal void SetDiagnostics(ScrollDiagnostics? diagnostics)
    {
        _diagnostics = diagnostics;
    }

    public void BeginDiagnosticsCapture()
    {
        if (_diagnostics == null || !_diagnostics.IsCapturing)
            return;

        foreach (RealizedRow row in _realizedRows)
        {
            Image? image = FindTrackArtworkImage(row.Element);
            if (image != null)
                _diagnostics.TrackImage(image);
        }
    }

    public void EndDiagnosticsCapture()
    {
        // Image handlers are detached by ScrollDiagnostics after capture.
    }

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
                _diagnostics?.RecordLayoutDecision(
                    "InvalidateMeasure_NoRealizedItems",
                    _realizedFirstIndex,
                    _realizedLastIndex,
                    _verticalOffset);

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
                {
                    _diagnostics?.RecordLayoutDecision(
                        "InvalidateMeasure_EmptyRange",
                        firstIndex,
                        lastIndex,
                        _verticalOffset);

                    InvalidateMeasure();
                }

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
                _diagnostics?.RecordLayoutDecision(
                    "InvalidateMeasure_RealizedRangeChanged",
                    firstIndex,
                    lastIndex,
                    _verticalOffset);

                InvalidateMeasure();
            }
            else if (_realizedRows.Count == 0)
            {
                // На первом проходе элементы измерены, но ещё не размещены.
                _diagnostics?.RecordLayoutDecision(
                    "InvalidateArrange_InitialRealization",
                    firstIndex,
                    lastIndex,
                    _verticalOffset);

                InvalidateArrange();
            }
            else
            {
                // Re-run Arrange for every scroll step, matching the WPF panel:
                // each row receives its new fractional Rect instead of a
                // post-layout Composition Translation.
                _diagnostics?.RecordLayoutDecision(
                    "InvalidateArrange_ScrollOffsetChanged",
                    firstIndex,
                    lastIndex,
                    _verticalOffset);

                InvalidateArrange();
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
        long measureStarted = _diagnostics?.IsCapturing == true
            ? Stopwatch.GetTimestamp()
            : 0;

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

        _diagnostics?.RecordLayoutOperation(
            "MeasureOverride",
            measureStarted,
            Math.Max(0, lastIndex - firstIndex + 1),
            firstIndex,
            lastIndex);

        return new Size(1500.0, 1500.0);
    }

    protected override Size ArrangeOverride(
        VirtualizingLayoutContext context,
        Size finalSize)
    {
        long arrangeStarted = _diagnostics?.IsCapturing == true
            ? Stopwatch.GetTimestamp()
            : 0;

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
        {
            _diagnostics?.RecordLayoutOperation(
                "ArrangeOverride_Empty",
                arrangeStarted,
                0,
                firstIndex,
                lastIndex);

            return new Size(1500.0, 1500.0);
        }

        for (int index = firstIndex; index <= lastIndex; index++)
        {
            UIElement element = context.GetOrCreateElementAt(index);

            GetRowPosition(
                index,
                out double distanceY,
                out double x,
                out double y);

            element.Arrange(
                new Rect(
                    x,
                    y,
                    GetElementWidth(element),
                    ItemHeight));

            TextBlock? title = FindTrackTitleTextBlock(element);
            TitleWidthCache? titleCache = null;
            Point titleOrigin = default;
            double titleWidth = 0.0;
            double titleHeight = 0.0;
            bool hasTitleGeometry = false;

            if (title != null)
            {
                titleCache = _titleWidthCache.GetValue(
                    title,
                    static _ => new TitleWidthCache());

                hasTitleGeometry = TryGetTitleGeometry(
                    title,
                    element,
                    titleCache,
                    out titleOrigin,
                    out titleWidth,
                    out titleHeight);
            }

            _realizedRows.Add(
                new RealizedRow
                {
                    Element = element,
                    ItemIndex = index,
                    DistanceY = distanceY,
                    PositionX = x,
                    PositionY = y,
                    Title = title,
                    TitleCache = titleCache,
                    TitleOrigin = titleOrigin,
                    TitleWidth = titleWidth,
                    TitleHeight = titleHeight,
                    HasTitleGeometry = hasTitleGeometry
                });
        }

        UpdateRealizedRows();

        _diagnostics?.RecordLayoutOperation(
            "ArrangeOverride",
            arrangeStarted,
            _realizedRows.Count,
            firstIndex,
            lastIndex);

        return new Size(1500.0, 1500.0);
    }

    private void GetRowPosition(
        int itemIndex,
        out double distanceY,
        out double x,
        out double y)
    {
        double spacing = TrackSpacing;

        distanceY =
            StartY + ItemHeight / 2.0 - CenterY - _verticalOffset +
            itemIndex * spacing;

        double absoluteDistance = Math.Abs(distanceY);

        double horizontalDistance =
            ArcLayoutMath.CalculateHorizontalDistance(
                absoluteDistance,
                TrackPathRadius);

        x =
            CenterX +
            horizontalDistance -
            ThumbnailRadius -
            42.0;

        double visualDistanceY =
            ArcLayoutMath.CompressOuterVerticalDistance(
                distanceY,
                spacing);

        y =
            CenterY +
            visualDistanceY -
            ItemHeight / 2.0;
    }

    private void UpdateRealizedRows()
    {
        long updateStarted = _diagnostics?.IsCapturing == true
            ? Stopwatch.GetTimestamp()
            : 0;

        bool captureVisuals = _diagnostics?.ShouldCaptureVisualSample(
            updateStarted) == true;

        double spacing = TrackSpacing;

        foreach (RealizedRow row in _realizedRows)
        {
            double absoluteDistance = Math.Abs(row.DistanceY);
            double x = row.PositionX;
            double y = row.PositionY;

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

            // The complete row was arranged at its fractional final Rect
            // by ArrangeOverride. No post-layout translation is applied.
            UpdateTrackTitleEdgeFade(row, x, y);

            if (captureVisuals &&
                absoluteDistance <= spacing * 3.2)
            {
                CaptureRowVisualSample(
                    row,
                    x,
                    y);
            }
        }

        _diagnostics?.RecordLayoutOperation(
            "UpdateRealizedRows",
            updateStarted,
            _realizedRows.Count,
            _realizedFirstIndex,
            _realizedLastIndex);
    }

    private void CaptureRowVisualSample(
        RealizedRow row,
        double expectedX,
        double expectedY)
    {
        ScrollDiagnostics? diagnostics = _diagnostics;
        if (diagnostics == null || !diagnostics.IsCapturing)
            return;

        try
        {
            TextBlock? title = null;
            TextBlock? artist = null;
            Image? image = null;

            FindRowVisualElements(
                row.Element,
                ref title,
                ref artist,
                ref image);

            if (image != null)
                diagnostics.TrackImage(image);

            Visual visual =
                ElementCompositionPreview.GetElementVisual(row.Element);

            Vector3 translation = row.Element.Translation;

            diagnostics.RecordRowVisualSample(
                row.ItemIndex,
                Stopwatch.GetElapsedTime(
                    diagnostics.GetCaptureStartTimestamp(),
                    Stopwatch.GetTimestamp()).TotalMilliseconds,
                new Vector2((float)expectedX, (float)expectedY),
                translation,
                visual.Offset,
                visual.Size,
                visual.IsPixelSnappingEnabled,
                row.Element is FrameworkElement rowElement && rowElement.UseLayoutRounding,
                title?.UseLayoutRounding ?? false,
                artist?.UseLayoutRounding ?? false,
                image?.UseLayoutRounding ?? false,
                GetRelativeRect(title, row.Element),
                GetRelativeRect(artist, row.Element),
                GetRelativeRect(image, row.Element),
                image?.Source?.GetType().FullName,
                image?.Source == null
                    ? 0
                    : RuntimeHelpers.GetHashCode(image.Source));
        }
        catch (Exception exception)
        {
            // Diagnostics must never alter scrolling if a transient visual
            // has not yet been connected to the XAML tree.
            diagnostics.RecordDiagnosticError(
                "ROW_VISUAL_SAMPLE",
                exception.GetType().Name + ": " + exception.Message);
        }
    }

    private static void FindRowVisualElements(
        UIElement root,
        ref TextBlock? title,
        ref TextBlock? artist,
        ref Image? image)
    {
        if (root is TextBlock textBlock)
        {
            if (string.Equals(
                textBlock.Tag as string,
                "TrackTitle",
                StringComparison.Ordinal))
            {
                title = textBlock;
            }
            else if (!string.Equals(
                textBlock.Text,
                "♪",
                StringComparison.Ordinal))
            {
                artist = textBlock;
            }
        }

        if (root is Image artworkImage)
            image = artworkImage;

        int childCount = VisualTreeHelper.GetChildrenCount(root);

        for (int i = 0; i < childCount; i++)
        {
            if (VisualTreeHelper.GetChild(root, i) is UIElement child)
            {
                FindRowVisualElements(
                    child,
                    ref title,
                    ref artist,
                    ref image);
            }
        }
    }

    private static Image? FindTrackArtworkImage(UIElement root)
    {
        if (root is Image image)
            return image;

        int childCount = VisualTreeHelper.GetChildrenCount(root);

        for (int i = 0; i < childCount; i++)
        {
            if (VisualTreeHelper.GetChild(root, i) is UIElement child)
            {
                Image? result = FindTrackArtworkImage(child);
                if (result != null)
                    return result;
            }
        }

        return null;
    }

    private static Rect GetRelativeRect(
        FrameworkElement? element,
        UIElement rowElement)
    {
        if (element == null)
            return new Rect();

        try
        {
            GeneralTransform transform = element.TransformToVisual(rowElement);
            Point origin = transform.TransformPoint(new Point(0.0, 0.0));

            return new Rect(
                origin.X,
                origin.Y,
                element.ActualWidth,
                element.ActualHeight);
        }
        catch (Exception)
        {
            return new Rect(
                double.NaN,
                double.NaN,
                element.ActualWidth,
                element.ActualHeight);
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

    private static bool TryGetTitleGeometry(
        TextBlock title,
        UIElement rowElement,
        TitleWidthCache cache,
        out Point origin,
        out double width,
        out double height)
    {
        origin = default;
        width = 0.0;
        height = 0.0;

        try
        {
            GeneralTransform transform =
                title.TransformToVisual(rowElement);

            origin = transform.TransformPoint(new Point(0.0, 0.0));
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        width = double.IsFinite(title.ActualWidth) &&
                title.ActualWidth > 0.0
            ? title.ActualWidth
            : cache.Width;

        height = double.IsFinite(title.ActualHeight) &&
                 title.ActualHeight > 0.0
            ? title.ActualHeight
            : 0.0;

        return double.IsFinite(origin.X) &&
               double.IsFinite(origin.Y) &&
               double.IsFinite(width) &&
               width > 0.0 &&
               double.IsFinite(height) &&
               height > 0.0;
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

        if (!row.HasTitleGeometry)
        {
            RestoreTitleForeground(title, cache);
            SetCachedTitleBitmapOpacity(title, 1.0);
            return;
        }

        double width = row.TitleWidth;
        double height = row.TitleHeight;

        if (!TryFitCircularEdge(
            rowY + row.TitleOrigin.Y,
            height,
            out double edgeXAtTitleTop,
            out double edgeSlope))
        {
            RestoreTitleForeground(title, cache);
            SetCachedTitleBitmapOpacity(title, 1.0);
            return;
        }

        // WPF задаёт две границы по X: R - 60 px и R - 20 px.
        // Кисть WinUI использует тот же 40-пиксельный профиль,
        // а её ось ориентируется по наклону круговой границы.
        double titleLeftX = rowX + row.TitleOrigin.X;
        double fadeStartLocalX =
            edgeXAtTitleTop -
            TitleEdgeClearance -
            TitleFadeWidth -
            titleLeftX;

        double fadeEndLocalX =
            fadeStartLocalX + TitleFadeWidth;

        double fadeStartLocalXAtBottom =
            fadeStartLocalX + edgeSlope * height;

        double fadeEndLocalXAtBottom =
            fadeStartLocalXAtBottom + TitleFadeWidth;

        // Проверяем обе стороны строки: у круглой границы X меняется
        // по высоте, поэтому одного измерения на верхней линии недостаточно.
        if (Math.Min(
                fadeStartLocalX,
                fadeStartLocalXAtBottom) >= width)
        {
            RestoreTitleForeground(title, cache);
            SetCachedTitleBitmapOpacity(title, 1.0);
            return;
        }

        if (Math.Max(
                fadeEndLocalX,
                fadeEndLocalXAtBottom) <= 0.0)
        {
            EnsureTitleFadeBrush(title, cache);

            if (!ReferenceEquals(
                title.Foreground,
                cache.TransparentForeground))
            {
                title.Foreground = cache.TransparentForeground;
            }

            cache.IsTransparent = true;
            cache.HasGradientPoints = false;
            SetCachedTitleBitmapOpacity(title, 0.0);
            return;
        }

        SetCachedTitleBitmapOpacity(
            title,
            CalculateAverageTitleFadeOpacity(
                width,
                fadeStartLocalX,
                fadeStartLocalXAtBottom));

        LinearGradientBrush fadeBrush =
            EnsureTitleFadeBrush(title, cache);

        // Линейный градиент WinUI задаётся вдоль своей оси.
        // Подбираем её длину так, чтобы на одной высоте переход
        // оставался ровно 40 px, как в WPF-маске.
        double slopeSquared = edgeSlope * edgeSlope;
        double gradientDx =
            TitleFadeWidth / (1.0 + slopeSquared);
        double gradientDy =
            -edgeSlope * gradientDx;

        var startPoint = new Point(
            fadeStartLocalX / width,
            0.0);

        var endPoint = new Point(
            (fadeStartLocalX + gradientDx) / width,
            gradientDy / height);

        bool pointsChanged =
            !cache.HasGradientPoints ||
            Math.Abs(cache.LastGradientStart.X - startPoint.X) > 0.0001 ||
            Math.Abs(cache.LastGradientStart.Y - startPoint.Y) > 0.0001 ||
            Math.Abs(cache.LastGradientEnd.X - endPoint.X) > 0.0001 ||
            Math.Abs(cache.LastGradientEnd.Y - endPoint.Y) > 0.0001;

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

        cache.IsTransparent = false;
    }

    private static bool TryFitCircularEdge(
        double titleTopY,
        double titleHeight,
        out double edgeXAtTitleTop,
        out double edgeSlope)
    {
        edgeXAtTitleTop = 0.0;
        edgeSlope = 0.0;

        double visibleTopY = Math.Max(
            titleTopY,
            CenterY - DiscRadius + 0.001);

        double visibleBottomY = Math.Min(
            titleTopY + titleHeight,
            CenterY + DiscRadius - 0.001);

        if (visibleBottomY <= visibleTopY)
            return false;

        // Подгоняем прямую по нескольким точкам окружности в пределах
        // высоты заголовка. Это приближает WPF-маску, в которой каждый
        // горизонтальный пиксельный ряд рассчитывался отдельно.
        const int sampleCount = 7;

        double sumY = 0.0;
        double sumX = 0.0;
        double sumYY = 0.0;
        double sumYX = 0.0;

        for (int i = 0; i < sampleCount; i++)
        {
            double progress = (i + 0.5) / sampleCount;
            double panelY =
                visibleTopY +
                (visibleBottomY - visibleTopY) * progress;

            double distanceY = panelY - CenterY;
            double radiusSquared =
                DiscRadius * DiscRadius - distanceY * distanceY;

            if (radiusSquared <= 0.0)
                continue;

            double edgeX =
                CenterX + Math.Sqrt(radiusSquared);

            sumY += panelY;
            sumX += edgeX;
            sumYY += panelY * panelY;
            sumYX += panelY * edgeX;
        }

        double denominator =
            sampleCount * sumYY - sumY * sumY;

        if (!double.IsFinite(denominator) ||
            Math.Abs(denominator) < 0.000001)
        {
            double middleY =
                (visibleTopY + visibleBottomY) * 0.5;

            double distanceY = middleY - CenterY;
            double radiusX = Math.Sqrt(Math.Max(
                0.0,
                DiscRadius * DiscRadius - distanceY * distanceY));

            if (radiusX <= 0.0)
                return false;

            edgeSlope = -distanceY / radiusX;
            edgeXAtTitleTop =
                CenterX + radiusX +
                edgeSlope * (titleTopY - middleY);

            return true;
        }

        edgeSlope =
            (sampleCount * sumYX - sumY * sumX) /
            denominator;

        double meanY = sumY / sampleCount;
        double meanX = sumX / sampleCount;

        double edgeXAtMeanY = meanX;
        edgeXAtTitleTop =
            edgeXAtMeanY +
            edgeSlope * (titleTopY - meanY);

        return double.IsFinite(edgeXAtTitleTop) &&
               double.IsFinite(edgeSlope);
    }

    private static void SetCachedTitleBitmapOpacity(
        TextBlock title,
        double opacity)
    {
        if (VisualTreeHelper.GetParent(title) is not Canvas parent)
            return;

        int childCount = VisualTreeHelper.GetChildrenCount(parent);

        for (int i = 0; i < childCount; i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is Image image &&
                string.Equals(
                    image.Tag as string,
                    "ScrollTextBitmapOverlay",
                    StringComparison.Ordinal))
            {
                image.Opacity = (float)Math.Clamp(opacity, 0.0, 1.0);
                return;
            }
        }
    }

    private static double CalculateAverageTitleFadeOpacity(
        double width,
        double fadeStartAtTop,
        double fadeStartAtBottom)
    {
        if (!double.IsFinite(width) || width <= 0.0)
            return 1.0;

        const int sampleCount = 7;

        double alphaSum = 0.0;

        for (int i = 0; i < sampleCount; i++)
        {
            double progress = (i + 0.5) / sampleCount;

            double fadeStart =
                fadeStartAtTop +
                (fadeStartAtBottom - fadeStartAtTop) * progress;

            double opaqueEnd = Math.Clamp(fadeStart, 0.0, width);
            double alphaArea = opaqueEnd;

            double fadeFrom = Math.Max(0.0, fadeStart);
            double fadeTo = Math.Min(width, fadeStart + TitleFadeWidth);

            if (fadeTo > fadeFrom)
            {
                double d0 = fadeFrom - fadeStart;
                double d1 = fadeTo - fadeStart;

                alphaArea +=
                    (d1 - d0) -
                    (d1 * d1 - d0 * d0) /
                    (2.0 * TitleFadeWidth);
            }

            alphaSum += Math.Clamp(alphaArea / width, 0.0, 1.0);
        }

        return alphaSum / sampleCount;
    }

    private static LinearGradientBrush EnsureTitleFadeBrush(
        TextBlock title,
        TitleWidthCache cache)
    {
        if (cache.EdgeFadeBrush != null)
            return cache.EdgeFadeBrush;

        Brush? originalForeground = title.Foreground;

        Color baseColor =
            originalForeground is SolidColorBrush solidBrush
                ? solidBrush.Color
                : Color.FromArgb(255, 238, 238, 238);

        cache.OriginalForeground = originalForeground;
        cache.HasOriginalForeground = true;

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
            Color.FromArgb(
                0,
                baseColor.R,
                baseColor.G,
                baseColor.B));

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

    private static void RestoreTitleForeground(
        TextBlock title,
        TitleWidthCache cache)
    {
        if (cache.HasOriginalForeground &&
            !ReferenceEquals(title.Foreground, cache.OriginalForeground))
        {
            title.Foreground = cache.OriginalForeground;
        }

        cache.IsTransparent = false;
        cache.HasGradientPoints = false;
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
