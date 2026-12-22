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
using System.Windows.Threading;

namespace playerr
{
    public partial class MainWindow
    {
        private bool _windowMenuHideInProgress;
        private int _windowMenuHideAnimationVersion;
        private DispatcherTimer? _windowMenuPointerLeaveTimer;

        // ------------------------------------------------------------
        // ОБРАБОТКА ГРАНИЦ ОКНА
        // ------------------------------------------------------------
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            if (PresentationSource.FromVisual(this) is HwndSource source)
            {
                source.AddHook(WindowProc);
            }

            if (!_inputManagerHooked)
            {
                InputManager.Current.PreProcessInput += InputManager_PreProcessInput;
                _inputManagerHooked = true;
            }
        }

        private void InputManager_PreProcessInput(
            object sender,
            PreProcessInputEventArgs e)
        {
            if (!IsActive ||
                SearchTextBox == null ||
                SearchTextBox.IsKeyboardFocusWithin ||
                e.StagingItem.Input is not KeyEventArgs keyArgs ||
                (keyArgs.RoutedEvent != Keyboard.PreviewKeyDownEvent &&
                 keyArgs.RoutedEvent != Keyboard.KeyDownEvent) ||
                keyArgs.Handled)
            {
                return;
            }

            Key inputKey = keyArgs.Key == Key.System
                ? keyArgs.SystemKey
                : keyArgs.Key;

            if (inputKey == Key.Escape ||
                !IsPotentialTextEntryKey(inputKey))
            {
                return;
            }

            bool altGr =
                Keyboard.IsKeyDown(Key.RightAlt) &&
                (Keyboard.IsKeyDown(Key.LeftCtrl) ||
                 Keyboard.IsKeyDown(Key.RightCtrl));

            ModifierKeys forbiddenModifiers =
                ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows;

            if (!altGr &&
                (Keyboard.Modifiers & forbiddenModifiers) != ModifierKeys.None)
            {
                return;
            }

            if (inputKey == Key.Space &&
                string.IsNullOrEmpty(SearchTextBox.Text))
            {
                return;
            }

            // Срабатывает до маршрутизации клавиши по дереву WPF.
            // Поэтому последующий TextInput уже получает TextBox, даже если
            // до этого фокус был снят щелчком по фону или закрытием винила.
            PrepareSearchForKeyboardInput();
        }

        private IntPtr WindowProc(
            IntPtr hwnd,
            int message,
            IntPtr wParam,
            IntPtr lParam,
            ref bool handled)
        {
            if (message == WM_NCHITTEST &&
                WindowState != WindowState.Maximized &&
                ResizeMode == ResizeMode.CanResize)
            {
                IntPtr hitTest = GetResizeHitTest(hwnd, lParam);
                if (hitTest != IntPtr.Zero)
                {
                    handled = true;
                    return hitTest;
                }
            }

            return IntPtr.Zero;
        }

        private IntPtr GetResizeHitTest(
            IntPtr hwnd,
            IntPtr lParam)
        {
            if (!GetWindowRect(hwnd, out NativeRect rect))
                return IntPtr.Zero;

            long packedCoordinates = lParam.ToInt64();
            int mouseX =
                unchecked((short)(packedCoordinates & 0xFFFF));
            int mouseY =
                unchecked((short)((packedCoordinates >> 16) & 0xFFFF));

            double dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            int border = Math.Max(
                6,
                (int)Math.Ceiling(ResizeBorderSize * dpiScale));

            bool left =
                mouseX >= rect.Left &&
                mouseX < rect.Left + border;
            bool right =
                mouseX < rect.Right &&
                mouseX >= rect.Right - border;
            bool top =
                mouseY >= rect.Top &&
                mouseY < rect.Top + border;
            bool bottom =
                mouseY < rect.Bottom &&
                mouseY >= rect.Bottom - border;

            if (top && left)
                return (IntPtr)HTTOPLEFT;
            if (top && right)
                return (IntPtr)HTTOPRIGHT;
            if (bottom && left)
                return (IntPtr)HTBOTTOMLEFT;
            if (bottom && right)
                return (IntPtr)HTBOTTOMRIGHT;
            if (left)
                return (IntPtr)HTLEFT;
            if (right)
                return (IntPtr)HTRIGHT;
            if (top)
                return (IntPtr)HTTOP;
            if (bottom)
                return (IntPtr)HTBOTTOM;

            return IntPtr.Zero;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            InitializeLeftReveal();
            StopScrolling();
            StartLibrarySynchronization();

            var panel = FindVisualChild<ArcTrackPanel>(TrackList);
            if (panel != null)
            {
                panel.BeginAnimation(
                    ArcTrackPanel.VerticalOffsetProperty,
                    null);
                panel.VerticalOffset = 0;
            }

            _tracksListOffset = 0;
            _albumsListOffset = 0;
            _albumListOffsets.Clear();
            _closedListFirstVisibleIndex = 0;
            _hasClosedListFirstVisibleIndex = false;

            TrackList.Opacity = 1;
            TrackList.IsHitTestVisible = true;

            VinylRotation.Angle =
                GetRotationAngleForPosition(VinylTransform.X);

            FocusMainRoot();
        }

