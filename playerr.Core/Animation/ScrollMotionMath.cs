using System;

namespace playerr.Animation
{
    /// <summary>Чистые математические операции инерционной прокрутки.</summary>
    public static class ScrollMotionMath
    {
        public static double SmoothStep(double progress)
        {
            return progress * progress * (3.0 - 2.0 * progress);
        }

        public static double IntegrateVelocity(double velocity,double acceleration,double deltaTime)
        {
            return velocity + acceleration * deltaTime;
        }

        public static double IntegratePosition(double position,double velocity,double deltaTime)
        {
            return position + velocity * deltaTime;
        }

        public static double ApplyExponentialResponse(
            double currentValue,
            double targetValue,
            double deltaTime,
            double responseSeconds)
        {
            double blend = 1.0 - Math.Exp(
                -deltaTime / responseSeconds);

            return currentValue +
                   (targetValue - currentValue) * blend;
        }

        public static double ApplyExponentialFriction(double velocity,double friction,double deltaTime)
        {
            return velocity * Math.Exp(-friction * deltaTime);
        }

        public static double CalculateVinylSpinAngle(double currentAngle,double offsetDelta,double pathRadius)
        {
            return (currentAngle - offsetDelta * 180.0 / (Math.PI * pathRadius)) % 360.0;
        }
    }
}
