using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using playerr.Animation;
using Windows.Foundation;

namespace playerr.WinUI;

public sealed partial class MainWindow
{
    private struct ScrollImpulseRamp
    {
        public double Impulse;
        public double ElapsedSeconds;
    }

    private readonly List<ScrollImpulseRamp> _scrollImpulseRamps = new();

    private bool _isMiddleDragScrolling;
    private uint _middleDragPointerId;
    private Point _middleDragStartPosition;
    private double _middleDragTargetVelocity;
    private double _middleDragMaximumVelocity;

    private bool _renderingScrollActive;
    private double _vinylSpinAngle;
    private bool _isSnapping;
    private bool _boundarySpringTriggered;

    private double _scrollVelocity;
    private double _snapTarget;
    private double _scrollPendingImpulse;

    private long _lastScrollTimestamp;
    private long _lastWheelTimestamp;

    private const double ScrollFriction = 4.5;
    private const double ScrollMaxSpeed = 14.0;
    private const double ScrollImpulse = 5.0;
    private const double SpringStrength = 105.0;
    // Critical damping for SpringStrength=105: 2 * sqrt(105) ~= 20.49.
    // Prevents a visible rebound when returning from the list boundaries.
    private const double SpringDamping = 20.5;
    private const double MaxOverscroll = 55.0;

    private const double SnapIdleDelay = 0.18;
    private const double SnapStartSpeed = 35.0;
    private const double SnapStrength = 24.0;
    private const double SnapDamping = 10.0;
    private const double BoundaryWheelPause = 0.30;

    private const double ScrollStartImpulseRampDuration = 0.14;
    private const double MiddleDragFullSpeedDistance = 300.0;
    private const double MiddleDragMaximumSpeedFactor = 1.15;
    private const double MiddleDragVelocityResponseSeconds = 0.12;

    private double GetScrollMaximumOffset()
    {
        return _arcTrackLayout.GetMaximumOffset(Tracks.Count);
    }

    private void StartScrolling()
    {
        if (_renderingScrollActive)
            return;

        // WinUI 3 can throttle CompositionTarget.Rendering to 32/64 FPS
        // when its compositor-clock wait falls back to Sleep on a coarse timer.
        // Request 1 ms resolution only while the frame-driven scroll is active.
        BeginRenderingTimerResolution();

        _scrollDiagnostics.RecordTimerResolutionAction(
            "timeBeginPeriod",
            LastTimeBeginPeriodResult,
            RenderingTimerResolutionRequested);

        _lastScrollTimestamp = Stopwatch.GetTimestamp();
        _renderingScrollActive = true;

        CompositionTarget.Rendering += Scroll_Rendering;
    }

    private void StopScrolling()
    {
        if (_isMiddleDragScrolling)
            EndMiddleDragScrolling();

        _renderingScrollActive = false;
        _scrollVelocity = 0;
        _scrollImpulseRamps.Clear();
        _scrollPendingImpulse = 0;
        _isSnapping = false;

        bool closeAfterScroll = _closeRequestedAfterScroll;
        _closeRequestedAfterScroll = false;

        CompositionTarget.Rendering -= Scroll_Rendering;
        EndRenderingTimerResolution();

        _scrollDiagnostics.RecordTimerResolutionAction(
            "timeEndPeriod",
            LastTimeEndPeriodResult,
            RenderingTimerResolutionRequested);

        if (closeAfterScroll &&
            _isVinylOpen &&
            !_isVinylClosing &&
            !_isVinylAnimating)
        {
            CloseVinyl();
        }
    }

    private void VinylPanel_PointerWheelChanged(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (!_isVinylOpen ||
            _isVinylClosing ||
            _isVinylAnimating ||
            _isMiddleDragScrolling)
        {
            e.Handled = true;
            return;
        }

        double steps =
            e.GetCurrentPoint(VinylPanel).Properties.MouseWheelDelta / 120.0;

        if (steps == 0)
            return;

        long nowTimestamp = Stopwatch.GetTimestamp();

        double interval = _lastWheelTimestamp == 0
            ? 250.0
            : Stopwatch.GetElapsedTime(
                _lastWheelTimestamp,
                nowTimestamp).TotalMilliseconds;

        if (interval >= BoundaryWheelPause * 1000.0)
            _boundarySpringTriggered = false;

        _lastWheelTimestamp = nowTimestamp;

        double minOffset = 0;
        double maxOffset = GetScrollMaximumOffset();
        double position = _arcTrackLayout.VerticalOffset;

        bool pushingPastStart = position <= minOffset + 1.0 && steps > 0;
        bool pushingPastEnd = position >= maxOffset - 1.0 && steps < 0;

        if (pushingPastStart || pushingPastEnd)
        {
            if (_boundarySpringTriggered)
            {
                e.Handled = true;
                return;
            }

            _boundarySpringTriggered = true;
        }
        else
        {
            _boundarySpringTriggered = false;
        }

        double speedFactor =
            1.0 + Math.Max(
                0,
                Math.Min(
                    1.3,
                    (160.0 - interval) / 160.0 * 1.3));

        double spacing = _arcTrackLayout.TrackSpacing;

        _isSnapping = false;

        double impulse =
            -steps * spacing * ScrollImpulse * speedFactor;

        _scrollDiagnostics.RecordWheelInput(
            steps,
            interval,
            speedFactor,
            impulse,
            position,
            _scrollVelocity,
            _scrollImpulseRamps.Count);

        double maximumVelocity =
            spacing * ScrollMaxSpeed;

        AddScrollImpulse(impulse, maximumVelocity);
        StartScrolling();

        e.Handled = true;
    }