        protected override void OnClosed(EventArgs e)
        {
            _closeTimer.Stop();
            _searchDebounceTimer.Stop();
            _windowMenuPointerLeaveTimer?.Stop();
            StopLibrarySynchronization();
            StopLeftReveal();

            if (_inputManagerHooked)
            {
                InputManager.Current.PreProcessInput -= InputManager_PreProcessInput;
                _inputManagerHooked = false;
            }

            StopScrolling();
            StopVinylMotion();

            base.OnClosed(e);
        }

        // ------------------------------------------------------------
        // ДВУХСТУПЕНЧАТОЕ МЕНЮ ОКНА
        // ------------------------------------------------------------
        private void MainWindow_PreviewMouseMove(
            object sender,
            MouseEventArgs e)
        {
            if (ActualWidth <= 0 || ActualHeight <= 0)
                return;

            Point position = e.GetPosition(this);

            UpdateLeftReveal(position);

            // Поисковая зона находится сверху по центру.
            bool insideSearchRevealZone =
                position.X >= (ActualWidth - SearchRevealWidth) / 2.0 &&
                position.X <= (ActualWidth + SearchRevealWidth) / 2.0 &&
                position.Y >= 0 &&
                position.Y <= SearchRevealHeight;

            if (insideSearchRevealZone)
            {
                ShowSearchBar();
                _closeTimer.Stop();

                // Зона поиска также является зоной возврата винила.
                // Если закрытие уже началось, мягко разворачиваем движение.
                if (_isVinylClosing)
                    OpenVinyl();
            }
            else if (!_searchBarPinned &&
                     string.IsNullOrWhiteSpace(SearchTextBox.Text) &&
                     !SearchTextBox.IsKeyboardFocusWithin &&
                     !SearchPanel.IsMouseOver)
            {
                HideSearchBar();
            }

            // Поиск и меню обрабатываются независимо: движение курсора
            // к центру экрана больше не мешает логике меню справа.
            bool insideMenuRevealZone =
                position.X >= ActualWidth - WindowMenuRevealWidth &&
                position.X <= ActualWidth &&
                position.Y >= 0 &&
                position.Y <= WindowMenuRevealHeight;

            if (insideMenuRevealZone && !_windowMenuIconVisible)
                ShowWindowMenuIcon();

            // Большая зона нужна только для появления кнопок.
            // Удерживать меню открытым должны сами иконки, а не пустое
            // пространство вокруг них.
            Point menuHostPosition = e.GetPosition(WindowMenuHost);

            bool pointerOverInfoIcon =
                IsPointerOverWindowMenuElement(
                    menuHostPosition,
                    InfoIconButton);

            bool pointerOverMenuIcon =
                IsPointerOverWindowMenuElement(
                    menuHostPosition,
                    WindowMenuIconButton);

            bool pointerOverMenuDropDown =
                IsPointerOverWindowMenuElement(
                    menuHostPosition,
                    WindowMenuDropDown);

            bool pointerOverSyncIcon =
                IsPointerOverWindowMenuElement(
                    menuHostPosition,
                    SyncIconButton);

            bool pointerOverAnyMenuIcon =
                pointerOverInfoIcon ||
                pointerOverMenuIcon ||
                pointerOverMenuDropDown ||
                pointerOverSyncIcon;

            bool pointerOverMenuBranch =
                pointerOverMenuIcon ||
                pointerOverMenuDropDown ||
                pointerOverSyncIcon;

            if (pointerOverMenuBranch)
                ShowWindowMenuDropDown();

            if (pointerOverAnyMenuIcon)
                CancelWindowMenuPointerLeave();
            else
                ScheduleWindowMenuPointerLeave();

            // Таймер считается от реального ухода курсора, в том числе
            // если это произошло во время анимации открытия. При этом
            // закрытие не начнётся посреди движения винила.
            bool pointerIsInSearch =
                insideSearchRevealZone ||
                SearchPanel.IsMouseOver ||
                SearchTextBox.IsKeyboardFocusWithin;

            bool pointerIsOnCover =
                IsPointerOverAlbumCoverInteractionArea();

            bool pointerIsInLeftZone = _pointerInLeftRevealZone;

            if (_isVinylOpen &&
                !_isVinylClosing &&
                !_isVinylAnimating &&
                !VinylPanel.IsMouseOver &&
                !pointerIsInSearch &&
                !pointerIsOnCover &&
                !pointerIsInLeftZone &&
                !_closeTimer.IsEnabled)
            {
                _closeTimer.Interval = TimeSpan.FromSeconds(AutoHideDelay);
                _closeTimer.Start();
            }
            else if (_isVinylAnimating ||
                     VinylPanel.IsMouseOver ||
                     pointerIsInSearch ||
                     pointerIsOnCover ||
                     pointerIsInLeftZone)
            {
                // Пока винил выкатывается или возвращается, автозакрытие
                // не запускаем. Иначе он может начать закрываться прямо
                // перед тем, как его поверхность попадёт под курсор.
                _closeTimer.Stop();
            }
        }

