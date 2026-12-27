using System;
using System.Collections.Generic;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        public required TranslateTransform Transform { get; init; }
        public int ItemIndex { get; init; }
    }

    private readonly List<RealizedRow> _realizedRows = new();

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

            // Размер строки задаётся layout один раз; её движение выполняет RenderTransform.
            TranslateTransform transform =
                element.RenderTransform as TranslateTransform
                ?? new TranslateTransform();

            element.RenderTransform = transform;
            element.Arrange(new Rect(0.0, 0.0, ItemWidth, ItemHeight));

            _realizedRows.Add(
                new RealizedRow
                {
                    Element = element,
                    Transform = transform,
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
            row.Transform.X = x;
            row.Transform.Y = y;
        }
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
