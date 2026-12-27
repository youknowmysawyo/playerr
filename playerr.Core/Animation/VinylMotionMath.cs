using System;

namespace playerr.Animation
{
    /// <summary>
    /// Чистая математика движения винила и обложки.
    /// Формулы соответствуют действующей покадровой реализации.
    /// </summary>
    public static class VinylMotionMath
    {
        public static double GetRotationAngleForPosition(double x,double rollRadius)
        {
            return x * 180.0 / (Math.PI * rollRadius);
        }

        public static double GetReverseBrakeDisplacementFactor(double u)
        {
            return u - (u * u * u) + (0.5 * u * u * u * u);
        }

        public static double GetReverseBrakeVelocityFactor(double u)
        {
            return 1.0 - 3.0 * u * u + 2.0 * u * u * u;
        }

        public static double GetSmoothStep(double progress)
        {
            return progress * progress * (3.0 - 2.0 * progress);
        }

        public static double GetSmoothStepDerivative(double progress)
        {
            return 6.0 * progress * (1.0 - progress);
        }

        public static double GetVinylEase(double progress,bool opening)
        {
            if (opening)
            {
                double t = progress;
                return t * t * (6.0 - 8.0 * t + 3.0 * t * t);
            }

            double u = 1.0 - progress;
            return 1.0 - u * u * (6.0 - 8.0 * u + 3.0 * u * u);
        }

        public static double GetVinylEaseDerivative(double progress,bool opening)
        {
            return opening
                ? 12.0 * progress * (1.0 - progress) * (1.0 - progress)
                : 12.0 * (1.0 - progress) * progress * progress;
        }

        public static double GetCoverEase(double progress,bool opening)
        {
            return opening
                ? progress * progress * progress * progress * progress *
                  (126.0 - 420.0 * progress +
                   540.0 * progress * progress -
                   315.0 * progress * progress * progress +
                   70.0 * progress * progress * progress * progress)
                : 1.0 - Math.Pow(1.0 - progress, 4.0);
        }

        public static double GetCoverEaseDerivative(double progress,bool opening)
        {
            return opening
                ? 630.0 * progress * progress * progress * progress *
                  (1.0 - progress) * (1.0 - progress) *
                  (1.0 - progress) * (1.0 - progress)
                : 4.0 * Math.Pow(1.0 - progress, 3.0);
        }
    }
}
