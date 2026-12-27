using System;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using playerr.Animation;
using Windows.Foundation;

namespace playerr.WinUI;

public sealed partial class MainWindow
{
    private const double VinylTravelDistance = 900.0;
    private const double VinylRollRadius = 750.0;
    private const double VinylMotionDuration = 0.95;
    private const double VinylReverseReturnDuration = 0.62;
    private const double CoverMotionOpenDelayRatio = 0.28421052631578947;
    private const double CoverMotionCloseDelayRatio = 0.10;
    private const double CoverMotionOpenDuration =
        VinylMotionDuration * (1.0 - CoverMotionCloseDelayRatio);

    private const double LeftRevealCoverGap = 24.0;
    private const double LeftRevealDwellDelay = 0.18;
    private const double CloseDelay = 0.05;

    private DispatcherQueueTimer? _leftRevealTimer;
    private DispatcherQueueTimer? _closeVinylTimer;

    private bool _leftRevealPending;
    private bool _closeVinylPending;
    private bool _closeRequestedAfterScroll;
    private bool _isVinylOpen;
    private bool _isVinylClosing;
    private bool _isVinylAnimating;

    private bool _vinylMotionRunning;
    private bool _vinylReverseBrakePhase;
    private bool _vinylReverseReturnPhase;
    private bool _vinylMotionOpening;

    private bool _renderingSubscribed;

    private DateTime _vinylMotionStartTime;
    private DateTime _coverMotionStartTime;
    private DateTime _vinylReverseBrakeStartTime;

    private double _vinylMotionDuration;
    private double _coverMotionDuration;

    private double _vinylStartX;
    private double _vinylTargetX;
    private double _vinylStartAngle;
    private double _vinylTargetAngle;
    private double _coverStartX;
    private double _coverTargetX;
    private double _coverStartProgress;

    private double _vinylReverseBrakeDuration;
    private double _vinylReverseBrakeStartX;
    private double _vinylReverseBrakeStartVelocity;
    private double _coverReverseBrakeStartX;
    private double _coverReverseBrakeStartVelocity;

    private Point _lastPointerPosition;

    private void InitializeVinylInteraction()
    {
        DispatcherQueue dispatcherQueue =
            DispatcherQueue.GetForCurrentThread();

        _leftRevealTimer = dispatcherQueue.CreateTimer();
        _leftRevealTimer.Interval = TimeSpan.FromSeconds(LeftRevealDwellDelay);
        _leftRevealTimer.IsRepeating = false;
        _leftRevealTimer.Tick += LeftRevealTimer_Tick;

        _closeVinylTimer = dispatcherQueue.CreateTimer();
        _closeVinylTimer.Interval = TimeSpan.FromSeconds(CloseDelay);
        _closeVinylTimer.IsRepeating = false;
        _closeVinylTimer.Tick += CloseVinylTimer_Tick;

        VinylTransform.X = -VinylTravelDistance;
        VinylRotation.Angle =
            VinylMotionMath.GetRotationAngleForPosition(
                -VinylTravelDistance,
                VinylRollRadius);

        CoverTransform.X = 0;
    }

    private void RootGrid_PointerMoved(
        object sender,
        PointerRoutedEventArgs e)
    {
        RootPointerMoved(e.GetCurrentPoint(RootGrid).Position);

        // Среднее перетаскивание удерживает пластинку открытой,
        // даже если курсор временно выходит за её правую границу.
        if (_isMiddleDragScrolling)
        {
            _leftRevealTimer?.Stop();
            _closeVinylTimer?.Stop();
            _leftRevealPending = false;
            _closeVinylPending = false;
            _closeRequestedAfterScroll = false;
            return;
        }

        double x = _lastPointerPosition.X;
        double y = _lastPointerPosition.Y;

        bool insideLeftReveal =
            x >= 0 &&
            x <= 180.0 - LeftRevealCoverGap &&
            y >= 0 &&
            y < Math.Max(0, RootGrid.ActualHeight - 90.0);

        if (insideLeftReveal)
        {
            _closeVinylTimer?.Stop();
            _closeVinylPending = false;
            _closeRequestedAfterScroll = false;

            if (_isVinylClosing)
            {
                _leftRevealTimer?.Stop();
                _leftRevealPending = false;
                OpenVinyl();
            }
            else if (!_isVinylOpen &&
                     !_isVinylAnimating &&
                     !_leftRevealPending)
            {
                _leftRevealPending = true;
                _leftRevealTimer?.Start();
            }

            return;
        }

        _leftRevealTimer?.Stop();
        _leftRevealPending = false;

        // Исходная геометрия панели: её правая граница находится
        // примерно на 650 DIP от левого края окна.
        if (x <= 650.0)
        {
            _closeVinylTimer?.Stop();
            _closeVinylPending = false;
            _closeRequestedAfterScroll = false;
        }
        else if (_isVinylOpen && !_isVinylClosing && !_isVinylAnimating)
        {
            if (!_closeVinylPending)
            {
                _closeVinylPending = true;
                _closeVinylTimer?.Start();
            }
        }
    }

