using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using playerr.Animation;
using Windows.Foundation;

namespace playerr.WinUI.Layouts;

/// <summary>
/// Виртуализированная дуговая раскладка строк винила.
/// Геометрия и диапазон реализации используют те же Core-функции,
/// что и проверенный WPF-вариант ArcTrackPanel.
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

    private double _verticalOffset;

    public double VerticalOffset
    {
        get => _verticalOffset;
        set
        {
            if (!double.IsFinite(value) ||
                Math.Abs(_verticalOffset - value) < 0.001)
            {
                return;
            }

            _verticalOffset = value;
            InvalidateMeasure();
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
        GetRealizedRange(
            context.ItemCount,
            out int firstIndex,
            out int lastIndex);

        if (firstIndex >= 0 && lastIndex >= firstIndex)
        {
            var itemSize = new Size(ItemWidth, ItemHeight);

            for (int index = firstIndex; index <= lastIndex; index++)
            {
                UIElement element = context.GetOrCreateElementAt(index);
                element.Measure(itemSize);
            }
        }

        // Пространство раскладки всегда соответствует исходной геометрии винила.
        // Визуальные элементы создаются только для рассчитанного диапазона.
        return new Size(1500.0, 1500.0);
    }

    protected override Size ArrangeOverride(
        VirtualizingLayoutContext context,
        Size finalSize)
    {
        int itemCount = context.ItemCount;

        GetRealizedRange(
            itemCount,
            out int firstIndex,
            out int lastIndex);

        if (firstIndex < 0 || lastIndex < firstIndex)
            return new Size(1500.0, 1500.0);

        double spacing = TrackSpacing;

        for (int index = firstIndex; index <= lastIndex; index++)
        {
            UIElement element = context.GetOrCreateElementAt(index);

            double rowCenterY =
                StartY +
                index * spacing -
                VerticalOffset +
                ItemHeight / 2.0;

            double distanceY = rowCenterY - CenterY;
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

                progress = Math.Clamp(progress, 0.0, 1.0);
                opacity = 1.0 - ScrollMotionMath.SmoothStep(progress);
            }

            if (absoluteDistance >= FadeEnd)
                opacity = 0.0;

            double edgeProgress =
                Math.Clamp((absoluteDistance - 220.0) / 80.0, 0.0, 1.0);

            double edgeOpacity =
                1.0 - 0.16 * ScrollMotionMath.SmoothStep(edgeProgress);

            element.Opacity = opacity * edgeOpacity;
            element.Arrange(new Rect(x, y, ItemWidth, ItemHeight));
        }

        return new Size(1500.0, 1500.0);
    }

    private void GetRealizedRange(
        int itemCount,
        out int firstIndex,
        out int lastIndex)
    {
        ArcLayoutMath.GetRealizedRange(
            itemCount,
            StartY,
            EndY,
            CenterY,
            VerticalOffset,
            ItemHeight,
            FadeEnd,
            CacheRows,
            out firstIndex,
            out lastIndex);
    }
}