        private void MainWindow_MouseLeave(
            object sender,
            MouseEventArgs e)
        {
            CancelLeftRevealOnMouseLeave();

            if (!_syncPopupVisible)
                ScheduleWindowMenuPointerLeave();

            if (!_searchBarPinned &&
                string.IsNullOrWhiteSpace(SearchTextBox.Text) &&
                !SearchTextBox.IsKeyboardFocusWithin)
            {
                HideSearchBar();
            }
        }

        // ------------------------------------------------------------
        // МЕНЮ ОКНА И ОБРАБОТКА КЛИКОВ
        // ------------------------------------------------------------
        private void ShowWindowMenuIcon()
        {
            CancelWindowMenuHide();
            CancelWindowMenuPointerLeave();

            if (_windowMenuIconVisible)
                return;

            _windowMenuIconVisible = true;
            _windowMenuIconAnimationVersion++;

            AnimateTopIconIn(
                InfoIconButton,
                InfoIconScaleTransform);
            AnimateTopIconIn(
                WindowMenuIconButton,
                WindowMenuIconScaleTransform);
        }

        private bool IsPointerOverWindowMenuElement(
            Point hostPosition,
            FrameworkElement element)
        {
            if (element.Visibility != Visibility.Visible ||
                element.RenderSize.Width <= 0 ||
                element.RenderSize.Height <= 0)
            {
                return false;
            }

            Point elementPosition =
                element.TranslatePoint(
                    new Point(0, 0),
                    WindowMenuHost);

            Rect elementBounds =
                new Rect(
                    elementPosition,
                    element.RenderSize);

            return elementBounds.Contains(hostPosition);
        }


        private bool IsPointerOverAnyWindowMenuElement(
            Point hostPosition)
        {
            return
                IsPointerOverWindowMenuElement(hostPosition, InfoIconButton) ||
                IsPointerOverWindowMenuElement(hostPosition, WindowMenuIconButton) ||
                IsPointerOverWindowMenuElement(hostPosition, WindowMenuDropDown) ||
                IsPointerOverWindowMenuElement(hostPosition, SyncIconButton);
        }


        private void ScheduleWindowMenuPointerLeave()
        {
            _windowMenuPointerLeaveTimer ??=
                new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(80)
                };

            if (_windowMenuPointerLeaveTimer.IsEnabled)
                return;

            _windowMenuPointerLeaveTimer.Tick -=
                WindowMenuPointerLeaveTimer_Tick;

            _windowMenuPointerLeaveTimer.Tick +=
                WindowMenuPointerLeaveTimer_Tick;

