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

        private DispatcherTimer? _windowMenuSubmenuCloseTimer;
        private bool _windowMenuSubmenuHideInProgress;
        private int _windowMenuSubmenuHideVersion;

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

            // DXGI-устройство подготавливается в фоне заранее, до первой
            // анимации, чтобы инициализация захвата не отняла её первые кадры.
            _vinylDisplayCapture.Initialize(
                new WindowInteropHelper(this).Handle,
                ShowVinylDisplayCaptureSummary);
        }

        private void ShowVinylDisplayCaptureSummary(string summary)
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;

            Dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                new Action(() =>
                {
                    if (!IsLoaded || !IsVisible || Dispatcher.HasShutdownStarted)
                        return;

                    var dialog = new Window
                    {
                        Title = "playerr — диагностика движения пластинки",
                        Owner = this,
                        WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        Width = 900,
                        Height = 700,
                        MinWidth = 640,
                        MinHeight = 420,
                        ResizeMode = ResizeMode.CanResize,
                        ShowInTaskbar = false,
                        Background = new SolidColorBrush(Color.FromRgb(25, 25, 28)),
                        Foreground = new SolidColorBrush(Color.FromRgb(235, 235, 238))
                    };

                    var root = new Grid
                    {
                        Margin = new Thickness(14)
                    };
                    root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                    var output = new TextBox
                    {
                        Text = summary,
                        IsReadOnly = true,
                        AcceptsReturn = true,
                        AcceptsTab = true,
                        TextWrapping = TextWrapping.NoWrap,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 13,
                        Padding = new Thickness(12),
                        Background = new SolidColorBrush(Color.FromRgb(17, 17, 19)),
                        Foreground = new SolidColorBrush(Color.FromRgb(225, 225, 230)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(67, 67, 74)),
                        BorderThickness = new Thickness(1)
                    };
                    Grid.SetRow(output, 0);
                    root.Children.Add(output);

                    var buttons = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 12, 0, 0)
                    };

                    var copyButton = new Button
                    {
                        Content = "Копировать всё",
                        MinWidth = 150,
                        Height = 34,
                        Margin = new Thickness(0, 0, 8, 0),
                        Padding = new Thickness(12, 4, 12, 4)
                    };
                    copyButton.Click += (_, _) =>
                    {
                        try
                        {
                            Clipboard.SetText(output.Text);
                            copyButton.Content = "Скопировано";
                        }
                        catch (Exception exception)
                        {
                            MessageBox.Show(
                                dialog,
                                "Не удалось скопировать текст.\n\n" + exception.Message,
                                "playerr",
                                MessageBoxButton.OK,
                                MessageBoxImage.Warning);
                        }
                    };
                    buttons.Children.Add(copyButton);

                    var closeButton = new Button
                    {
                        Content = "Закрыть",
                        MinWidth = 110,
                        Height = 34,
                        Padding = new Thickness(12, 4, 12, 4),
                        IsCancel = true
                    };
                    closeButton.Click += (_, _) => dialog.Close();
                    buttons.Children.Add(closeButton);

                    Grid.SetRow(buttons, 1);
                    root.Children.Add(buttons);

                    dialog.Content = root;
                    dialog.ShowDialog();
                }));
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

            RequestVisibleArtworkRefresh();
            FocusMainRoot();
        }

        protected override void OnClosed(EventArgs e)
        {
            _closeTimer.Stop();
            _searchDebounceTimer.Stop();
            _windowMenuSubmenuCloseTimer?.Stop();
            StopLibrarySynchronization();
            StopLeftReveal();

            if (_inputManagerHooked)
            {
                InputManager.Current.PreProcessInput -= InputManager_PreProcessInput;
                _inputManagerHooked = false;
            }

            StopScrolling();
            StopVinylMotion();
            _vinylDisplayCapture.Dispose();
            DisposePlayback();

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

            UpdateVolumePanelReveal(position);
            UpdatePlaybackTimelineReveal(position);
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

            bool pointerOverMenuIcon =
                IsPointerOverWindowMenuIcon(position);

            bool pointerOverMenuBranch =
                IsPointerOverWindowMenuBranch(position);

            // Сначала отменяем уже начавшееся закрытие, и только после
            // этого запускаем обычную механику появления кнопок.
            if (pointerOverMenuBranch)
                KeepWindowMenuSubmenuOpen();

            if (insideMenuRevealZone)
            {
                ShowWindowMenuIcon();

                if (pointerOverMenuIcon)
                    ShowWindowMenuDropDown();
            }
            else
            {
                if (!_syncPopupVisible)
                    HideWindowMenuCompletely();
            }

            // Если курсор остался в общей зоне показа, но ушёл с меню,
            // крестика, папки и окна синхронизации — сворачиваем подменю.
            if (!pointerOverMenuBranch &&
                insideMenuRevealZone &&
                (_windowMenuDropDownVisible ||
                 _syncIconVisible ||
                 WindowMenuDropDown.Visibility == Visibility.Visible ||
                 SyncIconButton.Visibility == Visibility.Visible))
            {
                ScheduleWindowMenuSubmenuClose();
            }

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

            if (!VolumeSlider.IsMouseCaptureWithin)
                SetVolumePanelVisible(false);

            SetPlaybackTimelineVisible(false);

            if (!_syncPopupVisible)
                HideWindowMenuCompletely();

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

        private bool IsPointerOverWindowMenuIcon(Point position)
        {
            double iconLeft =
                ActualWidth - WindowMenuRightMargin - WindowMenuIconWidth;
            double iconRight =
                iconLeft + WindowMenuIconWidth;
            double iconTop =
                WindowMenuTopMargin;
            double iconBottom =
                iconTop + WindowMenuIconHeight;

            return
                position.X >= iconLeft &&
                position.X <= iconRight &&
                position.Y >= iconTop &&
                position.Y <= iconBottom;
        }


        private bool IsPointerOverWindowMenuBranch(Point position)
        {
            return
                IsPointerOverWindowMenuIcon(position) ||
                WindowMenuDropDown.IsMouseOver ||
                SyncIconButton.IsMouseOver ||
                SyncPopupPanel.IsMouseOver;
        }


        private bool IsPointerInsideWindowMenuRevealZone(Point position)
        {
            return
                position.X >= ActualWidth - WindowMenuRevealWidth &&
                position.X <= ActualWidth &&
                position.Y >= 0 &&
                position.Y <= WindowMenuRevealHeight;
        }


        private void ScheduleWindowMenuSubmenuClose()
        {
            _windowMenuSubmenuCloseTimer ??=
                new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(80)
                };

            // Не перезапускаем отсчёт на каждом движении курсора.
            if (_windowMenuSubmenuCloseTimer.IsEnabled)
                return;

            _windowMenuSubmenuCloseTimer.Tick -=
                WindowMenuSubmenuCloseTimer_Tick;

            _windowMenuSubmenuCloseTimer.Tick +=
                WindowMenuSubmenuCloseTimer_Tick;

            _windowMenuSubmenuCloseTimer.Start();
        }


        private void CancelWindowMenuSubmenuClose()
        {
            _windowMenuSubmenuCloseTimer?.Stop();
        }


        private void WindowMenuSubmenuCloseTimer_Tick(
            object? sender,
            EventArgs e)
        {
            _windowMenuSubmenuCloseTimer?.Stop();

            Point position = Mouse.GetPosition(this);

            if (_syncPopupVisible ||
                IsPointerOverWindowMenuBranch(position))
            {
                return;
            }

            HideWindowMenuSubmenu();
        }


        private void KeepWindowMenuSubmenuOpen()
        {
            bool closingInProgress =
                _windowMenuHideInProgress ||
                _windowMenuSubmenuHideInProgress;

            CancelWindowMenuSubmenuClose();

            if (!closingInProgress)
                return;

            CancelWindowMenuHide();
            CancelWindowMenuSubmenuHide();

            // Если закрытие уже успело начаться, мягко разворачиваем
            // только те элементы, которые действительно начали скрываться.
            if (_windowMenuDropDownVisible)
            {
                if (!_syncIconVisible)
                    ShowSyncIconButton();
            }
            else
            {
                ShowWindowMenuDropDown();
            }
        }


        private void CancelWindowMenuSubmenuHide()
        {
            if (!_windowMenuSubmenuHideInProgress)
                return;

            _windowMenuSubmenuHideInProgress = false;
            _windowMenuSubmenuHideVersion++;
        }


        private static void ScheduleMenuAnimationStep(Action action)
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


        private void HideWindowMenuSubmenu()
        {
            if (_windowMenuHideInProgress ||
                _windowMenuSubmenuHideInProgress ||
                _syncPopupVisible)
            {
                return;
            }

            if (!_windowMenuDropDownVisible &&
                !_syncIconVisible &&
                WindowMenuDropDown.Visibility == Visibility.Collapsed &&
                SyncIconButton.Visibility == Visibility.Collapsed)
            {
                return;
            }

            _windowMenuSubmenuHideInProgress = true;
            int hideVersion =
                ++_windowMenuSubmenuHideVersion;

            // Сохраняем исходный порядок: папка → крестик.
            // Крестик начинает исчезать через 80 мс, не дожидаясь,
            // пока полностью закончится анимация папки.
            HideSyncIconButton();

            ScheduleMenuAnimationStep(() =>
            {
                if (hideVersion != _windowMenuSubmenuHideVersion ||
                    !_windowMenuSubmenuHideInProgress)
                {
                    return;
                }

                if (IsPointerOverWindowMenuBranch(Mouse.GetPosition(this)))
                {
                    KeepWindowMenuSubmenuOpen();
                    return;
                }

                HideWindowMenuDropDown(() =>
                {
                    if (hideVersion == _windowMenuSubmenuHideVersion)
                        _windowMenuSubmenuHideInProgress = false;
                });
            });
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

            if (_windowMenuDropDownVisible)
                return;

            _windowMenuDropDownVisible = true;
            int animationVersion =
                ++_windowMenuDropDownAnimationVersion;

            WindowMenuDropDown.Visibility = Visibility.Visible;
            WindowMenuDropDown.IsHitTestVisible = true;

            // Папка начинает появляться с небольшой задержкой,
            // не дожидаясь полного завершения анимации крестика.
            AnimateTopIconIn(
                WindowMenuDropDown,
                WindowMenuDropDownScaleTransform);

            ScheduleMenuAnimationStep(() =>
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
            CancelWindowMenuSubmenuClose();
            CancelWindowMenuSubmenuHide();

            if (_windowMenuHideInProgress ||
                (!_windowMenuIconVisible &&
                 !_windowMenuDropDownVisible &&
                 !_syncIconVisible &&
                 SyncIconButton.Visibility == Visibility.Collapsed))
            {
                return;
            }

            // Запоминаем, было ли подменю действительно показано.
            // Если пользователь только зашёл в зону показа верхних кнопок,
            // не нужно ждать интервалы скрытия несуществующих иконок.
            bool hasVisibleSubmenuIcons =
                _windowMenuDropDownVisible ||
                _syncIconVisible ||
                WindowMenuDropDown.Visibility != Visibility.Collapsed ||
                SyncIconButton.Visibility != Visibility.Collapsed;

            _windowMenuHideInProgress = true;
            int hideAnimationVersion =
                ++_windowMenuHideAnimationVersion;

            _windowMenuIconVisible = false;
            _windowMenuIconAnimationVersion++;

            if (!hasVisibleSubmenuIcons)
            {
                // Курсор покинул зону, не наведясь на меню:
                // верхние кнопки начинают скрываться сразу.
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

                return;
            }

            // Если подменю было открыто, сохраняем прежний порядок:
            // папка → крестик → верхние кнопки.
            HideSyncIconButton();

            ScheduleMenuAnimationStep(() =>
            {
                if (hideAnimationVersion != _windowMenuHideAnimationVersion ||
                    !_windowMenuHideInProgress)
                {
                    return;
                }

                HideWindowMenuDropDown();

                ScheduleMenuAnimationStep(() =>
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
            // Точная обратная версия AnimateTopIconIn:
            // те же длительности и масштаб, но движение EaseIn к исходному состоянию.
            double currentOpacity = element.Opacity;
            double currentScaleX = scale.ScaleX;
            double currentScaleY = scale.ScaleY;

            element.BeginAnimation(UIElement.OpacityProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            var fade = new DoubleAnimation
            {
                From = currentOpacity,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(300),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            var scaleX = new DoubleAnimation
            {
                From = currentScaleX,
                To = 0.97,
                Duration = TimeSpan.FromMilliseconds(360),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            var scaleY = new DoubleAnimation
            {
                From = currentScaleY,
                To = 0.97,
                Duration = TimeSpan.FromMilliseconds(360),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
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
                IsElementWithin(source, VolumeGlassPanel) ||
                IsElementWithin(source, PlaybackTimelineHitArea) ||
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