    private void AddScrollImpulse(
        double impulse,
        double maximumVelocity)
    {
        double currentAndPending =
            _scrollVelocity + _scrollPendingImpulse;

        double limitedTarget =
            Math.Max(
                -maximumVelocity,
                Math.Min(
                    maximumVelocity,
                    currentAndPending + impulse));

        double acceptedImpulse = limitedTarget - currentAndPending;

        if (Math.Abs(acceptedImpulse) < 0.0001)
            return;

        if (!_renderingScrollActive || _scrollImpulseRamps.Count > 0)
        {
            _scrollImpulseRamps.Add(
                new ScrollImpulseRamp
                {
                    Impulse = acceptedImpulse,
                    ElapsedSeconds = 0.0
                });

            _scrollPendingImpulse += acceptedImpulse;
            return;
        }

        _scrollVelocity += acceptedImpulse;
    }

    private void ApplyScrollImpulseRamps(double deltaTime)
    {
        for (int i = 0; i < _scrollImpulseRamps.Count;)
        {
            ScrollImpulseRamp ramp = _scrollImpulseRamps[i];

            double previousProgress =
                Math.Clamp(
                    ramp.ElapsedSeconds / ScrollStartImpulseRampDuration,
                    0.0,
                    1.0);

            double nextElapsed =
                Math.Min(
                    ScrollStartImpulseRampDuration,
                    ramp.ElapsedSeconds + deltaTime);

            double nextProgress =
                nextElapsed / ScrollStartImpulseRampDuration;

            double previousEasedProgress =
                ScrollMotionMath.SmoothStep(previousProgress);

            double nextEasedProgress =
                ScrollMotionMath.SmoothStep(nextProgress);

            double releasedImpulse =
                ramp.Impulse *
                (nextEasedProgress - previousEasedProgress);

            _scrollVelocity += releasedImpulse;
            _scrollPendingImpulse -= releasedImpulse;
            ramp.ElapsedSeconds = nextElapsed;

            if (nextElapsed >= ScrollStartImpulseRampDuration)
                _scrollImpulseRamps.RemoveAt(i);
            else
            {
                _scrollImpulseRamps[i] = ramp;
                i++;
            }
        }

        if (_scrollImpulseRamps.Count == 0)
            _scrollPendingImpulse = 0.0;
    }

    private void VinylPanel_PointerPressed(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(VinylPanel).Properties.IsMiddleButtonPressed == false ||
            !_isVinylOpen ||
            _isVinylClosing ||
            _isVinylAnimating)
        {
            return;
        }

        if (!VinylPanel.CapturePointer(e.Pointer))
            return;

        _middleDragPointerId = e.Pointer.PointerId;
        _middleDragStartPosition =
            e.GetCurrentPoint(VinylPanel).Position;

        _middleDragMaximumVelocity =
            _arcTrackLayout.TrackSpacing *
            ScrollMaxSpeed *
            MiddleDragMaximumSpeedFactor;

        _middleDragTargetVelocity = 0;
        _isMiddleDragScrolling = true;
        _isSnapping = false;

        _scrollDiagnostics.RecordPointerEvent(
            "MIDDLE_DRAG_START",
            _middleDragStartPosition,
            _scrollVelocity,
            _middleDragTargetVelocity);

        _scrollImpulseRamps.Clear();
        _scrollPendingImpulse = 0;
        _lastWheelTimestamp = Stopwatch.GetTimestamp();

