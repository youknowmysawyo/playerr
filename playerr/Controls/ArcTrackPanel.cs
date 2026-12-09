using System;
using System.Windows;
using System.Windows.Controls;

namespace playerr.Controls
{
    public class ArcTrackPanel : Panel
    {
        public static readonly DependencyProperty CenterXProperty =
            DependencyProperty.Register(
                nameof(CenterX), typeof(double), typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(750.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty CenterYProperty =
            DependencyProperty.Register(
                nameof(CenterY), typeof(double), typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(750.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty RadiusProperty =
            DependencyProperty.Register(
                nameof(Radius), typeof(double), typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(310.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty StartYProperty =
            DependencyProperty.Register(
                nameof(StartY), typeof(double), typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(402.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty EndYProperty =
            DependencyProperty.Register(
                nameof(EndY), typeof(double), typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(1002.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty VerticalOffsetProperty =
            DependencyProperty.Register(
                nameof(VerticalOffset), typeof(double), typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(0.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange));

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

        protected override Size MeasureOverride(Size availableSize)
        {
            Size childSize = new Size(470, 96);
            foreach (UIElement child in InternalChildren)
                child.Measure(childSize);

            return new Size(
                double.IsInfinity(availableSize.Width) ? 1500 : availableSize.Width,
                double.IsInfinity(availableSize.Height) ? 1500 : availableSize.Height);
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
            int count = InternalChildren.Count;
            if (count == 0)
                return finalSize;

            const double itemWidth = 470;
            const double itemHeight = 96;
            const double thumbnailRadius = 38;
            double spacing = (EndY - StartY) / 6.0;
            double pathRadius = Radius + thumbnailRadius + 14.0;
            double fadeStart = 350.0;

            // Конец затухания 500: на больших расстояниях правый край
            // строки ещё мог бы попасть в кадр, поэтому прозрачность
            // там обязана быть нулём — хвосты длинных названий не должны
            // торчать у левого края экрана.
            double fadeEnd = 500.0;

            for (int i = 0; i < count; i++)
            {
                UIElement child = InternalChildren[i];

                double rowCenterY =
                    StartY + i * spacing -
                    VerticalOffset + itemHeight / 2.0;
                double distanceY = rowCenterY - CenterY;
                double absoluteDistance = Math.Abs(distanceY);

                double horizontalDistance =
                    CalculateHorizontalDistance(
                        absoluteDistance,
                        pathRadius);

                double x =
                    CenterX + horizontalDistance -
                    thumbnailRadius - 42;
                double y =
                    rowCenterY - itemHeight / 2.0;

                double opacity = 1.0;
                if (absoluteDistance > fadeStart)
                {
                    double progress =
                        (absoluteDistance - fadeStart) /
                        (fadeEnd - fadeStart);
                    progress = Math.Max(0, Math.Min(1, progress));

                    double smoothProgress =
                        progress * progress * (3.0 - 2.0 * progress);
                    opacity = 1.0 - smoothProgress;
                }

                if (absoluteDistance >= fadeEnd)
                    opacity = 0;

                // Дополнительное затемнение крайних строк.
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
                child.Arrange(new Rect(x, y, itemWidth, itemHeight));
            }

            return finalSize;
        }
    }
}