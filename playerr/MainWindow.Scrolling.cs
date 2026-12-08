
using playerr.Controls;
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

            CompositionTarget.Rendering += Scroll_Rendering;
        }

        private void TrackList_PreviewMouseWheel(
            object sender,
            MouseWheelEventArgs e)
        {
            if (_isSwitchingList ||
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

            _scrollVelocity +=
                -steps * spacing * ScrollImpulse * speedFactor;

            double maxVelocity =
                spacing * ScrollMaxSpeed;

            _scrollVelocity = Math.Max(
                -maxVelocity,
                Math.Min(maxVelocity, _scrollVelocity));

            StartScrolling();

            e.Handled = true;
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

            if (brakingForClose)
                _isSnapping = false;

            DateTime now = DateTime.Now;

            double deltaTime =
                (now - _lastScrollTime).TotalSeconds;

            _lastScrollTime = now;

            deltaTime = Math.Max(
                0.001,
                Math.Min(deltaTime, 0.04));

            GetScrollLimits(
                list,
                panel,
                out double minOffset,
                out double maxOffset);

            double position = panel.VerticalOffset;

            double spacing =
                (panel.EndY - panel.StartY) / 6.0;

            // Специальный режим для переключения через сердцевину:
            // гасим скорость и мягко приводим список к выбранной строке.
            if (_isBrakingForListSwitch)
            {
                double distanceToTarget =
                    _listSwitchBrakeTarget - position;

                double acceleration =
                    distanceToTarget * ListSwitchBrakeStrength -
                    _scrollVelocity * ListSwitchBrakeDamping;

                _scrollVelocity += acceleration * deltaTime;

                double brakePosition =
                    position + _scrollVelocity * deltaTime;

                brakePosition = Math.Max(
                    minOffset - MaxOverscroll,
                    Math.Min(maxOffset + MaxOverscroll, brakePosition));

                panel.VerticalOffset = brakePosition;

                StoreCurrentListOffset(
                    ClampListOffset(
                        brakePosition,
                        GetCurrentActiveItemCount(),
                        panel));

                if (Math.Abs(_listSwitchBrakeTarget - brakePosition) <=
                        ListSwitchBrakeStopDistance &&
                    Math.Abs(_scrollVelocity) <= ListSwitchBrakeStopSpeed)
                {
                    panel.VerticalOffset = _listSwitchBrakeTarget;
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

                double damping =
                    SpringDamping + (brakingForClose ? 8.0 : 0.0);

                double acceleration =
                    -displacement * SpringStrength -
                    _scrollVelocity * damping;

                _scrollVelocity +=
                    acceleration * deltaTime;

                newPosition =
                    position + _scrollVelocity * deltaTime;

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
                    panel.VerticalOffset = nearestBoundary;

                    StoreCurrentListOffset(nearestBoundary);

                    if (brakingForClose)
                        FinishScrollBrakeAndClose();
                    else
                        StopScrolling();

                    return;
                }
            }
            else
            {
                if (!brakingForClose &&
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

                if (brakingForClose)
                {
                    _scrollVelocity *=
                        Math.Exp(-ScrollBrakeFriction * deltaTime);

                    newPosition =
                        position + _scrollVelocity * deltaTime;
                }
                else if (_isSnapping)
                {
                    double distance =
                        _snapTarget - position;

                    double acceleration =
                        distance * SnapStrength -
                        _scrollVelocity * SnapDamping;

                    _scrollVelocity +=
                        acceleration * deltaTime;

                    newPosition =
                        position + _scrollVelocity * deltaTime;

                    if (Math.Abs(distance) < 0.25 &&
                        Math.Abs(_scrollVelocity) < 1.5)
                    {
                        panel.VerticalOffset = _snapTarget;

                        StoreCurrentListOffset(_snapTarget);

                        StopScrolling();
                        return;
                    }
                }
                else
                {
                    _scrollVelocity *=
                        Math.Exp(-ScrollFriction * deltaTime);

                    newPosition =
                        position + _scrollVelocity * deltaTime;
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

            panel.VerticalOffset = newPosition;

            StoreCurrentListOffset(
                ClampListOffset(
                    newPosition,
                    GetCurrentActiveItemCount(),
                    panel));

            if (brakingForClose &&
                Math.Abs(_scrollVelocity) < ScrollBrakeStopSpeed &&
                newPosition >= minOffset &&
                newPosition <= maxOffset)
            {
                FinishScrollBrakeAndClose();
                return;
            }
        }

        private void StopScrolling()
        {
            CompositionTarget.Rendering -= Scroll_Rendering;

            _renderingScrollActive = false;
            _scrollVelocity = 0;
            _isSnapping = false;
        }
    }
}
