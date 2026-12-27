using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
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

    private Compositor? _motionCompositor;
    private Visual? _vinylSurfaceVisual;
    private Visual? _vinylDiscVisual;
    private Visual? _vinylCenterVisual;
    private bool _compositionMotionInitialized;
    private DispatcherQueueTimer? _vinylCompletionTimer;
    private Vector3KeyFrameAnimation? _vinylTranslationAnimation;
    private ScalarKeyFrameAnimation? _vinylRotationAnimation;
    private Vector3KeyFrameAnimation? _coverTranslationAnimation;

    private double _currentVinylX;
    private double _currentVinylAngle;
    private double _currentCoverX;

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

        _vinylCompletionTimer = dispatcherQueue.CreateTimer();
        _vinylCompletionTimer.IsRepeating = false;
        _vinylCompletionTimer.Tick += VinylCompletionTimer_Tick;

        _currentVinylX = -VinylTravelDistance;
        _currentVinylAngle =
            VinylMotionMath.GetRotationAngleForPosition(
                -VinylTravelDistance,
                VinylRollRadius);
        _currentCoverX = 0;

        _arcTrackLayout.InitializeComposition();

        VinylPanel.Translation = new Vector3((float)_currentVinylX, 0, 0);
        AlbumCoverButton.Translation = Vector3.Zero;

        _arcTrackLayout.SetSpinAngle(0);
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
        DateTime now = DateTime.UtcNow;
        bool wasRunning = _vinylMotionRunning;

        GetCurrentVinylMotionValues(
            now,
            out double currentX,
            out double currentAngle,
            out double currentCoverX);

        double inheritedVinylVelocity = 0;
        double inheritedCoverVelocity = 0;

        if (reverseFromActiveMotion && wasRunning)
        {
            GetCurrentVinylMotionVelocities(
                now,
                out inheritedVinylVelocity,
                out inheritedCoverVelocity);
        }

        _currentVinylX = currentX;
        _currentVinylAngle = currentAngle;
        _currentCoverX = currentCoverX;

        StopVinylMotion(updateCurrent: false);

        double targetX = opening ? 0 : -VinylTravelDistance;
        double targetAngle =
            VinylMotionMath.GetRotationAngleForPosition(
                targetX,
                VinylRollRadius);

        _vinylMotionOpening = opening;
        _vinylMotionStartTime = now;

        _vinylStartX = currentX;
        _vinylTargetX = targetX;
        _vinylStartAngle = currentAngle;
        _vinylTargetAngle = targetAngle;
        _coverStartX = currentCoverX;
        _coverTargetX = opening ? -65.0 : 0.0;

        _coverStartProgress =
            reverseFromActiveMotion && wasRunning
                ? 0.0
                : opening
                    ? CoverMotionOpenDelayRatio
                    : CoverMotionCloseDelayRatio;

        _coverMotionStartTime =
            _vinylMotionStartTime.AddSeconds(
                VinylMotionDuration * _coverStartProgress);

        _coverMotionDuration = opening
            ? CoverMotionOpenDuration
            : VinylMotionDuration * (1.0 - _coverStartProgress);

        _vinylReverseBrakePhase = reverseFromActiveMotion && wasRunning;
        _vinylReverseReturnPhase = false;

        if (_vinylReverseBrakePhase)
        {
            _vinylReverseBrakeStartTime = now;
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

            _vinylMotionDuration =
                _vinylReverseBrakeDuration + VinylReverseReturnDuration;

            _coverMotionDuration = _vinylMotionDuration;
        }
        else
        {
            _vinylMotionDuration = VinylMotionDuration;
        }

        _vinylMotionRunning = true;
        StartCompositionMotionAnimations();
    }

    private void InitializeCompositionMotion()
    {
        if (_compositionMotionInitialized)
            return;

        _motionCompositor = CompositionTarget.GetCompositorForCurrentThread();
        _arcTrackLayout.InitializeComposition();

        // Get each XAML element's Composition Visual before configuring
        // transform properties. Do not mix UIElement.CenterPoint with
        // ElementCompositionPreview.GetElementVisual for the same element.
        _vinylSurfaceVisual =
            ElementCompositionPreview.GetElementVisual(VinylSurface);

        _vinylDiscVisual =
            ElementCompositionPreview.GetElementVisual(VinylDisc);

        _vinylCenterVisual =
            ElementCompositionPreview.GetElementVisual(VinylCenterButton);

        _vinylSurfaceVisual.CenterPoint = new Vector3(750, 750, 0);
        _vinylDiscVisual.CenterPoint = new Vector3(750, 750, 0);
        _vinylCenterVisual.CenterPoint = new Vector3(205, 205, 0);

        _vinylSurfaceVisual.RotationAngleInDegrees =
            (float)_currentVinylAngle;

        ExpressionAnimation discRotation =
            _motionCompositor.CreateExpressionAnimation("motion.SpinAngle");

        discRotation.SetReferenceParameter(
            "motion",
            _arcTrackLayout.MotionProperties);

        discRotation.Target = "RotationAngleInDegrees";
        _vinylDiscVisual.StartAnimation(
            "RotationAngleInDegrees",
            discRotation);

        // VinylCenterButton is inside VinylSurface, so it inherits the
        // opening/closing angle and uses the same local spin as VinylDisc.
        ExpressionAnimation centerRotation =
            _motionCompositor.CreateExpressionAnimation("motion.SpinAngle");

        centerRotation.SetReferenceParameter(
            "motion",
            _arcTrackLayout.MotionProperties);

        centerRotation.Target = "RotationAngleInDegrees";
        _vinylCenterVisual.StartAnimation(
            "RotationAngleInDegrees",
            centerRotation);

        _compositionMotionInitialized = true;
    }

    private void VinylCompletionTimer_Tick(
        DispatcherQueueTimer sender,
        object args)
    {
        sender.Stop();
        CompleteVinylMotion();
    }

    private void StartCompositionMotionAnimations()
    {
        if (_motionCompositor == null)
            InitializeCompositionMotion();

        TimeSpan vinylDuration =
            TimeSpan.FromSeconds(Math.Max(0.001, _vinylMotionDuration));

        int vinylSamples = Math.Max(
            2,
            (int)Math.Ceiling(vinylDuration.TotalSeconds * 240.0));

        Vector3KeyFrameAnimation vinylTranslation =
            _motionCompositor!.CreateVector3KeyFrameAnimation();

        vinylTranslation.Target = "Translation";
        vinylTranslation.Duration = vinylDuration;

        ScalarKeyFrameAnimation vinylRotation =
            _motionCompositor.CreateScalarKeyFrameAnimation();

        vinylRotation.Target = "RotationAngleInDegrees";
        vinylRotation.Duration = vinylDuration;

        for (int i = 0; i <= vinylSamples; i++)
        {
            float progress = (float)i / vinylSamples;
            double elapsed = vinylDuration.TotalSeconds * progress;

            EvaluateVinylMotionAtElapsed(
                elapsed,
                out double x,
                out double angle,
                out _);

            vinylTranslation.InsertKeyFrame(
                progress,
                new Vector3((float)x, 0, 0));

            vinylRotation.InsertKeyFrame(
                progress,
                (float)angle);
        }

        _vinylTranslationAnimation = vinylTranslation;
        _vinylRotationAnimation = vinylRotation;

        VinylPanel.StartAnimation(vinylTranslation);
        _vinylSurfaceVisual!.StartAnimation(
            "RotationAngleInDegrees",
            vinylRotation);

        Vector3KeyFrameAnimation coverTranslation =
            _motionCompositor.CreateVector3KeyFrameAnimation();

        coverTranslation.Target = "Translation";

        if (_vinylReverseBrakePhase)
        {
            coverTranslation.Duration = vinylDuration;

            for (int i = 0; i <= vinylSamples; i++)
            {
                float progress = (float)i / vinylSamples;
                double elapsed = vinylDuration.TotalSeconds * progress;

                EvaluateVinylMotionAtElapsed(
                    elapsed,
                    out _,
                    out _,
                    out double coverX);

                coverTranslation.InsertKeyFrame(
                    progress,
                    new Vector3((float)coverX, 0, 0));
            }

            _vinylCompletionTimer!.Interval = vinylDuration;
        }
        else
        {
            TimeSpan coverDuration =
                TimeSpan.FromSeconds(Math.Max(0.001, _coverMotionDuration));

            int coverSamples = Math.Max(
                2,
                (int)Math.Ceiling(coverDuration.TotalSeconds * 240.0));

            coverTranslation.Duration = coverDuration;
            coverTranslation.DelayTime =
                TimeSpan.FromSeconds(
                    VinylMotionDuration * _coverStartProgress);

            for (int i = 0; i <= coverSamples; i++)
            {
                float progress = (float)i / coverSamples;

                double eased =
                    VinylMotionMath.GetCoverEase(
                        progress,
                        _vinylMotionOpening);

                double coverX =
                    _coverStartX +
                    (_coverTargetX - _coverStartX) * eased;

                coverTranslation.InsertKeyFrame(
                    progress,
                    new Vector3((float)coverX, 0, 0));
            }

            double coverEndTime =
                VinylMotionDuration * _coverStartProgress +
                _coverMotionDuration;

            _vinylCompletionTimer!.Interval =
                TimeSpan.FromSeconds(
                    Math.Max(VinylMotionDuration, coverEndTime));
        }

        _coverTranslationAnimation = coverTranslation;
        AlbumCoverButton.StartAnimation(coverTranslation);
        _vinylCompletionTimer!.Start();
    }

    private void EvaluateVinylMotionAtElapsed(
        double elapsedSeconds,
        out double vinylX,
        out double vinylAngle,
        out double coverX)
    {
        if (_vinylReverseBrakePhase)
        {
            if (elapsedSeconds < _vinylReverseBrakeDuration)
            {
                double u = Math.Clamp(
                    elapsedSeconds / Math.Max(0.001, _vinylReverseBrakeDuration),
                    0.0,
                    1.0);

                double displacementFactor =
                    VinylMotionMath.GetReverseBrakeDisplacementFactor(u);

                vinylX =
                    _vinylReverseBrakeStartX +
                    _vinylReverseBrakeStartVelocity *
                    _vinylReverseBrakeDuration * displacementFactor;

                coverX =
                    _coverReverseBrakeStartX +
                    _coverReverseBrakeStartVelocity *
                    _vinylReverseBrakeDuration * displacementFactor;

                vinylAngle =
                    VinylMotionMath.GetRotationAngleForPosition(
                        vinylX,
                        VinylRollRadius);

                return;
            }

            double brakeEndFactor =
                VinylMotionMath.GetReverseBrakeDisplacementFactor(1.0);

            double brakeEndX =
                _vinylReverseBrakeStartX +
                _vinylReverseBrakeStartVelocity *
                _vinylReverseBrakeDuration * brakeEndFactor;

            double brakeEndCoverX =
                _coverReverseBrakeStartX +
                _coverReverseBrakeStartVelocity *
                _vinylReverseBrakeDuration * brakeEndFactor;

            double brakeEndAngle =
                VinylMotionMath.GetRotationAngleForPosition(
                    brakeEndX,
                    VinylRollRadius);

            double returnProgress = Math.Clamp(
                (elapsedSeconds - _vinylReverseBrakeDuration) /
                VinylReverseReturnDuration,
                0.0,
                1.0);

            double easedReturn =
                VinylMotionMath.GetSmoothStep(returnProgress);

            vinylX =
                brakeEndX +
                (_vinylTargetX - brakeEndX) * easedReturn;

            vinylAngle =
                brakeEndAngle +
                (_vinylTargetAngle - brakeEndAngle) * easedReturn;

            coverX =
                brakeEndCoverX +
                (_coverTargetX - brakeEndCoverX) * easedReturn;

            return;
        }

        double rawProgress = Math.Clamp(
            elapsedSeconds / Math.Max(0.001, _vinylMotionDuration),
            0.0,
            1.0);

        double easedProgress =
            VinylMotionMath.GetVinylEase(
                rawProgress,
                _vinylMotionOpening);

        vinylX =
            _vinylStartX +
            (_vinylTargetX - _vinylStartX) * easedProgress;

        vinylAngle =
            _vinylStartAngle +
            (_vinylTargetAngle - _vinylStartAngle) * easedProgress;

        double coverElapsed =
            elapsedSeconds -
            VinylMotionDuration * _coverStartProgress;

        double coverProgress = Math.Clamp(
            coverElapsed / Math.Max(0.001, _coverMotionDuration),
            0.0,
            1.0);

        double coverEased =
            VinylMotionMath.GetCoverEase(
                coverProgress,
                _vinylMotionOpening);

        coverX =
            _coverStartX +
            (_coverTargetX - _coverStartX) * coverEased;
    }

    private void GetCurrentVinylMotionValues(
        DateTime now,
        out double vinylX,
        out double vinylAngle,
        out double coverX)
    {
        if (!_vinylMotionRunning)
        {
            vinylX = _currentVinylX;
            vinylAngle = _currentVinylAngle;
            coverX = _currentCoverX;
            return;
        }

        double elapsed = Math.Max(
            0,
            (now - _vinylMotionStartTime).TotalSeconds);

        EvaluateVinylMotionAtElapsed(
            elapsed,
            out vinylX,
            out vinylAngle,
            out coverX);
    }

    private void GetCurrentVinylMotionVelocities(
        DateTime now,
        out double vinylVelocity,
        out double coverVelocity)
    {
        vinylVelocity = 0;
        coverVelocity = 0;

        if (!_vinylMotionRunning)
            return;

        if (_vinylReverseBrakePhase)
        {
            double elapsed =
                (now - _vinylReverseBrakeStartTime).TotalSeconds;

            if (elapsed < _vinylReverseBrakeDuration)
            {
                double u = Math.Clamp(
                    elapsed / Math.Max(0.001, _vinylReverseBrakeDuration),
                    0.0,
                    1.0);

                double factor =
                    VinylMotionMath.GetReverseBrakeVelocityFactor(u);

                vinylVelocity = _vinylReverseBrakeStartVelocity * factor;
                coverVelocity = _coverReverseBrakeStartVelocity * factor;
                return;
            }

            double brakeEndFactor =
                VinylMotionMath.GetReverseBrakeDisplacementFactor(1.0);

            double brakeEndX =
                _vinylReverseBrakeStartX +
                _vinylReverseBrakeStartVelocity *
                _vinylReverseBrakeDuration * brakeEndFactor;

            double brakeEndCoverX =
                _coverReverseBrakeStartX +
                _coverReverseBrakeStartVelocity *
                _vinylReverseBrakeDuration * brakeEndFactor;

            double returnProgress = Math.Clamp(
                (elapsed - _vinylReverseBrakeDuration) /
                VinylReverseReturnDuration,
                0.0,
                1.0);

            double derivative =
                VinylMotionMath.GetSmoothStepDerivative(returnProgress) /
                VinylReverseReturnDuration;

            vinylVelocity =
                (_vinylTargetX - brakeEndX) * derivative;

            coverVelocity =
                (_coverTargetX - brakeEndCoverX) * derivative;

            return;
        }

        double elapsedMotion =
            (now - _vinylMotionStartTime).TotalSeconds;

        double progress = Math.Clamp(
            elapsedMotion / Math.Max(0.001, _vinylMotionDuration),
            0.0,
            1.0);

        double vinylEaseDerivative =
            VinylMotionMath.GetVinylEaseDerivative(
                progress,
                _vinylMotionOpening);

        vinylVelocity =
            (_vinylTargetX - _vinylStartX) *
            vinylEaseDerivative /
            Math.Max(0.001, _vinylMotionDuration);

        double coverElapsed =
            (now - _coverMotionStartTime).TotalSeconds;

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

    private void StopVinylMotion(bool updateCurrent = true)
    {
        if (updateCurrent && _vinylMotionRunning)
        {
            GetCurrentVinylMotionValues(
                DateTime.UtcNow,
                out _currentVinylX,
                out _currentVinylAngle,
                out _currentCoverX);
        }

        _vinylCompletionTimer?.Stop();

        if (_vinylTranslationAnimation != null)
            VinylPanel.StopAnimation(_vinylTranslationAnimation);

        if (_vinylRotationAnimation != null)
            _vinylSurfaceVisual?.StopAnimation("RotationAngleInDegrees");

        if (_coverTranslationAnimation != null)
            AlbumCoverButton.StopAnimation(_coverTranslationAnimation);

        _vinylTranslationAnimation = null;
        _vinylRotationAnimation = null;
        _coverTranslationAnimation = null;

        VinylPanel.Translation =
            new Vector3((float)_currentVinylX, 0, 0);

        if (_vinylSurfaceVisual != null)
        {
            _vinylSurfaceVisual.RotationAngleInDegrees =
                (float)_currentVinylAngle;
        }

        AlbumCoverButton.Translation =
            new Vector3((float)_currentCoverX, 0, 0);

        _vinylMotionRunning = false;
        _vinylReverseBrakePhase = false;
        _vinylReverseReturnPhase = false;
    }

    private void CompleteVinylMotion()
    {
        _currentVinylX = _vinylTargetX;
        _currentVinylAngle = _vinylTargetAngle;
        _currentCoverX = _coverTargetX;

        StopVinylMotion(updateCurrent: false);

        _isVinylAnimating = false;
        _isVinylOpen = _vinylMotionOpening;
        _isVinylClosing = false;

        if (_isVinylOpen && _lastPointerPosition.X > 650.0)
        {
            _closeVinylPending = true;
            _closeVinylTimer?.Start();
        }
    }

}
