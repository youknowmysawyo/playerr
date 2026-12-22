
using System;
using System.Windows;
using System.Windows.Input;

namespace playerr
{
    public partial class MainWindow
    {
        // ------------------------------------------------------------
        // ЛЕВАЯ ПОЛОСА ПОЯВЛЕНИЯ ПЛАСТИНКИ
        // ------------------------------------------------------------
        // Зона тянется от левого края экрана почти до левой границы
        // обложки, не доходя до неё на этот отступ. Её нижняя граница
        // совпадает с началом общей полосы скрытого управления музыкой.
        private const double LeftRevealCoverGap = 24.0;
        private const double LeftRevealDwellDelay = 0.18;

        private System.Windows.Threading.DispatcherTimer? _leftRevealDwellTimer;
        private bool _pointerInLeftRevealZone = false;

        private void InitializeLeftReveal()
        {
            if (_leftRevealDwellTimer != null)
                return;

            _leftRevealDwellTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(LeftRevealDwellDelay)
            };
            _leftRevealDwellTimer.Tick += LeftRevealDwellTimer_Tick;
        }

        private double GetLeftRevealZoneRight()
        {
            if (AlbumCover == null || ActualWidth <= 0)
                return 0;

            try
            {
                // Левая граница обложки в её спокойном положении:
                // сдвиг обложки при открытой пластинке не должен двигать зону.
                Point coverOrigin =
                    AlbumCover.TransformToAncestor(this).Transform(new Point(0, 0));
                double coverLeftAtRest = coverOrigin.X - CoverTransform.X;
                return Math.Max(0, coverLeftAtRest - LeftRevealCoverGap);
            }
            catch (InvalidOperationException)
            {
                return 0;
            }
        }

        private bool IsPointerInLeftRevealZone()
        {
            if (ActualWidth <= 0 || ActualHeight <= 0)
                return false;

            Point position = Mouse.GetPosition(this);
            double zoneRight = GetLeftRevealZoneRight();
            return zoneRight > 0 &&
                   position.X >= 0 &&
                   position.X <= zoneRight &&
                   position.Y >= 0 &&
                   position.Y < GetPlaybackZoneTop();
        }

        private void UpdateLeftReveal(Point position)
        {
            double zoneRight = GetLeftRevealZoneRight();
            bool inside =
                zoneRight > 0 &&
                position.X >= 0 &&
                position.X <= zoneRight &&
                position.Y >= 0 &&
                position.Y < GetPlaybackZoneTop();

            _pointerInLeftRevealZone = inside;

            if (!inside)
            {
                _leftRevealDwellTimer?.Stop();
                return;
            }

            // Курсор в зоне удерживает пластинку открытой.
            _closeTimer.Stop();

            if (_isVinylClosing)
            {
                _leftRevealDwellTimer?.Stop();
                OpenVinyl();
                return;
            }

            if (_isVinylOpen || _isVinylAnimating)
            {
                _leftRevealDwellTimer?.Stop();
                return;
            }

            // Пластинка скрыта: открываем только после непрерывной
            // задержки в зоне. Быстрый проход к второму монитору
            // не успевает набрать задержку и ничего не открывает.
            if (_leftRevealDwellTimer != null &&
                !_leftRevealDwellTimer.IsEnabled)
            {
                _leftRevealDwellTimer.Start();
            }
        }

        private void LeftRevealDwellTimer_Tick(object? sender, EventArgs e)
        {
            _leftRevealDwellTimer?.Stop();

            if (!IsPointerInLeftRevealZone())
                return;

            if (_isVinylClosing)
            {
                OpenVinyl();
            }
            else if (!_isVinylOpen && !_isVinylAnimating)
            {
                OpenVinyl(restoreClosedList: true);
            }
        }

        private void CancelLeftRevealOnMouseLeave()
        {
            _pointerInLeftRevealZone = false;
            _leftRevealDwellTimer?.Stop();
        }

        private void StopLeftReveal()
        {
            _leftRevealDwellTimer?.Stop();
        }
    }
}