            _windowMenuPointerLeaveTimer.Start();
        }


        private void CancelWindowMenuPointerLeave()
        {
            _windowMenuPointerLeaveTimer?.Stop();
        }


        private void WindowMenuPointerLeaveTimer_Tick(
            object? sender,
            EventArgs e)
        {
            _windowMenuPointerLeaveTimer?.Stop();

            Point menuHostPosition =
                Mouse.GetPosition(WindowMenuHost);

            if (SyncPopupPanel.IsMouseOver ||
                IsPointerOverAnyWindowMenuElement(menuHostPosition))
            {
                return;
            }

            if (_syncPopupVisible)
                HideSyncPopup();
            else
                HideWindowMenuCompletely();
        }


        private static void ScheduleMenuTransitionStep(
            Action action)
        {
            var timer =
                new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(80)
                };

            EventHandler tickHandler = null!;

            tickHandler = (_, _) =>
            {
                timer.Stop();
                timer.Tick -= tickHandler;
                action();
            };

            timer.Tick += tickHandler;
            timer.Start();
        }


        private static void AnimateTopIconIn(
            FrameworkElement element,
            ScaleTransform scale,
            Action? completed = null)
        {
            double currentOpacity = element.Opacity;
            double currentScaleX = scale.ScaleX;
            double currentScaleY = scale.ScaleY;

            element.BeginAnimation(UIElement.OpacityProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            var fade = new DoubleAnimation
            {
                From = currentOpacity,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(300),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            var scaleX = new DoubleAnimation
            {
                From = currentScaleX,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(360),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            var scaleY = new DoubleAnimation
            {
                From = currentScaleY,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(360),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            if (completed != null)
                scaleY.Completed += (_, _) => completed();

            element.BeginAnimation(UIElement.OpacityProperty, fade);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
        }

        private void ShowWindowMenuDropDown()
        {
            CancelWindowMenuHide();
            CancelWindowMenuPointerLeave();

            if (_windowMenuDropDownVisible)
                return;

            _windowMenuDropDownVisible = true;
            int animationVersion =
                ++_windowMenuDropDownAnimationVersion;

            WindowMenuDropDown.Visibility = Visibility.Visible;
            WindowMenuDropDown.IsHitTestVisible = true;

            AnimateTopIconIn(
                WindowMenuDropDown,
                WindowMenuDropDownScaleTransform);

            // Папка начинает появляться вскоре после крестика,
            // не дожидаясь завершения его анимации.
            ScheduleMenuTransitionStep(() =>
            {
                if (animationVersion == _windowMenuDropDownAnimationVersion &&
                    _windowMenuDropDownVisible)
                {
                    ShowSyncIconButton();
                }
            });
        }


        private void HideWindowMenuDropDown(
            Action? completed = null)
        {
            if (WindowMenuDropDown.Visibility == Visibility.Collapsed)
            {
                _windowMenuDropDownVisible = false;
                completed?.Invoke();
                return;
            }

            _windowMenuDropDownVisible = false;
            int animationVersion =
                ++_windowMenuDropDownAnimationVersion;

            AnimateTopIconOut(
                WindowMenuDropDown,
                WindowMenuDropDownScaleTransform,
                () =>
                {
                    if (animationVersion == _windowMenuDropDownAnimationVersion &&
                        !_windowMenuDropDownVisible)
                    {
                        WindowMenuDropDown.Visibility = Visibility.Collapsed;
                        WindowMenuDropDown.IsHitTestVisible = false;
                        completed?.Invoke();
                    }
                });
        }


        private void CancelWindowMenuHide()
        {
            if (!_windowMenuHideInProgress)
                return;

            _windowMenuHideInProgress = false;
            _windowMenuHideAnimationVersion++;
        }


        private void HideWindowMenuCompletely()
        {
            if (_windowMenuHideInProgress ||
                (!_windowMenuIconVisible &&
                 !_windowMenuDropDownVisible &&
                 !_syncIconVisible &&
                 SyncIconButton.Visibility == Visibility.Collapsed))
            {
                return;
            }

            _windowMenuHideInProgress = true;
            int hideAnimationVersion =
                ++_windowMenuHideAnimationVersion;

            _windowMenuIconVisible = false;
            _windowMenuIconAnimationVersion++;

            // Сразу помечаем дочернее меню скрывающимся, чтобы повторное
            // наведение могло отменить закрытие даже в первые миллисекунды.
            _windowMenuDropDownVisible = false;
            _windowMenuDropDownAnimationVersion++;

            // Закрытие идёт в обратном порядке, но соседние этапы
            // запускаются с небольшим интервалом и перекрываются.
            HideSyncIconButton();

            ScheduleMenuTransitionStep(() =>
            {
                if (hideAnimationVersion != _windowMenuHideAnimationVersion ||
                    !_windowMenuHideInProgress)
                {
                    return;
                }

                HideWindowMenuDropDown();

                ScheduleMenuTransitionStep(() =>
                {
                    if (hideAnimationVersion != _windowMenuHideAnimationVersion ||
                        !_windowMenuHideInProgress)
                    {
                        return;
                    }

                    AnimateTopIconOut(
                        InfoIconButton,
                        InfoIconScaleTransform);

                    AnimateTopIconOut(
                        WindowMenuIconButton,
                        WindowMenuIconScaleTransform,
                        () =>
                        {
                            if (hideAnimationVersion == _windowMenuHideAnimationVersion &&
                                _windowMenuHideInProgress &&
                                !_windowMenuIconVisible)
                            {
                                _windowMenuHideInProgress = false;
                            }
                        });
                });
            });
        }


        private static void AnimateTopIconOut(
            FrameworkElement element,
            ScaleTransform scale,
            Action? completed = null)
        {
            var fade = new DoubleAnimation
            {
                From = element.Opacity,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
                }
            };

            var scaleX = new DoubleAnimation
            {
                From = scale.ScaleX,
                To = 0.94,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
                }
            };

            var scaleY = new DoubleAnimation
            {
                From = scale.ScaleY,
                To = 0.94,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
                }
            };

            if (completed != null)
                scaleY.Completed += (_, _) => completed();

            element.BeginAnimation(UIElement.OpacityProperty, fade);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
        }

        private void CloseApplication_Click(
            object sender,
            RoutedEventArgs e)
        {
            Close();
        }

        private void MainRootGrid_MouseLeftButtonDown(
            object sender,
            MouseButtonEventArgs e)
        {
            DependencyObject? source = e.OriginalSource as DependencyObject;

            bool clickInsideInteractiveSurface =
                IsElementWithin(source, SearchPanel) ||
                IsElementWithin(source, WindowMenuHost) ||
                IsElementWithin(source, AlbumCover) ||
                IsInsideButton(source);

            if (!clickInsideInteractiveSurface)
            {
                bool dismissedSearch = DismissSearchBarFromBackgroundClick();
                if (dismissedSearch)
                {
                    e.Handled = true;
                    FocusMainRoot();
                    return;
                }
            }

            // Перемещение окна разрешено только при щелчке непосредственно
            // по свободному фону, а не по содержимому интерфейса.
            if (!ReferenceEquals(source, MainRootGrid) ||
                e.ButtonState != MouseButtonState.Pressed ||
                clickInsideInteractiveSurface)
            {
                return;
            }

            e.Handled = true;
            DragMove();
        }

        private static bool IsInsideButton(DependencyObject? element)
        {
            DependencyObject? current = element;
            while (current != null)
            {
                if (current is Button)
                    return true;

                DependencyObject? parent = null;
                if (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
                    parent = VisualTreeHelper.GetParent(current);
                parent ??= LogicalTreeHelper.GetParent(current);
                current = parent;
            }

            return false;
        }

        private bool DismissSearchBarFromBackgroundClick()
        {
            bool hadSearch =
                _searchBarVisible ||
                _searchBarPinned ||
                !string.IsNullOrWhiteSpace(SearchTextBox.Text) ||
                SearchTextBox.IsKeyboardFocusWithin;

            if (!hadSearch)
                return false;

            _searchBarPinned = false;
            _searchOpenedByTyping = false;
            _searchDebounceTimer.Stop();

            _suppressSearchTextChanged = true;
            SearchTextBox.Clear();
            _suppressSearchTextChanged = false;
            SearchPlaceholder.Visibility = Visibility.Visible;

            _pendingSearchQuery = string.Empty;
            _lastAppliedSearchQuery = string.Empty;
            _currentSearchQuery = string.Empty;

            FocusMainRoot();
            HideSearchBar();

            // Если курсор уже находится вне винила и зоны поиска,
            // запускаем короткий штатный таймер автоскрытия.
            if (_isVinylOpen &&
                !VinylPanel.IsMouseOver &&
                !IsPointerInSearchRevealZone() &&
                !SearchPanel.IsMouseOver)
            {
                _closeTimer.Interval = TimeSpan.FromSeconds(AutoHideDelay);
                _closeTimer.Stop();
                _closeTimer.Start();
            }

            return true;
        }
    }
}