    private void RootGrid_PointerExited(
        object sender,
        PointerRoutedEventArgs e)
    {
        RootPointerExited();
    }

    private void LeftRevealTimer_Tick(
        DispatcherQueueTimer sender,
        object args)
    {
        sender.Stop();
        _leftRevealPending = false;

        if (_lastPointerPosition.X <= 180.0 - LeftRevealCoverGap &&
            _lastPointerPosition.Y >= 0 &&
            _lastPointerPosition.Y < Math.Max(0, RootGrid.ActualHeight - 90.0) &&
            !_isVinylOpen &&
            !_isVinylAnimating)
        {
            OpenVinyl();
        }
    }

    private void CloseVinylTimer_Tick(
        DispatcherQueueTimer sender,
        object args)
    {
        sender.Stop();
        _closeVinylPending = false;

        if (_lastPointerPosition.X > 650.0 &&
            _isVinylOpen &&
            !_isVinylClosing &&
            !_isVinylAnimating)
        {
            CloseVinyl();
        }
    }

    private void UpdateVinylPointerState(Point position)
    {
        RootPointerMoved(position);
    }

    private void HandleRootPointerExited()
    {
        RootPointerExited();
    }

    private void StopVinylInteraction()
    {
        _leftRevealTimer?.Stop();
        _closeVinylTimer?.Stop();
        StopVinylMotion();
        StopScrolling();
    }

    private void RootPointerMoved(Point position)
    {
        _lastPointerPosition = position;

        if (_isMiddleDragScrolling)
        {
            _leftRevealTimer?.Stop();
            _closeVinylTimer?.Stop();
            _leftRevealPending = false;
            _closeVinylPending = false;
            _closeRequestedAfterScroll = false;
            return;
        }

        double x = position.X;
        double y = position.Y;

        bool insideLeftReveal =
            x >= 0 &&
            x <= 180.0 - LeftRevealCoverGap &&
            y >= 0 &&
            y < Math.Max(0, RootGrid.ActualHeight - 90.0);

        if (insideLeftReveal)
        {
            _closeVinylTimer?.Stop();
            _closeVinylPending = false;
            _closeRequestedAfterScroll = false;

            if (_isVinylClosing)
            {
                _leftRevealTimer?.Stop();
                _leftRevealPending = false;
                OpenVinyl();
            }
            else if (!_isVinylOpen &&
                     !_isVinylAnimating &&
                     !_leftRevealPending)
            {
                _leftRevealPending = true;
                _leftRevealTimer?.Start();
            }

            return;
        }

        _leftRevealTimer?.Stop();
        _leftRevealPending = false;

        if (x <= 650.0)
        {
            _closeVinylTimer?.Stop();
            _closeVinylPending = false;
            _closeRequestedAfterScroll = false;
        }
        else if (_isVinylOpen && !_isVinylClosing && !_isVinylAnimating)
        {
            if (!_closeVinylPending)
            {
                _closeVinylPending = true;
                _closeVinylTimer?.Start();
            }
        }
    }

    private void RootPointerExited()
    {
        if (_isMiddleDragScrolling)
            return;

        _leftRevealTimer?.Stop();
        _leftRevealPending = false;

        if (_isVinylOpen && !_isVinylClosing && !_isVinylAnimating)
        {
            _closeVinylPending = true;
            _closeVinylTimer?.Start();
        }
    }

