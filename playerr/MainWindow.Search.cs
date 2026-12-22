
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
        // Поиск не запускает тяжёлое обновление библиотеки,
        // пока поисковая панель выполняет анимацию появления.
        private bool _searchBarOpening;

        // ------------------------------------------------------------
        // ПОИСК: ПОЯВЛЕНИЕ, ВВОД И ПОИСК ПО ТЕКУЩЕЙ БИБЛИОТЕКЕ
        // ------------------------------------------------------------

        private bool IsPointerInSearchRevealZone()
        {
            Point position = Mouse.GetPosition(this);

            return position.X >= (ActualWidth - SearchRevealWidth) / 2.0 &&
                   position.X <= (ActualWidth + SearchRevealWidth) / 2.0 &&
                   position.Y >= 0 &&
                   position.Y <= SearchRevealHeight;
        }

        private bool IsPointerOverAlbumCoverInteractionArea()
        {
            if (AlbumCover == null ||
                AlbumCover.ActualWidth <= 0 ||
                AlbumCover.ActualHeight <= 0)
            {
                return false;
            }

            // Во время выезда обложка смещается влево примерно на 65 px.
            // Небольшой буфер справа удерживает курсор в безопасной зоне,
            // если он остаётся на прежней правой границе обложки, пока винил
            // проходит под ним. Это предотвращает ложное автозакрытие.
            Point position = Mouse.GetPosition(AlbumCover);
            const double rightHoverBuffer = 75.0;

            return position.X >= 0 &&
                   position.X <= AlbumCover.ActualWidth + rightHoverBuffer &&
                   position.Y >= 0 &&
                   position.Y <= AlbumCover.ActualHeight;
        }


        private void ShowSearchBar()
        {
            if (!string.IsNullOrWhiteSpace(SearchTextBox.Text))
                _searchBarPinned = true;

            if (_searchBarVisible)
                return;

            _searchBarVisible = true;
            int animationVersion = ++_searchBarAnimationVersion;
            _searchBarOpening = true;

            // Сначала запоминаем фактическое положение панели, включая значения,
            // которые сейчас задаются ещё работающими часами анимации.
            double currentOpacity = SearchPanel.Opacity;
            double currentScaleX = SearchPanelScaleTransform.ScaleX;
            double currentScaleY = SearchPanelScaleTransform.ScaleY;
            double currentY = SearchPanelTranslateTransform.Y;

            SearchPanel.Visibility = Visibility.Visible;
            SearchPanel.IsHitTestVisible = true;

            // Фиксируем текущие значения как базовые до удаления старых анимаций.
            // Благодаря этому при повторном открытии панель не перескакивает
            // в исходную точку, а продолжает движение с текущего положения.
            SearchPanel.SetCurrentValue(UIElement.OpacityProperty, currentOpacity);
            SearchPanelScaleTransform.SetCurrentValue(
                ScaleTransform.ScaleXProperty, currentScaleX);
            SearchPanelScaleTransform.SetCurrentValue(
                ScaleTransform.ScaleYProperty, currentScaleY);
            SearchPanelTranslateTransform.SetCurrentValue(
                TranslateTransform.YProperty, currentY);

            SearchPanel.BeginAnimation(UIElement.OpacityProperty, null);
            SearchPanelScaleTransform.BeginAnimation(
                ScaleTransform.ScaleXProperty, null);
            SearchPanelScaleTransform.BeginAnimation(
                ScaleTransform.ScaleYProperty, null);
            SearchPanelTranslateTransform.BeginAnimation(
                TranslateTransform.YProperty, null);

            // Все части панели завершают появление одновременно.
            var fade = new DoubleAnimation
            {
                From = currentOpacity,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(440),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            var scaleX = new DoubleAnimation
            {
                From = currentScaleX,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(440),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            var scaleY = new DoubleAnimation
            {
                From = currentScaleY,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(440),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            var slide = new DoubleAnimation
            {
                From = currentY,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(440),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            fade.Completed += (_, _) =>
            {
                if (animationVersion != _searchBarAnimationVersion ||
                    !_searchBarVisible)
                {
                    return;
                }

                _searchBarOpening = false;

                // Если первый символ уже запустил таймер поиска во время
                // появления панели, начинаем обработку только после анимации.
                if (_searchUpdateRequested &&
                    !_searchDebounceTimer.IsEnabled)
                {
                    _searchUpdateRequested = false;
                    _ = ProcessPendingSearchAsync();
                }
            };

            SearchPanel.BeginAnimation(UIElement.OpacityProperty, fade);
            SearchPanelScaleTransform.BeginAnimation(
                ScaleTransform.ScaleXProperty, scaleX);
            SearchPanelScaleTransform.BeginAnimation(
                ScaleTransform.ScaleYProperty, scaleY);
            SearchPanelTranslateTransform.BeginAnimation(
                TranslateTransform.YProperty, slide);
        }

        private void HideSearchBar()
        {
            if (!_searchBarVisible ||
                _searchBarPinned ||
                SearchTextBox.IsKeyboardFocusWithin)
            {
                return;
            }

            _searchBarVisible = false;
            int animationVersion = ++_searchBarAnimationVersion;
            _searchBarOpening = false;

            SearchPanel.IsHitTestVisible = false;

            var fade = new DoubleAnimation
            {
                From = SearchPanel.Opacity,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(210),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            var scaleX = new DoubleAnimation
            {
                From = SearchPanelScaleTransform.ScaleX,
                To = 0.72,
                Duration = TimeSpan.FromMilliseconds(250),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            var scaleY = new DoubleAnimation
            {
                From = SearchPanelScaleTransform.ScaleY,
                To = 0.70,
                Duration = TimeSpan.FromMilliseconds(250),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            var slide = new DoubleAnimation
            {
                From = SearchPanelTranslateTransform.Y,
                To = -78.0,
                Duration = TimeSpan.FromMilliseconds(230),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            fade.Completed += (_, _) =>
            {
                if (animationVersion == _searchBarAnimationVersion &&
                    !_searchBarVisible)
                {
                    SearchPanel.Visibility = Visibility.Collapsed;
                }
            };

            SearchPanel.BeginAnimation(UIElement.OpacityProperty, fade);
            SearchPanelScaleTransform.BeginAnimation(
                ScaleTransform.ScaleXProperty, scaleX);
            SearchPanelScaleTransform.BeginAnimation(
                ScaleTransform.ScaleYProperty, scaleY);
            SearchPanelTranslateTransform.BeginAnimation(
                TranslateTransform.YProperty, slide);
        }

        private void SearchIcon_MouseLeftButtonDown(
            object sender,
            MouseButtonEventArgs e)
        {
            SearchTextBox.Focus();
            Keyboard.Focus(SearchTextBox);
            e.Handled = true;
        }

        private void SearchTextBox_GotKeyboardFocus(
            object sender,
            KeyboardFocusChangedEventArgs e)
        {
            _searchBarPinned = true;
            _searchClosingWithVinyl = false;
            ShowSearchBar();
            _closeTimer.Stop();
        }

        private void SearchTextBox_TextChanged(
            object sender,
            TextChangedEventArgs e)
        {
            if (_suppressSearchTextChanged)
                return;

            bool hasText = !string.IsNullOrWhiteSpace(SearchTextBox.Text);

            SearchPlaceholder.Visibility =
                hasText ? Visibility.Collapsed : Visibility.Visible;

            // Набранный запрос фиксирует поисковую строку на экране.
            // Уход курсора с самой плашки больше не скрывает введённый текст.
            if (hasText)
                _searchBarPinned = true;

            _pendingSearchQuery = SearchTextBox.Text.Trim();
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        }

        private void MainWindow_PreviewTextInput(
            object sender,
            TextCompositionEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Text))
                return;

            // Если WPF уже направил композицию непосредственно в TextBox,
            // не вмешиваемся: он сам вставит символ в правильной раскладке.
            if (_searchBarVisible &&
                SearchTextBox.IsKeyboardFocusWithin &&
                IsElementWithin(e.OriginalSource as DependencyObject, SearchTextBox))
            {
                return;
            }

            // Резервный путь нужен на случай, когда фокус был перенесён
            // внутри PreviewKeyDown, но текущая композиция всё ещё пришла
            // от прежнего элемента.
            BeginSearchInputFromKeyboard(e.Text);
            e.Handled = true;
        }

        private static bool IsElementWithin(
            DependencyObject? element,
            DependencyObject ancestor)
        {
            DependencyObject? current = element;

            while (current != null)
            {
                if (ReferenceEquals(current, ancestor))
                    return true;

                DependencyObject? parent = null;

                if (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
                    parent = VisualTreeHelper.GetParent(current);

                parent ??= LogicalTreeHelper.GetParent(current);
                current = parent;
            }

            return false;
        }

        private static bool IsPotentialTextEntryKey(Key key)
        {
            if ((key >= Key.A && key <= Key.Z) ||
                (key >= Key.D0 && key <= Key.D9) ||
                (key >= Key.NumPad0 && key <= Key.NumPad9))
            {
                return true;
            }

            return key switch
            {
                Key.Space => true,
                Key.Oem1 => true,
                Key.OemPlus => true,
                Key.OemComma => true,
                Key.OemMinus => true,
                Key.OemPeriod => true,
                Key.Oem2 => true,
                Key.Oem3 => true,
                Key.Oem4 => true,
                Key.Oem5 => true,
                Key.Oem6 => true,
                Key.Oem7 => true,
                Key.Oem8 => true,
                Key.Oem102 => true,
                Key.Add => true,
                Key.Subtract => true,
                Key.Multiply => true,
                Key.Divide => true,
                Key.Decimal => true,
                Key.Separator => true,
                Key.DeadCharProcessed => true,
                Key.ImeProcessed => true,
                _ => false
            };
        }

        private void BeginSearchInputFromKeyboard(string text)
        {
            if (string.IsNullOrEmpty(text) ||
                (string.IsNullOrWhiteSpace(text) &&
                 string.IsNullOrEmpty(SearchTextBox.Text)))
            {
                return;
            }

            _searchOpenedByTyping = true;
            _searchBarPinned = true;
            _searchClosingWithVinyl = false;
            _closeTimer.Stop();

            ShowSearchBar();

            bool alreadyFocused = SearchTextBox.IsKeyboardFocusWithin;
            int insertionStart = alreadyFocused
                ? SearchTextBox.SelectionStart
                : SearchTextBox.Text.Length;
            int selectionLength = alreadyFocused
                ? SearchTextBox.SelectionLength
                : 0;

            SearchTextBox.Focusable = true;
            SearchTextBox.Focus();
            Keyboard.Focus(SearchTextBox);

            insertionStart = Math.Max(
                0,
                Math.Min(insertionStart, SearchTextBox.Text.Length));

            selectionLength = Math.Max(
                0,
                Math.Min(selectionLength, SearchTextBox.Text.Length - insertionStart));

            SearchTextBox.Select(insertionStart, selectionLength);
            SearchTextBox.SelectedText = text;
            SearchTextBox.CaretIndex = insertionStart + text.Length;

            SearchPlaceholder.Visibility =
                string.IsNullOrWhiteSpace(SearchTextBox.Text)
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            _pendingSearchQuery = SearchTextBox.Text.Trim();
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        }

        private void MainWindow_PreviewKeyDown(
            object sender,
            KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (!(_searchBarPinned ||
                      _searchBarVisible ||
                      _isSearchMode))
                {
                    return;
                }

                _searchBarPinned = false;
                _searchOpenedByTyping = false;

                if (!string.IsNullOrEmpty(SearchTextBox.Text))
                {
                    SearchTextBox.Clear();
                    _pendingSearchQuery = string.Empty;
                    _searchDebounceTimer.Stop();
                    _searchDebounceTimer.Start();
                }
                else
                {
                    _pendingSearchQuery = string.Empty;
                    _searchDebounceTimer.Stop();
                    _ = ProcessPendingSearchAsync();
                }

                HideSearchBarAfterEscape();
                FocusMainRoot();
                e.Handled = true;
                return;
            }

            // Когда окно вернуло фокус после закрытия поиска/пластинки,
            // сначала переводим его в строку поиска на самом PreviewKeyDown.
            // Сам символ не извлекаем из Key: его вставляет WPF TextBox,
            // поэтому сохраняются раскладка, Shift, AltGr и IME.
            if (_searchBarVisible && SearchTextBox.IsKeyboardFocusWithin)
                return;

            Key inputKey = e.Key == Key.System ? e.SystemKey : e.Key;

            if (!IsPotentialTextEntryKey(inputKey))
                return;

            bool altGr =
                Keyboard.IsKeyDown(Key.RightAlt) &&
                (Keyboard.IsKeyDown(Key.LeftCtrl) ||
                 Keyboard.IsKeyDown(Key.RightCtrl));

            ModifierKeys forbiddenModifiers =
                ModifierKeys.Control |
                ModifierKeys.Alt |
                ModifierKeys.Windows;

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

            PrepareSearchForKeyboardInput();
        }

        private void PrepareSearchForKeyboardInput()
        {
            _searchOpenedByTyping = true;
            _searchBarPinned = true;
            _searchClosingWithVinyl = false;
            _closeTimer.Stop();

            ShowSearchBar();

            SearchTextBox.Focusable = true;
            SearchTextBox.Focus();
            Keyboard.Focus(SearchTextBox);
            SearchTextBox.CaretIndex = SearchTextBox.Text.Length;
        }

        private void FocusMainRoot()
        {
            if (MainRootGrid == null)
                return;

            MainRootGrid.Focusable = true;

            if (SearchTextBox != null && SearchTextBox.IsKeyboardFocusWithin)
                Keyboard.ClearFocus();

            FocusManager.SetFocusedElement(this, MainRootGrid);
            MainRootGrid.Focus();
            Keyboard.Focus(MainRootGrid);
        }

        private void HideSearchBarAfterEscape()
        {
            _searchBarPinned = false;

            FocusMainRoot();

            if (_searchBarVisible)
            {
                _searchBarVisible = false;
                int animationVersion = ++_searchBarAnimationVersion;
                _searchBarOpening = false;

                SearchPanel.IsHitTestVisible = false;

                var fade = new DoubleAnimation
                {
                    To = 0.0,
                    Duration = TimeSpan.FromMilliseconds(210),
                    EasingFunction = new CubicEase
                    {
                        EasingMode = EasingMode.EaseIn
                    }
                };

                var slide = new DoubleAnimation
                {
                    To = -78.0,
                    Duration = TimeSpan.FromMilliseconds(250),
                    EasingFunction = new CubicEase
                    {
                        EasingMode = EasingMode.EaseIn
                    }
                };

                var scaleX = new DoubleAnimation
                {
                    To = 0.72,
                    Duration = TimeSpan.FromMilliseconds(250),
                    EasingFunction = new CubicEase
                    {
                        EasingMode = EasingMode.EaseIn
                    }
                };

                var scaleY = new DoubleAnimation
                {
                    To = 0.70,
                    Duration = TimeSpan.FromMilliseconds(250),
                    EasingFunction = new CubicEase
                    {
                        EasingMode = EasingMode.EaseIn
                    }
                };

                fade.Completed += (_, _) =>
                {
                    if (animationVersion == _searchBarAnimationVersion &&
                        !_searchBarVisible)
                    {
                        SearchPanel.Visibility = Visibility.Collapsed;
                    }
                };

                SearchPanel.BeginAnimation(UIElement.OpacityProperty, fade);
                SearchPanelTranslateTransform.BeginAnimation(
                    TranslateTransform.YProperty, slide);
                SearchPanelScaleTransform.BeginAnimation(
                    ScaleTransform.ScaleXProperty, scaleX);
                SearchPanelScaleTransform.BeginAnimation(
                    ScaleTransform.ScaleYProperty, scaleY);
            }
        }

        private void HideSearchBarForVinylClose()
        {
            FocusMainRoot();

            if (!_searchBarVisible)
                return;

            _searchBarVisible = false;
            int animationVersion = ++_searchBarAnimationVersion;
            _searchBarOpening = false;
            SearchPanel.IsHitTestVisible = false;

            var fade = new DoubleAnimation
            {
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            var slide = new DoubleAnimation
            {
                To = -78.0,
                Duration = TimeSpan.FromMilliseconds(250),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            var scaleX = new DoubleAnimation
            {
                To = 0.72,
                Duration = TimeSpan.FromMilliseconds(250),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            var scaleY = new DoubleAnimation
            {
                To = 0.70,
                Duration = TimeSpan.FromMilliseconds(250),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            fade.Completed += (_, _) =>
            {
                if (animationVersion == _searchBarAnimationVersion &&
                    !_searchBarVisible)
                {
                    SearchPanel.Visibility = Visibility.Collapsed;
                }
            };

            SearchPanel.BeginAnimation(UIElement.OpacityProperty, fade);
            SearchPanelTranslateTransform.BeginAnimation(
                TranslateTransform.YProperty, slide);
            SearchPanelScaleTransform.BeginAnimation(
                ScaleTransform.ScaleXProperty, scaleX);
            SearchPanelScaleTransform.BeginAnimation(
                ScaleTransform.ScaleYProperty, scaleY);
        }

        private async void SearchDebounceTimer_Tick(
            object? sender,
            EventArgs e)
        {
            _searchDebounceTimer.Stop();

            if (_searchUpdateWorkerRunning)
            {
                _searchUpdateRequested = true;
                return;
            }

            await ProcessPendingSearchAsync();
        }

        private async Task ProcessPendingSearchAsync()
        {
            // Ввод остаётся доступен сразу, но построение выдачи и обновление
            // большого списка ждут завершения 440-мс анимации панели.
            if (_searchBarOpening)
            {
                _searchUpdateRequested = true;
                return;
            }

            if (_searchUpdateWorkerRunning)
            {
                _searchUpdateRequested = true;
                return;
            }

            _searchUpdateWorkerRunning = true;
            _searchUpdateRequested = false;

            try
            {
                while (true)
                {
                    if (_searchClosingWithVinyl)
                        break;

                    // Если пользователь продолжает печатать,
                    // обрабатываем только последнее завершённое значение.
                    while (_searchDebounceTimer.IsEnabled &&
                           !_searchClosingWithVinyl)
                    {
                        await Task.Delay(16);
                    }

                    if (_searchClosingWithVinyl)
                        break;

                    string query = _pendingSearchQuery.Trim();

                    if (string.Equals(
                            query,
                            _lastAppliedSearchQuery,
                            StringComparison.OrdinalIgnoreCase) &&
                        !_transitionCarryOverList &&
                        !(string.IsNullOrWhiteSpace(query) &&
                          _searchOriginSnapshot != null &&
                          _isSearchMode))
                    {
                        break;
                    }

                    if (_isVinylClosing)
                        OpenVinyl();

                    while (_isSwitchingList ||
                           _isWaitingToSwitchAfterScroll ||
                           _isVinylAnimating)
                    {
                        await Task.Delay(16);
                    }

                    // Во время открытия винила пользователь тоже мог продолжать
                    // печатать. Берём запрос только после завершения этой серии ввода.
                    while (_searchDebounceTimer.IsEnabled &&
                           !_searchClosingWithVinyl)
                    {
                        await Task.Delay(16);
                    }

                    if (_searchClosingWithVinyl)
                        break;

                    query = _pendingSearchQuery.Trim();

                    if (string.Equals(
                            query,
                            _lastAppliedSearchQuery,
                            StringComparison.OrdinalIgnoreCase) &&
                        !_transitionCarryOverList &&
                        !(string.IsNullOrWhiteSpace(query) &&
                          _searchOriginSnapshot != null &&
                          _isSearchMode))
                    {
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(query))
                    {
                        await RestoreSearchOriginAsync();
                        _lastAppliedSearchQuery = string.Empty;
                        _currentSearchQuery = string.Empty;
                    }
                    else
                    {
                        // Ручной ввод поискового запроса снова делает список
                        // временной поисковой выдачей, а не сохранённым просмотром артиста.
                        _isArtistBrowseMode = false;

                        if (_searchOriginSnapshot == null && !_isSearchMode)
                            CaptureSearchOrigin();

                        SearchResults results = BuildSearchResults(query);

                        _currentSearchQuery = query;

                        // Если новые буквы оставили ту же самую выдачу,
                        // не запускаем повторную анимацию без изменения списка.
                        if (IsSameSearchView(results))
                        {
                            _searchArtistName = results.ArtistName;
                            _searchTrackResults = results.TrackResults;
                            _searchAlbumResults = results.AlbumResults;
                            _lastAppliedSearchQuery = query;
                        }
                        else
                        {
                            _hasSearchAlbumReturnContext = false;
                            _hasArtistReturnContext = false;

                            bool targetSearchAlbumsMode = _isSearchMode
                                ? _searchShowsAlbums
                                : results.InitialViewIsAlbums;

                            IList<LibraryItem> initialItems = targetSearchAlbumsMode
                                ? results.AlbumResults
                                : results.TrackResults;

                            if (_isVinylOpen && !_isVinylClosing)
                            {
                                await SwitchListAsync(
                                    initialItems,
                                    targetAlbumsMode: false,
                                    targetAlbumTracksMode: false,
                                    targetAlbumId: null,
                                    targetSearchMode: true,
                                    targetSearchArtistId: results.ArtistId,
                                    targetSearchAlbumsMode: targetSearchAlbumsMode,
                                    expectedSearchQuery: query,
                                    resetSearchOffsets: true,
                                    targetSearchTrackResults: results.TrackResults,
                                    targetSearchAlbumResults: results.AlbumResults,
                                    targetSearchArtistName: results.ArtistName);
                            }
                            else
                            {
                                ApplyListImmediately(
                                    initialItems,
                                    targetAlbumsMode: false,
                                    targetAlbumTracksMode: false,
                                    targetAlbumId: null,
                                    targetSearchMode: true,
                                    targetSearchArtistId: results.ArtistId,
                                    targetSearchAlbumsMode: targetSearchAlbumsMode,
                                    resetSearchOffsets: true,
                                    targetSearchTrackResults: results.TrackResults,
                                    targetSearchAlbumResults: results.AlbumResults,
                                    targetSearchArtistName: results.ArtistName);

                                if (!_isVinylOpen)
                                    OpenVinyl();

                                _lastAppliedSearchQuery = query;
                            }
                        }
                    }

                    if (string.Equals(
                        query,
                        _pendingSearchQuery.Trim(),
                        StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
            }
            finally
            {
                _searchUpdateWorkerRunning = false;

                bool queryStillNeedsApplying =
                    !string.Equals(
                        _pendingSearchQuery.Trim(),
                        _lastAppliedSearchQuery,
                        StringComparison.OrdinalIgnoreCase);

                bool shouldResumeSearchWorker =
                    _searchUpdateRequested ||
                    (queryStillNeedsApplying && !_searchDebounceTimer.IsEnabled) ||
                    (_transitionCarryOverList &&
                     !_searchClosingWithVinyl &&
                     !_searchDebounceTimer.IsEnabled);

                _searchUpdateRequested = false;

                if (!_searchClosingWithVinyl && shouldResumeSearchWorker)
                    _ = ProcessPendingSearchAsync();
            }
        }

        private void CaptureSearchOrigin()
        {
            if (_searchOriginSnapshot != null)
                return;

            _searchOriginSnapshot = new SearchOriginSnapshot
            {
                Items = GetCurrentActiveItems()
                    .Select(item => CopyLibraryItem(item, true, 1.0))
                    .ToList(),
                AlbumsMode = _isAlbumsMode,
                AlbumTracksMode = _isAlbumTracksMode,
                AlbumId = _openAlbumId,
                HasArtistReturnContext = _hasArtistReturnContext,
                ArtistReturnAlbumsMode = _artistReturnAlbumsMode,
                HasSearchAlbumReturnContext = _hasSearchAlbumReturnContext,
                SearchAlbumReturnArtistId = _searchAlbumReturnArtistId,
                SearchAlbumReturnArtistName = _searchAlbumReturnArtistName,
                SearchAlbumReturnShowsAlbums = _searchAlbumReturnShowsAlbums,
                SearchAlbumReturnTrackResults = _searchAlbumReturnTrackResults.ToList(),
                SearchAlbumReturnAlbumResults = _searchAlbumReturnAlbumResults.ToList()
            };
        }

        private void RestoreSearchOriginImmediately()
        {
            SearchOriginSnapshot? snapshot = _searchOriginSnapshot;

            if (snapshot != null && snapshot.Items.Count > 0)
            {
                ApplyListImmediately(
                    snapshot.Items,
                    snapshot.AlbumsMode,
                    snapshot.AlbumTracksMode,
                    snapshot.AlbumId);

                _hasArtistReturnContext = snapshot.HasArtistReturnContext;
                _artistReturnAlbumsMode = snapshot.ArtistReturnAlbumsMode;
            }

            _hasSearchAlbumReturnContext = snapshot?.HasSearchAlbumReturnContext ?? false;
            _searchAlbumReturnArtistId = snapshot?.SearchAlbumReturnArtistId;
            _searchAlbumReturnArtistName =
                snapshot?.SearchAlbumReturnArtistName ?? string.Empty;
            _searchAlbumReturnShowsAlbums =
                snapshot?.SearchAlbumReturnShowsAlbums ?? false;
            _searchAlbumReturnTrackResults =
                snapshot?.SearchAlbumReturnTrackResults.ToList() ?? new List<LibraryItem>();
            _searchAlbumReturnAlbumResults =
                snapshot?.SearchAlbumReturnAlbumResults.ToList() ?? new List<LibraryItem>();
            _searchOriginSnapshot = null;
            _isSearchMode = false;
            _isArtistBrowseMode = false;
            _searchArtistId = null;
            _searchArtistName = string.Empty;
            _searchShowsAlbums = false;
            _searchTrackResults.Clear();
            _searchAlbumResults.Clear();
            _searchTrackListOffset = 0;
            _searchAlbumListOffset = 0;
            _currentSearchQuery = string.Empty;
            _pendingSearchQuery = string.Empty;
            _lastAppliedSearchQuery = string.Empty;
            _searchClosingWithVinyl = false;
            CenterButtonText.Text = GetCenterButtonLabel();
        }

        private async Task RestoreSearchOriginAsync()
        {
            SearchOriginSnapshot? snapshot = _searchOriginSnapshot;

            if (snapshot == null || snapshot.Items.Count == 0)
                return;

            if (_isVinylClosing)
                OpenVinyl();

            while (_isSwitchingList ||
                   _isWaitingToSwitchAfterScroll ||
                   _isVinylAnimating)
            {
                await Task.Delay(16);
            }

            if (!string.IsNullOrWhiteSpace(_pendingSearchQuery))
                return;

            if (_isVinylOpen && !_isVinylClosing)
            {
                await SwitchListAsync(
                    snapshot.Items,
                    snapshot.AlbumsMode,
                    snapshot.AlbumTracksMode,
                    snapshot.AlbumId);
            }
            else
            {
                ApplyListImmediately(
                    snapshot.Items,
                    snapshot.AlbumsMode,
                    snapshot.AlbumTracksMode,
                    snapshot.AlbumId);
            }

            _hasArtistReturnContext = snapshot.HasArtistReturnContext;
            _artistReturnAlbumsMode = snapshot.ArtistReturnAlbumsMode;

            _hasSearchAlbumReturnContext = snapshot.HasSearchAlbumReturnContext;
            _searchAlbumReturnArtistId = snapshot.SearchAlbumReturnArtistId;
            _searchAlbumReturnArtistName = snapshot.SearchAlbumReturnArtistName;
            _searchAlbumReturnShowsAlbums = snapshot.SearchAlbumReturnShowsAlbums;
            _searchAlbumReturnTrackResults = snapshot.SearchAlbumReturnTrackResults.ToList();
            _searchAlbumReturnAlbumResults = snapshot.SearchAlbumReturnAlbumResults.ToList();
            _searchOriginSnapshot = null;
            _isSearchMode = false;
            _isArtistBrowseMode = false;
            _searchArtistId = null;
            _searchArtistName = string.Empty;
            _searchShowsAlbums = false;
            _searchTrackResults.Clear();
            _searchAlbumResults.Clear();
            _searchTrackListOffset = 0;
            _searchAlbumListOffset = 0;
            CenterButtonText.Text = GetCenterButtonLabel();
        }

        private static bool AreSearchItemListsEquivalent(
            IList<LibraryItem> first,
            IList<LibraryItem> second)
        {
            if (first.Count != second.Count)
                return false;

            for (int i = 0; i < first.Count; i++)
            {
                LibraryItem a = first[i];
                LibraryItem b = second[i];

                if (!string.Equals(a.Title, b.Title, StringComparison.Ordinal) ||
                    !string.Equals(a.Subtitle, b.Subtitle, StringComparison.Ordinal) ||
                    !string.Equals(a.AlbumId, b.AlbumId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(a.ArtistId, b.ArtistId, StringComparison.OrdinalIgnoreCase) ||
                    a.IsAlbumEntry != b.IsAlbumEntry)
                {
                    return false;
                }
            }

            return true;
        }

        private bool IsSameSearchView(SearchResults results)
        {
            if (_transitionCarryOverList || !_isSearchMode ||
                !string.Equals(
                    _searchArtistId,
                    results.ArtistId,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Если пользователь уже переключил поиск сердцевиной на альбомы,
            // продолжающийся ввод сохраняет этот выбранный режим. Сравниваем
            // именно текущий список, а не навязываем InitialViewIsAlbums заново.
            IList<LibraryItem> currentItems = GetCurrentActiveItems();
            IList<LibraryItem> targetItems = _searchShowsAlbums
                ? results.AlbumResults
                : results.TrackResults;

            return AreSearchItemListsEquivalent(currentItems, targetItems);
        }

        private static string NormalizeSearchText(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            string decomposed;

            try
            {
                decomposed = value.Normalize(NormalizationForm.FormD);
            }
            catch (ArgumentException)
            {
                // Защита от неполной Unicode-композиции во время быстрого ввода.
                decomposed = value;
            }

            var builder = new StringBuilder(decomposed.Length);
            bool pendingSeparator = false;

            foreach (char character in decomposed)
            {
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(character);

                if (category == UnicodeCategory.NonSpacingMark ||
                    category == UnicodeCategory.SpacingCombiningMark ||
                    category == UnicodeCategory.EnclosingMark)
                {
                    continue;
                }

                if (char.IsLetterOrDigit(character))
                {
                    if (pendingSeparator && builder.Length > 0)
                        builder.Append(' ');

                    builder.Append(char.ToUpperInvariant(character));
                    pendingSeparator = false;
                }
                else
                {
                    pendingSeparator = true;
                }
            }

            return builder.ToString().Trim();
        }

        private static bool ContainsAllSearchTerms(
            string text,
            string query)
        {
            if (string.IsNullOrWhiteSpace(text) ||
                string.IsNullOrWhiteSpace(query))
            {
                return false;
            }

            string normalizedText = NormalizeSearchText(text);
            string normalizedQuery = NormalizeSearchText(query);

            if (normalizedText.Length == 0 || normalizedQuery.Length == 0)
                return false;

            // Сначала проверяем непрерывную фразу в любом месте текста.
            if (normalizedText.IndexOf(
                    normalizedQuery,
                    StringComparison.Ordinal) >= 0)
            {
                return true;
            }

            // Затем допускаем все слова запроса в любом порядке и в любом
            // месте строки. Пунктуация, дефисы и лишние пробелы не мешают.
            string[] terms = normalizedQuery.Split(
                new[] { ' ' },
                StringSplitOptions.RemoveEmptyEntries);

            return terms.Length > 0 && terms.All(term =>
                normalizedText.IndexOf(
                    term,
                    StringComparison.Ordinal) >= 0);
        }

        private SearchResults BuildSearchResults(string query)
        {
            string search = query.Trim();
            var results = new SearchResults();

            if (search.Length == 0)
            {
                results.TrackResults.Add(
                    new LibraryItem("No matching tracks", "Enter a search", false));
                results.AlbumResults.Add(
                    new LibraryItem("No matching albums", "Enter a search", false));
                results.InitialItems = results.TrackResults;
                return results;
            }

            var artistCandidates = _tracks
                .Select(item => item.ArtistId)
                .Concat(_albums.Select(item => item.ArtistId))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(id => new
                {
                    Id = id!,
                    Name = GetArtistDisplayName(id)
                })
                .Where(item => !string.IsNullOrWhiteSpace(item.Name))
                .ToList();

            // Точное совпадение имени исполнителя открывает его собственный
            // контекст: первым всегда показываем все его треки.
            var exactArtist = artistCandidates.FirstOrDefault(item =>
                string.Equals(
                    NormalizeSearchText(item.Name),
                    NormalizeSearchText(search),
                    StringComparison.Ordinal));

            if (exactArtist != null)
                return BuildArtistSearchResults(exactArtist.Id, exactArtist.Name);

            // Точное название альбома: в режиме альбомов показываем сам альбом,
            // а через сердцевину — отдельный список треков этого альбома.
            List<LibraryItem> exactAlbums = _albums
                .Where(item => string.Equals(
                    NormalizeSearchText(item.Title),
                    NormalizeSearchText(search),
                    StringComparison.Ordinal))
                .Select(item => CopyLibraryItem(item, true, 1.0))
                .ToList();

            if (exactAlbums.Count > 0)
            {
                results.AlbumResults = exactAlbums;
                results.TrackResults = GetTracksForAlbums(exactAlbums);
                EnsureSearchResultLists(results);
                results.InitialItems = results.AlbumResults;
                results.InitialViewIsAlbums = true;
                return results;
            }

            // Точное название композиции: показываем композицию, а в режиме
            // альбомов — альбомы, которым принадлежат найденные треки.
            List<LibraryItem> exactTracks = _tracks
                .Where(item => string.Equals(
                    NormalizeSearchText(item.Title),
                    NormalizeSearchText(search),
                    StringComparison.Ordinal))
                .Select(item => CopyLibraryItem(item, true, 1.0))
                .ToList();

            if (exactTracks.Count > 0)
            {
                results.TrackResults = exactTracks;
                results.AlbumResults = GetAlbumsForTracks(exactTracks);
                EnsureSearchResultLists(results);
                results.InitialItems = results.TrackResults;
                return results;
            }

            // Частичное имя артиста используем как контекст артиста только
            // когда запрос не совпадает с названием конкретного трека/альбома.
            // Это сохраняет ожидаемое поведение для коротких названий песен.
            bool matchesAnyTitle =
                _tracks.Any(item => ContainsAllSearchTerms(item.Title, search)) ||
                _albums.Any(item => ContainsAllSearchTerms(item.Title, search));

            var partialArtist = artistCandidates.FirstOrDefault(item =>
                ContainsAllSearchTerms(item.Name, search));

            if (partialArtist != null && !matchesAnyTitle)
            {
                return BuildArtistSearchResults(
                    partialArtist.Id,
                    partialArtist.Name);
            }

            // Общий текстовый поиск. Проверяем название и подзаголовок,
            // поэтому совпадение может находиться в любой части текста.
            List<LibraryItem> matchingAlbums = _albums
                .Where(item => ContainsAllSearchTerms(
                    $"{item.Title} {item.Subtitle}",
                    search))
                .Select(item => CopyLibraryItem(item, true, 1.0))
                .ToList();

            List<LibraryItem> matchingTracks = _tracks
                .Where(item => ContainsAllSearchTerms(
                    $"{item.Title} {item.Subtitle}",
                    search))
                .Select(item => CopyLibraryItem(item, true, 1.0))
                .ToList();

            // В общем поиске каждый режим показывает только элементы,
            // которые сами совпали с запросом. Раньше здесь автоматически
            // добавлялись все треки найденных альбомов и все родительские
            // альбомы найденных треков. Из-за этого, например, поиск по "rt"
            // находил альбом "First Impressions of Earth" и дополнительно
            // показывал "Juicebox", хотя в названии композиции нет "rt".
            // Также буква из названия одной композиции могла подтягивать
            // альбом "Is This It", не содержащий эту букву в своём названии.
            results.AlbumResults = matchingAlbums;
            results.TrackResults = matchingTracks;
            results.InitialViewIsAlbums =
                matchingTracks.Count == 0 && matchingAlbums.Count > 0;

            EnsureSearchResultLists(results);
            results.InitialItems = results.InitialViewIsAlbums
                ? results.AlbumResults
                : results.TrackResults;

            return results;
        }

        private SearchResults BuildArtistSearchResults(
            string artistId,
            string artistName)
        {
            var results = new SearchResults
            {
                ArtistId = artistId,
                ArtistName = artistName,
                TrackResults = _tracks
                    .Where(item =>
                        string.Equals(
                            item.ArtistId,
                            artistId,
                            StringComparison.OrdinalIgnoreCase) ||
                        item.ArtistIds.Any(id => string.Equals(
                            id,
                            artistId,
                            StringComparison.OrdinalIgnoreCase)))
                    .Select(item => CopyLibraryItem(item, true, 1.0))
                    .ToList(),
                AlbumResults = _albums
                    .Where(item =>
                        string.Equals(
                            item.ArtistId,
                            artistId,
                            StringComparison.OrdinalIgnoreCase) ||
                        item.ArtistIds.Any(id => string.Equals(
                            id,
                            artistId,
                            StringComparison.OrdinalIgnoreCase)))
                    .Select(item => CopyLibraryItem(item, true, 1.0))
                    .ToList(),
                InitialViewIsAlbums = false
            };

            EnsureSearchResultLists(results);
            results.InitialItems = results.TrackResults;
            return results;
        }

        private void EnsureSearchResultLists(SearchResults results)
        {
            if (results.TrackResults.Count == 0)
            {
                results.TrackResults.Add(
                    new LibraryItem(
                        "No matching tracks",
                        "No tracks for this result",
                        false,
                        1.0));
            }

            if (results.AlbumResults.Count == 0)
            {
                results.AlbumResults.Add(
                    new LibraryItem(
                        "No matching albums",
                        "No albums for this result",
                        false,
                        1.0));
            }
        }

        private List<LibraryItem> GetTracksForAlbums(
            IEnumerable<LibraryItem> albums)
        {
            HashSet<string> albumIds = albums
                .Where(item => !string.IsNullOrWhiteSpace(item.AlbumId))
                .Select(item => item.AlbumId!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return _tracks
                .Where(item =>
                    !string.IsNullOrWhiteSpace(item.AlbumId) &&
                    albumIds.Contains(item.AlbumId))
                .Select(item => CopyLibraryItem(item, true, 1.0))
                .ToList();
        }

        private List<LibraryItem> GetAlbumsForTracks(
            IEnumerable<LibraryItem> tracks)
        {
            HashSet<string> albumIds = tracks
                .Where(item => !string.IsNullOrWhiteSpace(item.AlbumId))
                .Select(item => item.AlbumId!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return _albums
                .Where(item =>
                    !string.IsNullOrWhiteSpace(item.AlbumId) &&
                    albumIds.Contains(item.AlbumId))
                .Select(item => CopyLibraryItem(item, true, 1.0))
                .ToList();
        }

        private string GetArtistDisplayName(string? artistId)
        {
            if (string.IsNullOrWhiteSpace(artistId))
                return string.Empty;

            LibraryItem? track = _tracks.FirstOrDefault(item =>
                string.Equals(
                    item.ArtistId,
                    artistId,
                    StringComparison.OrdinalIgnoreCase));

            if (track != null && !string.IsNullOrWhiteSpace(track.Subtitle))
                return track.Subtitle.Trim();

            LibraryItem? album = _albums.FirstOrDefault(item =>
                string.Equals(
                    item.ArtistId,
                    artistId,
                    StringComparison.OrdinalIgnoreCase));

            if (album != null)
            {
                int separator = album.Subtitle.IndexOf('·');
                if (separator >= 0)
                    return album.Subtitle.Substring(0, separator).Trim();
            }

            return artistId;
        }
    }
}