        StartScrolling();
        e.Handled = true;
    }

    private void VinylPanel_PointerMoved(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (!_isMiddleDragScrolling ||
            e.Pointer.PointerId != _middleDragPointerId)
        {
            return;
        }

        if (!e.GetCurrentPoint(VinylPanel).Properties.IsMiddleButtonPressed)
        {
            EndMiddleDragScrolling();
            return;
        }

        UpdateMiddleDragTargetVelocity(
            e.GetCurrentPoint(VinylPanel).Position);

        e.Handled = true;
    }

    private void VinylPanel_PointerReleased(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (!_isMiddleDragScrolling ||
            e.Pointer.PointerId != _middleDragPointerId)
        {
            return;
        }

        UpdateMiddleDragTargetVelocity(
            e.GetCurrentPoint(VinylPanel).Position);

        EndMiddleDragScrolling();
        e.Handled = true;
    }

    private void VinylPanel_PointerCaptureLost(
        object sender,
        PointerRoutedEventArgs e)
    {
        EndMiddleDragScrolling();
    }

    private void UpdateMiddleDragTargetVelocity(Point pointerPosition)
    {
        double verticalDistance =
            pointerPosition.Y - _middleDragStartPosition.Y;

        double normalizedDistance =
            Math.Clamp(
                verticalDistance / MiddleDragFullSpeedDistance,
                -1.0,
                1.0);

        _middleDragTargetVelocity =
            normalizedDistance * _middleDragMaximumVelocity;

        _scrollDiagnostics.RecordPointerEvent(
            "MIDDLE_DRAG_MOVE",
            pointerPosition,
            _scrollVelocity,
            _middleDragTargetVelocity);
    }

    private void UpdateMiddleDragVelocity(double deltaTime)
    {
        if (!_isMiddleDragScrolling)
            return;

        _scrollVelocity =
            ScrollMotionMath.ApplyExponentialResponse(
                _scrollVelocity,
                _middleDragTargetVelocity,
                deltaTime,
                MiddleDragVelocityResponseSeconds);

        _scrollVelocity = Math.Clamp(
            _scrollVelocity,
            -_middleDragMaximumVelocity,
            _middleDragMaximumVelocity);
    }

    private void EndMiddleDragScrolling()
    {
        if (!_isMiddleDragScrolling)
            return;

        _isMiddleDragScrolling = false;

        _scrollDiagnostics.RecordPointerEvent(
            "MIDDLE_DRAG_END",
            _middleDragStartPosition,
            _scrollVelocity,
            _middleDragTargetVelocity);

        _middleDragTargetVelocity = 0;
        _middleDragMaximumVelocity = 0;
        _lastWheelTimestamp = Stopwatch.GetTimestamp();
        _isSnapping = false;
    }

    private void SetScrollPosition(double newPosition)
    {
        double previousPosition = _arcTrackLayout.VerticalOffset;
        _arcTrackLayout.VerticalOffset = newPosition;

        if (!_isVinylOpen || _isVinylAnimating)
            return;

        double offsetDelta = newPosition - previousPosition;

        if (Math.Abs(offsetDelta) < 0.000001)
            return;

        _vinylSpinAngle =
            ScrollMotionMath.CalculateVinylSpinAngle(
                _vinylSpinAngle,
                offsetDelta,
                _arcTrackLayout.TrackPathRadiusValue);

        _arcTrackLayout.SetSpinAngle(_vinylSpinAngle);
    }

    private void Scroll_Rendering(object sender, object args)
    {
        if (!_scrollDiagnostics.IsCapturing)
        {
            Scroll_RenderingCore(sender, args);
            return;
        }

        long frameStarted = Stopwatch.GetTimestamp();

        double rawDeltaMilliseconds = _lastScrollTimestamp == 0
            ? 0.0
            : Stopwatch.GetElapsedTime(
                _lastScrollTimestamp,
                frameStarted).TotalMilliseconds;

        double positionBefore = _arcTrackLayout.VerticalOffset;
        double maxOffset = GetScrollMaximumOffset();

        bool outsideBounds =
            positionBefore < 0.0 ||
            positionBefore > maxOffset;

        _scrollDiagnostics.BeginRenderingFrame(
            frameStarted,
            rawDeltaMilliseconds,
            positionBefore,
            _scrollVelocity,
            _snapTarget,
            _isSnapping,
            _isMiddleDragScrolling,
            outsideBounds,
            _scrollImpulseRamps.Count,
            RenderingTimerResolutionRequested);

        try
        {
            Scroll_RenderingCore(sender, args);
        }
        finally
        {
            _scrollDiagnostics.EndRenderingFrame(
                frameStarted,
                Stopwatch.GetTimestamp(),
                _arcTrackLayout.VerticalOffset,
                _scrollVelocity,
                _snapTarget,
                _isSnapping,
                _isMiddleDragScrolling,
                RenderingTimerResolutionRequested);
        }
    }

    private void Scroll_RenderingCore(object sender, object args)
    {
        if (!_renderingScrollActive)
            return;

        if (!_isVinylOpen ||
            _isVinylClosing ||
            _isVinylAnimating)
        {
            StopScrolling();
            return;
        }

        long nowTimestamp = Stopwatch.GetTimestamp();

        double deltaTime =
            _lastScrollTimestamp == 0
                ? 1.0 / 60.0
                : Stopwatch.GetElapsedTime(
                    _lastScrollTimestamp,
                    nowTimestamp).TotalSeconds;

        _lastScrollTimestamp = nowTimestamp;

        deltaTime = Math.Max(
            0.001,
            Math.Min(deltaTime, 0.04));

        ApplyScrollImpulseRamps(deltaTime);
        UpdateMiddleDragVelocity(deltaTime);

        double minOffset = 0;
        double maxOffset = GetScrollMaximumOffset();

        double position = _arcTrackLayout.VerticalOffset;
        double spacing = _arcTrackLayout.TrackSpacing;

        double nearestBoundary =
            position < minOffset ? minOffset :
            position > maxOffset ? maxOffset :
            double.NaN;

        bool outsideBounds = !double.IsNaN(nearestBoundary);
        double newPosition;

        if (outsideBounds)
        {
            double displacement = position - nearestBoundary;

            double acceleration =
                -displacement * SpringStrength -
                _scrollVelocity * SpringDamping;

            _scrollVelocity =
                ScrollMotionMath.IntegrateVelocity(
                    _scrollVelocity,
                    acceleration,
                    deltaTime);

            newPosition =
                ScrollMotionMath.IntegratePosition(
                    position,
                    _scrollVelocity,
                    deltaTime);

            if (newPosition < minOffset - MaxOverscroll)
            {
                newPosition = minOffset - MaxOverscroll;
                if (_scrollVelocity < 0)
                    _scrollVelocity = 0;
            }
            else if (newPosition > maxOffset + MaxOverscroll)
            {
                newPosition = maxOffset + MaxOverscroll;
                if (_scrollVelocity > 0)
                    _scrollVelocity = 0;
            }

            if (Math.Abs(newPosition - nearestBoundary) < 0.35 &&
                Math.Abs(_scrollVelocity) < 4.0)
            {
                SetScrollPosition(nearestBoundary);

                if (_isMiddleDragScrolling)
                {
                    _scrollVelocity = 0.0;
                    return;
                }

                StopScrolling();
                return;
            }
        }
        else
        {
            if (!_isMiddleDragScrolling &&
                !_isSnapping &&
                Math.Abs(_scrollVelocity) < SnapStartSpeed &&
                (_lastWheelTimestamp == 0 ||
                 Stopwatch.GetElapsedTime(
                     _lastWheelTimestamp,
                     nowTimestamp).TotalSeconds >= SnapIdleDelay))
            {
                // Exponential friction v(t)=v0*exp(-f*t) has a remaining
                // travel distance of v/f. Choose the row nearest that natural
                // stopping point so snap does not pull against residual motion.
                double projectedStopPosition =
                    position + _scrollVelocity / ScrollFriction;

                _snapTarget =
                    Math.Round(projectedStopPosition / spacing) * spacing;

                _snapTarget = Math.Clamp(
                    _snapTarget,
                    minOffset,
                    maxOffset);

                _isSnapping = true;
            }

            if (_isMiddleDragScrolling)
            {
                newPosition =
                    ScrollMotionMath.IntegratePosition(
                        position,
                        _scrollVelocity,
                        deltaTime);
            }
            else if (_isSnapping)
            {
                double distance = _snapTarget - position;

                double acceleration =
                    distance * SnapStrength -
                    _scrollVelocity * SnapDamping;

                _scrollVelocity =
                    ScrollMotionMath.IntegrateVelocity(
                        _scrollVelocity,
                        acceleration,
                        deltaTime);

                newPosition =
                    ScrollMotionMath.IntegratePosition(
                        position,
                        _scrollVelocity,
                        deltaTime);

                if (Math.Abs(distance) < 0.25 &&
                    Math.Abs(_scrollVelocity) < 1.5)
                {
                    SetScrollPosition(_snapTarget);
                    StopScrolling();
                    return;
                }
            }
            else
            {
                _scrollVelocity =
                    ScrollMotionMath.ApplyExponentialFriction(
                        _scrollVelocity,
                        ScrollFriction,
                        deltaTime);

                newPosition =
                    ScrollMotionMath.IntegratePosition(
                        position,
                        _scrollVelocity,
                        deltaTime);
            }

            if (newPosition < minOffset - MaxOverscroll)
            {
                newPosition = minOffset - MaxOverscroll;
                _scrollVelocity = 0;
                _isSnapping = false;
            }
            else if (newPosition > maxOffset + MaxOverscroll)
            {
                newPosition = maxOffset + MaxOverscroll;
                _scrollVelocity = 0;
                _isSnapping = false;
            }
        }

        SetScrollPosition(newPosition);
    }
}
