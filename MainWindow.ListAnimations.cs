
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
        private static void ClearTransitionAnimations(
            IEnumerable<LibraryItem> items)
        {
            foreach (LibraryItem item in items)
            {
                item.BeginAnimation(
                    LibraryItem.ItemOpacityProperty,
                    null);

                item.EntryTransform.BeginAnimation(
                    TranslateTransform.XProperty,
                    null);
            }
        }

        private void AnimateIncomingOpacity(
            List<LibraryItem> items,
            int count,
            double duration)
        {
            for (int i = 0; i < count; i++)
            {
                var animation = new DoubleAnimation
                {
                    From = IncomingStartOpacity,
                    To = 1.0,
                    Duration = TimeSpan.FromSeconds(duration),
                    EasingFunction = new CubicEase
                    {
                        EasingMode = EasingMode.EaseOut
                    }
                };

                items[i].BeginAnimation(
                    LibraryItem.ItemOpacityProperty,
                    animation);
            }
        }

        private void AnimateIncomingSlide(
            List<LibraryItem> items,
            int count,
            double duration)
        {
            for (int i = 0; i < count; i++)
            {
                TranslateTransform transform =
                    items[i].EntryTransform;

                var animation = new DoubleAnimation
                {
                    From = -IncomingSlideDistance,
                    To = 0,
                    Duration = TimeSpan.FromSeconds(duration),
                    EasingFunction = new CubicEase
                    {
                        EasingMode = EasingMode.EaseOut
                    }
                };

                transform.BeginAnimation(
                    TranslateTransform.XProperty,
                    animation);
            }
        }

        private void AnimateContinuationSlide(
            List<LibraryItem> items,
            int startIndex,
            double duration)
        {
            for (int i = startIndex; i < items.Count; i++)
            {
                TranslateTransform transform = items[i].EntryTransform;
                double currentX = transform.X;

                if (Math.Abs(currentX) <= 0.01)
                    continue;

                var animation = new DoubleAnimation
                {
                    From = currentX,
                    To = 0.0,
                    Duration = TimeSpan.FromSeconds(duration),
                    EasingFunction = new CubicEase
                    {
                        EasingMode = EasingMode.EaseOut
                    }
                };

                transform.BeginAnimation(
                    TranslateTransform.XProperty,
                    animation);
            }
        }

        private void AnimateContinuationOpacity(
            List<LibraryItem> items,
            int startIndex,
            double duration)
        {
            for (int i = startIndex; i < items.Count; i++)
            {
                LibraryItem item = items[i];

                if (item.ItemOpacity <= ContinuationOpacity + 0.001)
                    continue;

                var animation = new DoubleAnimation
                {
                    From = item.ItemOpacity,
                    To = ContinuationOpacity,
                    Duration = TimeSpan.FromSeconds(duration),
                    EasingFunction = new CubicEase
                    {
                        EasingMode = EasingMode.EaseInOut
                    }
                };

                item.BeginAnimation(
                    LibraryItem.ItemOpacityProperty,
                    animation);
            }
        }

        private static void AnimatePanelOffset(
            ArcTrackPanel panel,
            double from,
            double to,
            double duration)
        {
            var animation = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = TimeSpan.FromSeconds(duration),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
                }
            };

            panel.BeginAnimation(
                ArcTrackPanel.VerticalOffsetProperty,
                animation);
        }
    }
}
