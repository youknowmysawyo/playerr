using System;

namespace playerr.Animation
{
    /// <summary>
    /// Геометрия дугового списка и расчёт диапазона виртуализации.
    /// Не зависит от WPF, WinUI или UI-объектов.
    /// </summary>
    public static class ArcLayoutMath
    {
        private const double OuterSpacingEndRatio = 0.70;
        private const double OuterSpacingTransitionRows = 3.0;

        public static void GetRealizedRange(
            int itemCount,double startY,double endY,double centerY,
            double verticalOffset,double itemHeight,double fadeEnd,double cacheRows,
            out int firstIndex,out int lastIndex)
        {
            firstIndex = -1;
            lastIndex = -1;

            if (itemCount <= 0)
                return;

            double spacing = (endY - startY) / 6.0;
            if (!double.IsFinite(spacing) || spacing <= 0)
            {
                firstIndex = 0;
                lastIndex = itemCount - 1;
                return;
            }

            double baseDistance = startY + itemHeight / 2.0 - centerY - verticalOffset;
            if (!double.IsFinite(baseDistance))
            {
                firstIndex = 0;
                lastIndex = itemCount - 1;
                return;
            }

            double realizationDistance = fadeEnd + spacing * cacheRows;
            double firstCandidate = Math.Ceiling((-realizationDistance - baseDistance) / spacing);
            double lastCandidate = Math.Floor((realizationDistance - baseDistance) / spacing);

            if (lastCandidate < 0 || firstCandidate > itemCount - 1)
                return;

            firstIndex = firstCandidate <= 0 ? 0 : (int)firstCandidate;
            lastIndex = lastCandidate >= itemCount - 1 ? itemCount - 1 : (int)lastCandidate;

            if (firstIndex > lastIndex)
            {
                firstIndex = -1;
                lastIndex = -1;
            }
        }

        public static double CalculateCenterItemIndex(
            double startY,double endY,double centerY,double verticalOffset,double itemHeight)
        {
            double spacing = (endY - startY) / 6.0;
            if (!double.IsFinite(spacing) || spacing <= 0)
                return 0;

            return (centerY - startY - itemHeight / 2.0 + verticalOffset) / spacing;
        }

        public static double CompressOuterVerticalDistance(double distance,double spacing)
        {
            if (!double.IsFinite(distance) || !double.IsFinite(spacing) || spacing <= 0)
                return distance;

            double absoluteDistance = Math.Abs(distance);
            if (absoluteDistance <= spacing)
                return distance;

            double rowDistance = absoluteDistance / spacing;
            double transitionProgress = Math.Min(rowDistance - 1.0,OuterSpacingTransitionRows);
            double ratioDrop = (1.0 - OuterSpacingEndRatio) / OuterSpacingTransitionRows;

            double compressedRowDistance =
                1.0 + transitionProgress -
                0.5 * ratioDrop * transitionProgress * transitionProgress;

            double transitionEndRow = 1.0 + OuterSpacingTransitionRows;
            if (rowDistance > transitionEndRow)
            {
                compressedRowDistance +=
                    OuterSpacingEndRatio * (rowDistance - transitionEndRow);
            }

            double compressedDistance = compressedRowDistance * spacing;
            return distance < 0 ? -compressedDistance : compressedDistance;
        }

        public static double CalculateHorizontalDistance(double absoluteDistance,double pathRadius)
        {
            const double joinDistance = 280.0;
            const double continuationRadius = 1500.0;

            if (absoluteDistance <= joinDistance)
            {
                return Math.Sqrt(Math.Max(
                    0,
                    pathRadius * pathRadius - absoluteDistance * absoluteDistance));
            }

            double joinX = Math.Sqrt(Math.Max(
                0,
                pathRadius * pathRadius - joinDistance * joinDistance));

            double continuationCenterX =
                joinX - continuationRadius * joinX / pathRadius;
            double continuationCenterY =
                joinDistance - continuationRadius * joinDistance / pathRadius;
            double distanceFromContinuationCenter =
                absoluteDistance - continuationCenterY;

            double remainingRadiusSquared =
                continuationRadius * continuationRadius -
                distanceFromContinuationCenter * distanceFromContinuationCenter;

            if (remainingRadiusSquared <= 0)
                return continuationCenterX;

            return continuationCenterX + Math.Sqrt(remainingRadiusSquared);
        }
    }
}