    private void MainCoverButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        OpenVinyl();
    }

    private void VinylCenterButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_isVinylOpen || _isVinylAnimating)
            CloseVinyl();
        else
            OpenVinyl();
    }

    private void ToggleVinyl()
    {
        if (_isVinylOpen || (_isVinylAnimating && _vinylMotionOpening))
            CloseVinyl();
        else
            OpenVinyl();
    }

    private void OpenVinyl()
    {
        _leftRevealTimer?.Stop();
        _closeVinylTimer?.Stop();
        _leftRevealPending = false;
        _closeVinylPending = false;

        if (_isVinylOpen && !_isVinylClosing)
            return;

        bool reverseFromActiveMotion =
            _isVinylClosing && _vinylMotionRunning;

        _isVinylClosing = false;
        _isVinylAnimating = true;

        StartVinylMotion(
            opening: true,
            reverseFromActiveMotion);
    }

    private void CloseVinyl()
    {
        if ((!_isVinylOpen && !_isVinylAnimating) || _isVinylClosing)
            return;

        // Не обрываем инерцию: сначала завершается текущий scroll pass,
        // затем запускается закрытие пластинки.
        if (_renderingScrollActive)
        {
            _closeRequestedAfterScroll = true;
            return;
        }

        _closeRequestedAfterScroll = false;

        bool reverseFromActiveMotion =
            _vinylMotionRunning && _vinylMotionOpening;

        _isVinylClosing = true;
        _isVinylAnimating = true;

        StartVinylMotion(
            opening: false,
            reverseFromActiveMotion);
    }

    private void StartVinylMotion(
        bool opening,
        bool reverseFromActiveMotion)
    {
        double currentX = VinylTransform.X;
        double currentAngle = VinylRotation.Angle;
        double currentCoverX = CoverTransform.X;

        double inheritedVinylVelocity = 0;
        double inheritedCoverVelocity = 0;

        bool wasRunning = _vinylMotionRunning;

        if (reverseFromActiveMotion && wasRunning)
        {
            GetCurrentVinylMotionVelocities(
                out inheritedVinylVelocity,
                out inheritedCoverVelocity);
        }

        StopVinylMotion();

        double targetX = opening ? 0 : -VinylTravelDistance;
        double targetAngle =
            VinylMotionMath.GetRotationAngleForPosition(
                targetX,
                VinylRollRadius);

        _vinylMotionOpening = opening;
        _vinylMotionDuration = VinylMotionDuration;
        _vinylMotionStartTime = DateTime.UtcNow;

        _vinylStartX = currentX;
        _vinylTargetX = targetX;
        _vinylStartAngle = currentAngle;
        _vinylTargetAngle = targetAngle;
        _coverStartX = currentCoverX;
        _coverTargetX = opening ? -65.0 : 0.0;

        _coverStartProgress =
            reverseFromActiveMotion
                ? 0.0
                : opening
                    ? CoverMotionOpenDelayRatio
                    : CoverMotionCloseDelayRatio;

        _coverMotionStartTime =
            _vinylMotionStartTime.AddSeconds(
                _vinylMotionDuration * _coverStartProgress);

        _coverMotionDuration = opening
            ? CoverMotionOpenDuration
            : _vinylMotionDuration * (1.0 - _coverStartProgress);

        _vinylReverseBrakePhase = reverseFromActiveMotion && wasRunning;
        _vinylReverseReturnPhase = false;

        if (_vinylReverseBrakePhase)
        {
            _vinylReverseBrakeStartTime = DateTime.UtcNow;
            _vinylReverseBrakeStartX = currentX;
            _vinylReverseBrakeStartVelocity = inheritedVinylVelocity;
            _coverReverseBrakeStartX = currentCoverX;
            _coverReverseBrakeStartVelocity = inheritedCoverVelocity;

            double strongestVelocity = Math.Max(
                Math.Abs(inheritedVinylVelocity),
                Math.Abs(inheritedCoverVelocity));

            _vinylReverseBrakeDuration = Math.Max(
                0.07,
                Math.Min(0.22, strongestVelocity / 7000.0));

            if (Math.Abs(inheritedVinylVelocity) > 0.5)
            {
                double remainingVinylTravel = inheritedVinylVelocity < 0
                    ? Math.Max(0, currentX + VinylTravelDistance)
                    : Math.Max(0, -currentX);

                double maximumBrakeDuration =
                    2.0 * remainingVinylTravel /
                    Math.Abs(inheritedVinylVelocity);

                if (maximumBrakeDuration > 0)
                {
                    _vinylReverseBrakeDuration = Math.Min(
                        _vinylReverseBrakeDuration,
                        Math.Max(0.045, maximumBrakeDuration));
                }
            }

            if (Math.Abs(inheritedCoverVelocity) > 0.5)
            {
                double remainingCoverTravel = inheritedCoverVelocity < 0
                    ? Math.Max(0, currentCoverX + 65.0)
                    : Math.Max(0, -currentCoverX);

                double maximumCoverBrakeDuration =
                    2.0 * remainingCoverTravel /
                    Math.Abs(inheritedCoverVelocity);

                if (maximumCoverBrakeDuration > 0)
                {
                    _vinylReverseBrakeDuration = Math.Min(
                        _vinylReverseBrakeDuration,
                        Math.Max(0.045, maximumCoverBrakeDuration));
                }
            }
        }

        _vinylMotionRunning = true;
        EnsureRenderingSubscription();
    }

    private void GetCurrentVinylMotionVelocities(
        out double vinylVelocity,
        out double coverVelocity)
    {
        vinylVelocity = 0;
        coverVelocity = 0;

        if (!_vinylMotionRunning)
            return;

        if (_vinylReverseBrakePhase)
        {
            double u = Math.Clamp(
                (DateTime.UtcNow - _vinylReverseBrakeStartTime).TotalSeconds /
                Math.Max(0.001, _vinylReverseBrakeDuration),
                0.0,
                1.0);

            double factor =
                VinylMotionMath.GetReverseBrakeVelocityFactor(u);

            vinylVelocity = _vinylReverseBrakeStartVelocity * factor;
            coverVelocity = _coverReverseBrakeStartVelocity * factor;
            return;
        }

        double elapsed =
            (DateTime.UtcNow - _vinylMotionStartTime).TotalSeconds;

        double progress = Math.Clamp(
            elapsed / Math.Max(0.001, _vinylMotionDuration),
            0.0,
            1.0);

        if (_vinylReverseReturnPhase)
        {
            double derivative =
                VinylMotionMath.GetSmoothStepDerivative(progress) /
                Math.Max(0.001, _vinylMotionDuration);

            vinylVelocity =
                (_vinylTargetX - _vinylStartX) * derivative;

            coverVelocity =
                (_coverTargetX - _coverStartX) * derivative;

            return;
        }

        double vinylEaseDerivative =
            VinylMotionMath.GetVinylEaseDerivative(
                progress,
                _vinylMotionOpening);

        vinylVelocity =
            (_vinylTargetX - _vinylStartX) *
            vinylEaseDerivative /
            Math.Max(0.001, _vinylMotionDuration);

        double coverElapsed =
            (DateTime.UtcNow - _coverMotionStartTime).TotalSeconds;

        double coverProgress = Math.Clamp(
            coverElapsed / Math.Max(0.001, _coverMotionDuration),
            0.0,
            1.0);

        double coverEaseDerivative =
            VinylMotionMath.GetCoverEaseDerivative(
                coverProgress,
                _vinylMotionOpening);

        coverVelocity =
            (_coverTargetX - _coverStartX) *
            coverEaseDerivative /
            Math.Max(0.001, _coverMotionDuration);
    }

    private void EnsureRenderingSubscription()
    {
        if (_renderingSubscribed)
            return;

        _renderingSubscribed = true;
        CompositionTarget.Rendering += MainWindow_Rendering;
    }

    private void TryStopRenderingSubscription()
    {
        if (_vinylMotionRunning || _renderingScrollActive)
            return;

        if (!_renderingSubscribed)
            return;

        _renderingSubscribed = false;
        CompositionTarget.Rendering -= MainWindow_Rendering;
    }

    private void StopVinylMotion()
    {
        _vinylMotionRunning = false;
        _vinylReverseBrakePhase = false;
        _vinylReverseReturnPhase = false;
        TryStopRenderingSubscription();
    }

    private void MainWindow_Rendering(
        object? sender,
        object args)
    {
        if (_vinylMotionRunning)
            UpdateVinylMotionFrame();

        if (_renderingScrollActive)
            Scroll_Rendering();

        VinylCenterRotation.Angle =
            VinylRotation.Angle + VinylSpinRotation.Angle;

        TryStopRenderingSubscription();
    }

    private void UpdateVinylMotionFrame()
    {
        if (!_vinylMotionRunning)
            return;

        if (_vinylReverseBrakePhase)
        {
            double brakeElapsed =
                (DateTime.UtcNow - _vinylReverseBrakeStartTime).TotalSeconds;

            double u = Math.Clamp(
                brakeElapsed / _vinylReverseBrakeDuration,
                0.0,
                1.0);

            double displacementFactor =
                VinylMotionMath.GetReverseBrakeDisplacementFactor(u);

            VinylTransform.X =
                _vinylReverseBrakeStartX +
                _vinylReverseBrakeStartVelocity *
                _vinylReverseBrakeDuration * displacementFactor;

            CoverTransform.X =
                _coverReverseBrakeStartX +
                _coverReverseBrakeStartVelocity *
                _vinylReverseBrakeDuration * displacementFactor;

            VinylRotation.Angle =
                VinylMotionMath.GetRotationAngleForPosition(
                    VinylTransform.X,
                    VinylRollRadius);

            if (u >= 1.0)
            {
                _vinylReverseBrakePhase = false;
                _vinylReverseReturnPhase = true;
                _vinylMotionStartTime = DateTime.UtcNow;
                _vinylMotionDuration = VinylReverseReturnDuration;

                _vinylStartX = VinylTransform.X;
                _vinylStartAngle = VinylRotation.Angle;
                _coverStartX = CoverTransform.X;

                _vinylTargetX = _vinylMotionOpening
                    ? 0
                    : -VinylTravelDistance;

                _vinylTargetAngle =
                    VinylMotionMath.GetRotationAngleForPosition(
                        _vinylTargetX,
                        VinylRollRadius);

                _coverTargetX = _vinylMotionOpening ? -65.0 : 0.0;
            }

            return;
        }

        if (_vinylReverseReturnPhase)
        {
            double returnElapsed =
                (DateTime.UtcNow - _vinylMotionStartTime).TotalSeconds;

            double p = Math.Clamp(
                returnElapsed / _vinylMotionDuration,
                0.0,
                1.0);

            double easedReturn = VinylMotionMath.GetSmoothStep(p);

            VinylTransform.X =
                _vinylStartX +
                (_vinylTargetX - _vinylStartX) * easedReturn;

            VinylRotation.Angle =
                _vinylStartAngle +
                (_vinylTargetAngle - _vinylStartAngle) * easedReturn;

            CoverTransform.X =
                _coverStartX +
                (_coverTargetX - _coverStartX) * easedReturn;

            if (p >= 1.0)
            {
                VinylTransform.X = _vinylTargetX;
                VinylRotation.Angle = _vinylTargetAngle;
                CoverTransform.X = _coverTargetX;
                CompleteVinylMotion();
            }

            return;
        }

        double elapsed =
            (DateTime.UtcNow - _vinylMotionStartTime).TotalSeconds;

        double rawProgress = Math.Clamp(
            elapsed / _vinylMotionDuration,
            0.0,
            1.0);

        double easedProgress =
            VinylMotionMath.GetVinylEase(
                rawProgress,
                _vinylMotionOpening);

        VinylTransform.X =
            _vinylStartX +
            (_vinylTargetX - _vinylStartX) * easedProgress;

        VinylRotation.Angle =
            _vinylStartAngle +
            (_vinylTargetAngle - _vinylStartAngle) * easedProgress;

        double coverElapsed =
            (DateTime.UtcNow - _coverMotionStartTime).TotalSeconds;

        double coverProgress = Math.Clamp(
            coverElapsed / Math.Max(0.001, _coverMotionDuration),
            0.0,
            1.0);

        double coverEased =
            VinylMotionMath.GetCoverEase(
                coverProgress,
                _vinylMotionOpening);

        CoverTransform.X =
            _coverStartX +
            (_coverTargetX - _coverStartX) * coverEased;

        if (rawProgress >= 1.0)
        {
            VinylTransform.X = _vinylTargetX;
            VinylRotation.Angle = _vinylTargetAngle;
        }

        if (rawProgress >= 1.0 && coverProgress >= 1.0)
        {
            CoverTransform.X = _coverTargetX;
            CompleteVinylMotion();
        }
    }

    private void CompleteVinylMotion()
    {
        StopVinylMotion();

        _isVinylAnimating = false;
        _isVinylOpen = _vinylMotionOpening;
        _isVinylClosing = false;

        if (_isVinylOpen && _lastPointerPosition.X > 650.0)
        {
            _closeVinylPending = true;
            _closeVinylTimer?.Start();
        }
    }

    private void MainWindow_Closed(
        object sender,
        WindowEventArgs args)
    {
        _leftRevealTimer?.Stop();
        _closeVinylTimer?.Stop();
        _closeRequestedAfterScroll = false;

        StopVinylMotion();
        StopScrolling();
        DisposePlayback();
    }
}
