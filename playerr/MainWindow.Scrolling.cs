using playerr.Controls;
using playerr.Animation;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace playerr
{
    public partial class MainWindow
    {
        private bool _closeBrakeUsesExponential = false;
        private double _closeBrakeRate = 0.0;

        private struct ScrollImpulseRamp
        {
            public double Impulse;
            public double ElapsedSeconds;
        }

        private readonly List<ScrollImpulseRamp> _scrollImpulseRamps = new();
        private double _scrollPendingImpulse;

        private bool _isMiddleDragScrolling;
        private Point _middleDragStartPosition;
        private double _middleDragTargetVelocity;
        private double _middleDragMaximumVelocity;

        private const double ScrollStartImpulseRampDuration = 0.14;
        private const double MiddleDragFullSpeedDistance = 300.0;
        private const double MiddleDragMaximumSpeedFactor = 1.15;
        private const double MiddleDragVelocityResponseSeconds = 0.12;

        private const double CloseBrakeProjectionFriction = 8.0;
        private const double CloseBrakeMaximumRate = 8.0;

        // Финальная фиксация: практически нулевое остаточное движение.
        private const double CloseBrakeStopDistance = 0.12;
        private const double CloseBrakeStopSpeed = 0.8;

        // ------------------------------------------------------------
        // ПРОКРУТКА И ИНЕРЦИЯ СПИСКА
        // ------------------------------------------------------------

        private void GetScrollLimits(
            ItemsControl list,
            ArcTrackPanel panel,
            out double minOffset,
            out double maxOffset)
        {
            int activeItemCount =
                GetCurrentActiveItemCount();

            minOffset = 0;

            maxOffset =
                GetMaximumOffset(
                    activeItemCount,
                    panel);
        }

        private void StartScrolling()
        {
            if (_renderingScrollActive)
                return;

            _lastScrollTime = DateTime.Now;
            _renderingScrollActive = true;

            SetArtworkMotionRendering(true);

            // Запускаем периодическую проверку только на время прокрутки.
            // Она сравнивает диапазон, а не перестраивает весь список.
            RequestVisibleArtworkRefresh(invalidateRealizedRange: false);

            CompositionTarget.Rendering += Scroll_Rendering;
        }

        private void VinylPanel_PreviewMouseDown(
            object sender,
            MouseButtonEventArgs e)
        {
            if (e.Handled ||
                e.ChangedButton != MouseButton.Middle ||
                !_isVinylOpen ||
                _isVinylClosing ||
                _isVinylAnimating ||
                _isSwitchingList ||
                _isWaitingToSwitchAfterScroll ||
                _isBrakingForListSwitch ||
                _isBrakingBeforeVinylClose)
            {
                return;
            }

            ArcTrackPanel? panel =
                FindVisualChild<ArcTrackPanel>(TrackList);

            if (panel == null)
                return;

            double spacing =
                (panel.EndY - panel.StartY) / 6.0;

            if (!double.IsFinite(spacing) || spacing <= 0)
                return;

            if (!VinylPanel.CaptureMouse())
                return;

            _middleDragStartPosition =
                e.GetPosition(VinylPanel);

            _middleDragMaximumVelocity =
                spacing * ScrollMaxSpeed * MiddleDragMaximumSpeedFactor;

            _middleDragTargetVelocity = 0.0;
            _isMiddleDragScrolling = true;
            _isSnapping = false;

            // Если до нажатия уже шёл обычный разгон колёсиком,
            // переносим управление в новый режим без старых отложенных импульсов.
            _scrollImpulseRamps.Clear();
            _scrollPendingImpulse = 0.0;

            _lastWheelTime = DateTime.Now;

            StartScrolling();
            e.Handled = true;
        }


        private void VinylPanel_PreviewMouseMove(
            object sender,
            MouseEventArgs e)
        {
            if (!_isMiddleDragScrolling)
                return;

            if (e.MiddleButton != MouseButtonState.Pressed)
            {
                EndMiddleDragScrolling(releaseCapture: false);
                return;
            }

            UpdateMiddleDragTargetVelocity(
                e.GetPosition(VinylPanel));

            e.Handled = true;
        }


        private void VinylPanel_PreviewMouseUp(
            object sender,
            MouseButtonEventArgs e)
        {
            if (!_isMiddleDragScrolling ||
                e.ChangedButton != MouseButton.Middle)
            {
                return;
            }

            UpdateMiddleDragTargetVelocity(
                e.GetPosition(VinylPanel));

            EndMiddleDragScrolling(releaseCapture: true);
            e.Handled = true;
        }


        private void VinylPanel_LostMouseCapture(
            object sender,
            MouseEventArgs e)
        {
            EndMiddleDragScrolling(releaseCapture: false);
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
        }


        private void UpdateMiddleDragVelocity(double deltaTime)
        {
            if (!_isMiddleDragScrolling)
                return;

            // Экспоненциальное приближение не зависит от частоты кадров:
            // смена направления и скорости не создаёт резких скачков.
            double blend =
                ScrollMotionMath.GetExponentialResponseBlend(
                    deltaTime,
                    MiddleDragVelocityResponseSeconds);

            _scrollVelocity =
                ScrollMotionMath.IntegrateVelocity(
                    _scrollVelocity,
                    (_middleDragTargetVelocity - _scrollVelocity) * blend,
                    1.0);

            _scrollVelocity = Math.Max(
                -_middleDragMaximumVelocity,
                Math.Min(
                    _middleDragMaximumVelocity,
                    _scrollVelocity));
        }


        private void EndMiddleDragScrolling(bool releaseCapture)
        {
            if (!_isMiddleDragScrolling)
                return;

            _isMiddleDragScrolling = false;
            _middleDragTargetVelocity = 0.0;
            _middleDragMaximumVelocity = 0.0;

            // После отпускания оставляем набранную скорость обычной инерции,
            // чтобы движение не обрывалось мгновенно.
            _lastWheelTime = DateTime.Now;
            _isSnapping = false;

            if (releaseCapture && VinylPanel.IsMouseCaptured)
                VinylPanel.ReleaseMouseCapture();
        }


        private void TrackList_PreviewMouseWheel(
            object sender,
            MouseWheelEventArgs e)
        {
            if (_isMiddleDragScrolling ||
                _isSwitchingList ||
                _isWaitingToSwitchAfterScroll ||
                _isBrakingForListSwitch ||
                _isVinylAnimating ||
                _isBrakingBeforeVinylClose)
            {
                e.Handled = true;
                return;
            }

            if (sender is not ItemsControl list ||
                !ReferenceEquals(list, ActiveList))
            {
                e.Handled = true;
                return;
            }

            var panel = FindVisualChild<ArcTrackPanel>(list);

            if (panel == null)
                return;

            double steps = e.Delta / 120.0;

            if (steps == 0)
                return;

            DateTime now = DateTime.Now;

            double interval = _lastWheelTime == DateTime.MinValue
                ? 250.0
                : (now - _lastWheelTime).TotalMilliseconds;

            if (interval >= BoundaryWheelPause * 1000.0)
                _boundarySpringTriggered = false;

            _lastWheelTime = now;

            GetScrollLimits(
                list,
                panel,
                out double minOffset,
                out double maxOffset);

            double position = panel.VerticalOffset;

            bool pushingPastStart =
                position <= minOffset + 1.0 && steps > 0;

            bool pushingPastEnd =
                position >= maxOffset - 1.0 && steps < 0;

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

            double spacing =
                (panel.EndY - panel.StartY) / 6.0;

            _isSnapping = false;

            double impulse =
                -steps * spacing * ScrollImpulse * speedFactor;

            double maxVelocity =
                spacing * ScrollMaxSpeed;

            AddScrollImpulse(impulse, maxVelocity);

            StartScrolling();

            e.Handled = true;
        }

        private void AddScrollImpulse(
            double impulse,
            double maxVelocity)
        {
            // Ограничиваем суммарную фактическую и ещё не применённую
            // скорость так же, как раньше ограничивали мгновенный импульс.
            double currentAndPending =
                _scrollVelocity + _scrollPendingImpulse;

            double limitedTarget =
                Math.Max(
                    -maxVelocity,
                    Math.Min(
                        maxVelocity,
                        currentAndPending + impulse));

            double acceptedImpulse =
                limitedTarget - currentAndPending;

            if (Math.Abs(acceptedImpulse) < 0.0001)
                return;

            // Первый импульс после остановки и следующие события,
            // пришедшие в течение разгона, вводятся плавно.
            // Когда разгон закончился, последующие импульсы работают
            // по прежней схеме без дополнительной задержки.
            if (!_renderingScrollActive ||
                _scrollImpulseRamps.Count > 0)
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
                ScrollImpulseRamp ramp =
                    _scrollImpulseRamps[i];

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

                // SmoothStep распределяет один импульс по времени:
                // в начале скорость набирается мягко, в конце разгон
                // плавно сходит на нет. Сумма частей равна исходному импульсу.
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
                {
                    _scrollImpulseRamps.RemoveAt(i);
                }
                else
                {
                    _scrollImpulseRamps[i] = ramp;
                    i++;
                }
            }

            if (_scrollImpulseRamps.Count == 0)
                _scrollPendingImpulse = 0.0;
        }


        private void SetScrollPosition(
            ArcTrackPanel panel,
            double newPosition)
        {
            double previousPosition = panel.VerticalOffset;
            panel.VerticalOffset = newPosition;

            if (!_isVinylOpen || _isVinylAnimating)
                return;

            double pathRadius = panel.TrackPathRadius;
            if (!double.IsFinite(pathRadius) || pathRadius <= 0)
                return;

            double offsetDelta = newPosition - previousPosition;
            if (offsetDelta == 0)
                return;

            // При увеличении VerticalOffset строки движутся вверх по правой
            // дуге. Это соответствует вращению пластинки против часовой стрелки.
            VinylSpinRotation.Angle =
                ScrollMotionMath.CalculateVinylSpinAngle(
                    VinylSpinRotation.Angle,
                    offsetDelta,
                    pathRadius);
        }

        private void Scroll_Rendering(
            object? sender,
            EventArgs e)
        {
            ItemsControl list = ActiveList;

            var panel = FindVisualChild<ArcTrackPanel>(list);

            if (panel == null ||
                _isSwitchingList ||
                _isVinylAnimating)
            {
                StopScrolling();
                return;
            }

            bool brakingForClose =
                _isBrakingBeforeVinylClose;

            if (!brakingForClose && _closeBrakeRate > 0.0)
            {
                _isSnapping = false;
                _closeBrakeUsesExponential = false;
                _closeBrakeRate = 0.0;
            }

            DateTime now = DateTime.Now;

            double deltaTime =
                (now - _lastScrollTime).TotalSeconds;

            _lastScrollTime = now;

            deltaTime = Math.Max(
                0.001,
                Math.Min(deltaTime, 0.04));

            ApplyScrollImpulseRamps(deltaTime);
            UpdateMiddleDragVelocity(deltaTime);

            GetScrollLimits(
                list,
                panel,
                out double minOffset,
                out double maxOffset);

            double position = panel.VerticalOffset;

            double spacing =
                (panel.EndY - panel.StartY) / 6.0;

            // Выбираем центральную строку по прогнозируемой точке остановки.
            if (brakingForClose && !_isSnapping)
            {
                double projectedStopPosition =
                    position +
                    _scrollVelocity / CloseBrakeProjectionFriction;

                _snapTarget = Math.Round(
                    projectedStopPosition / spacing) * spacing;

                _snapTarget = Math.Max(
                    minOffset,
                    Math.Min(maxOffset, _snapTarget));

                double projectedTravel =
                    Math.Abs(_scrollVelocity) /
                    CloseBrakeProjectionFriction;

                // Не допускаем слишком короткого тормозного пути.
                if (projectedTravel >= spacing * 0.5)
                {
                    double direction =
                        Math.Sign(_scrollVelocity);

                    double minimumBrakeDistance =
                        Math.Abs(_scrollVelocity) /
                        CloseBrakeMaximumRate;

                    double targetDistanceInDirection =
                        (_snapTarget - position) * direction;

                    if (direction != 0 &&
                        targetDistanceInDirection <
                        minimumBrakeDistance)
                    {
                        double fartherTarget =
                            _snapTarget + direction * spacing;

                        if (fartherTarget >= minOffset &&
                            fartherTarget <= maxOffset)
                        {
                            _snapTarget = fartherTarget;
                        }
                    }
                }

                double distanceToTarget =
                    _snapTarget - position;

                _closeBrakeUsesExponential =
                    projectedTravel >= spacing * 0.5 &&
                    Math.Abs(distanceToTarget) > 0.01 &&
                    distanceToTarget * _scrollVelocity > 0;

                _closeBrakeRate = _closeBrakeUsesExponential
                    ? Math.Abs(_scrollVelocity / distanceToTarget)
                    : Math.Sqrt(ListSwitchBrakeStrength);

                _isSnapping = true;
            }

            // Единое торможение с одновременным движением к центру строки.
            if (brakingForClose)
            {
                double distanceToTarget =
                    _snapTarget - position;

                double closeBrakePosition;

                if (_closeBrakeUsesExponential &&
                    _closeBrakeRate > 0.001)
                {
                    double decay = Math.Exp(
                        -_closeBrakeRate * deltaTime);

                    double displacement =
                        _scrollVelocity *
                        (1.0 - decay) /
                        _closeBrakeRate;

                    _scrollVelocity *= decay;

                    closeBrakePosition =
                        position + displacement;
                }
                else
                {
                    double naturalFrequency =
                        Math.Sqrt(ListSwitchBrakeStrength);

                    double acceleration =
                        distanceToTarget * ListSwitchBrakeStrength -
                        _scrollVelocity * (2.0 * naturalFrequency);

                    _scrollVelocity =
                    ScrollMotionMath.IntegrateVelocity(
                        _scrollVelocity,
                        acceleration,
                        deltaTime);

                    closeBrakePosition =
                        ScrollMotionMath.IntegratePosition(position, _scrollVelocity, deltaTime);
                }

                closeBrakePosition = Math.Max(
                    minOffset - MaxOverscroll,
                    Math.Min(
                        maxOffset + MaxOverscroll,
                        closeBrakePosition));

                SetScrollPosition(panel, closeBrakePosition);

                StoreCurrentListOffset(
                    ClampListOffset(
                        closeBrakePosition,
                        GetCurrentActiveItemCount(),
                        panel));

                double remainingDistance =
                    Math.Abs(_snapTarget - closeBrakePosition);

                // Завершаем движение только тогда, когда список
                // практически совпал с целевой позицией и скорость
                // стала практически нулевой.
                bool brakeCompleted =
                    remainingDistance <= CloseBrakeStopDistance &&
                    Math.Abs(_scrollVelocity) <= CloseBrakeStopSpeed;

                if (brakeCompleted)
                {
                    SetScrollPosition(panel, _snapTarget);

                    StoreCurrentListOffset(_snapTarget);

                    FinishScrollBrakeAndClose();
                }

                return;
            }

            // Торможение при переключении списка через сердцевину.
            if (_isBrakingForListSwitch)
            {
                double distanceToTarget =
                    _listSwitchBrakeTarget - position;

                double acceleration =
                    distanceToTarget * ListSwitchBrakeStrength -
                    _scrollVelocity * ListSwitchBrakeDamping;

                _scrollVelocity =
                    ScrollMotionMath.IntegrateVelocity(
                        _scrollVelocity,
                        acceleration,
                        deltaTime);

                double brakePosition =
                    ScrollMotionMath.IntegratePosition(position, _scrollVelocity, deltaTime);

                brakePosition = Math.Max(
                    minOffset - MaxOverscroll,
                    Math.Min(
                        maxOffset + MaxOverscroll,
                        brakePosition));

                SetScrollPosition(panel, brakePosition);

                StoreCurrentListOffset(
                    ClampListOffset(
                        brakePosition,
                        GetCurrentActiveItemCount(),
                        panel));

                if (Math.Abs(
                        _listSwitchBrakeTarget - brakePosition) <=
                        ListSwitchBrakeStopDistance &&
                    Math.Abs(_scrollVelocity) <= ListSwitchBrakeStopSpeed)
                {
                    SetScrollPosition(panel, _listSwitchBrakeTarget);

                    StoreCurrentListOffset(_listSwitchBrakeTarget);

                    StopScrolling();
                }

                return;
            }

            double nearestBoundary =
                position < minOffset ? minOffset :
                position > maxOffset ? maxOffset :
                double.NaN;

            bool outsideBounds =
                !double.IsNaN(nearestBoundary);

            double newPosition;

            if (outsideBounds)
            {
                double displacement =
                    position - nearestBoundary;

                double acceleration =
                    -displacement * SpringStrength -
                    _scrollVelocity * SpringDamping;

                _scrollVelocity =
                    ScrollMotionMath.IntegrateVelocity(
                        _scrollVelocity,
                        acceleration,
                        deltaTime);

                newPosition =
                    ScrollMotionMath.IntegratePosition(position, _scrollVelocity, deltaTime);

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
                    SetScrollPosition(panel, nearestBoundary);

                    StoreCurrentListOffset(nearestBoundary);

                    if (_isMiddleDragScrolling)
                    {
                        // Достижение края не отменяет удержание кнопки.
                        // Пользователь сможет плавно сменить направление,
                        // не теряя захват мыши.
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
                    (now - _lastWheelTime).TotalSeconds >= SnapIdleDelay)
                {
                    _snapTarget =
                        Math.Round(position / spacing) * spacing;

                    _snapTarget = Math.Max(
                        minOffset,
                        Math.Min(maxOffset, _snapTarget));

                    _isSnapping = true;
                }

                if (_isMiddleDragScrolling)
                {
                    newPosition =
                        ScrollMotionMath.IntegratePosition(position, _scrollVelocity, deltaTime);
                }
                else if (_isSnapping)
                {
                    double distance =
                        _snapTarget - position;

                    double acceleration =
                        distance * SnapStrength -
                        _scrollVelocity * SnapDamping;

                    _scrollVelocity =
                    ScrollMotionMath.IntegrateVelocity(
                        _scrollVelocity,
                        acceleration,
                        deltaTime);

                    newPosition =
                        ScrollMotionMath.IntegratePosition(position, _scrollVelocity, deltaTime);

                    if (Math.Abs(distance) < 0.25 &&
                        Math.Abs(_scrollVelocity) < 1.5)
                    {
                        SetScrollPosition(panel, _snapTarget);

                        StoreCurrentListOffset(_snapTarget);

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
                        ScrollMotionMath.IntegratePosition(position, _scrollVelocity, deltaTime);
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

            SetScrollPosition(panel, newPosition);

            StoreCurrentListOffset(
                ClampListOffset(
                    newPosition,
                    GetCurrentActiveItemCount(),
                    panel));
        }

        private void StopScrolling()
        {
            if (_isMiddleDragScrolling)
                EndMiddleDragScrolling(releaseCapture: true);

            CompositionTarget.Rendering -= Scroll_Rendering;

            _renderingScrollActive = false;
            SetArtworkMotionRendering(
                _isVinylAnimating || _isSwitchingList);
            _scrollVelocity = 0;
            _scrollImpulseRamps.Clear();
            _scrollPendingImpulse = 0.0;
            _isSnapping = false;
            _closeBrakeUsesExponential = false;
            _closeBrakeRate = 0.0;

            RequestVisibleArtworkRefresh(invalidateRealizedRange: false);

        }
    }
}