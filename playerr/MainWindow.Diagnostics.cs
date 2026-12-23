using playerr.Controls;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace playerr
{
    public partial class MainWindow
    {
        // ------------------------------------------------------------
        // ДИАГНОСТИЧЕСКИЙ ЖУРНАЛ
        // Пишет в файл всё значимое, что происходит с плеером:
        // переходы состояний, движение пластинки и списка с причиной
        // движения, прозрачность видимых строк, ввод, клики, поиск
        // и ошибки. Файл одной сессии позволяет точно восстановить
        // причину визуального бага после закрытия окна.
        // Журнал только читает состояние и ничего не меняет в логике.
        // ------------------------------------------------------------
        private const string DiagnosticsVersion = "diag-3 (база v1.1)";
        private const double DiagnosticsPollInterval = 0.05;
        private const double DiagnosticsMouseLogInterval = 0.1;
        private const double DiagnosticsMotionLogInterval = 0.1;
        private const double DiagnosticsRowLogInterval = 0.1;

        private StreamWriter? _diagWriter;
        private readonly object _diagLock = new object();
        private DispatcherTimer? _diagPollTimer;
        private bool _diagFailed = false;
        private DateTime _diagLastMouseLog = DateTime.MinValue;
        private DateTime _diagLastMotionLog = DateTime.MinValue;
        private DateTime _diagLastRowOpacityLog = DateTime.MinValue;

        private bool _diagPrevVinylOpen = false;
        private bool _diagPrevVinylClosing = false;
        private bool _diagPrevVinylAnimating = false;
        private bool _diagPrevSwitchingList = false;
        private bool _diagPrevWaitingSwitch = false;
        private bool _diagPrevBrakingSwitch = false;
        private bool _diagPrevBrakingClose = false;
        private bool _diagPrevScrollActive = false;
        private bool _diagPrevSnapping = false;
        private bool _diagPrevBoundarySpring = false;
        private bool _diagPrevSearchMode = false;
        private bool _diagPrevSearchShowsAlbums = false;
        private bool _diagPrevAlbumsMode = false;
        private bool _diagPrevAlbumTracksMode = false;
        private bool _diagPrevSearchBarVisible = false;
        private bool _diagPrevSearchBarPinned = false;
        private bool _diagPrevCarryOver = false;
        private bool _diagPrevCloseTimerEnabled = false;
        private bool _diagPrevCloseRequestedInSwitch = false;
        private string _diagPrevOpenAlbumId = string.Empty;
        private string _diagPrevSearchArtistId = string.Empty;
        private string _diagPrevAppliedQuery = string.Empty;
        private string _diagPrevPendingQuery = string.Empty;
        private string _diagPrevCenterText = string.Empty;
        private string _diagPrevSearchText = string.Empty;
        private int _diagPrevDisplayedCount = -1;
        private int _diagPrevTracksCount = -1;
        private int _diagPrevAlbumsCount = -1;
        private double _diagPrevIdleOffset = double.NaN;
        private int _diagPrevRowFirst = -1;
        private double[]? _diagPrevArcOpacity = null;
        private double[]? _diagPrevItemOpacity = null;

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);

            if (_diagWriter == null && !_diagFailed)
                InitializeDiagnostics();
        }

        private void InitializeDiagnostics()
        {
            try
            {
                string folder = Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.ApplicationData),
                    "playerr",
                    "logs");
                Directory.CreateDirectory(folder);

                string stamp = DateTime.Now.ToString(
                    "yyyy-MM-dd_HH-mm-ss",
                    CultureInfo.InvariantCulture);
                string path = Path.Combine(folder, "diag_" + stamp + ".log");

                _diagWriter = new StreamWriter(
                    path,
                    append: false,
                    encoding: new UTF8Encoding(false))
                {
                    // Каждая строка сразу уходит на диск: при краше
                    // или зависании журнал не теряется.
                    AutoFlush = true
                };

                _diagPollTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(DiagnosticsPollInterval)
                };
                _diagPollTimer.Tick += DiagnosticsPoll_Tick;
                _diagPollTimer.Start();

                PreviewMouseMove += Diagnostics_OnMouseMove;
                PreviewMouseLeftButtonDown += Diagnostics_OnPointerDown;
                PreviewMouseWheel += Diagnostics_OnWheel;
                PreviewKeyDown += Diagnostics_OnKeyDown;
                Closing += Diagnostics_OnClosing;
                Dispatcher.UnhandledException += Diagnostics_OnDispatcherException;
                AppDomain.CurrentDomain.UnhandledException += Diagnostics_OnDomainException;

                Diagnostics_Log("SESSION", $"start {DiagnosticsVersion}");
                Diagnostics_Log("SESSION",
                    $"os={Environment.OSVersion.VersionString} runtime={Environment.Version}");
                Diagnostics_Log("SESSION",
                    $"virtualScreen=({F(SystemParameters.VirtualScreenLeft)},{F(SystemParameters.VirtualScreenTop)},{F(SystemParameters.VirtualScreenWidth)},{F(SystemParameters.VirtualScreenHeight)}) " +
                    $"primary={F(SystemParameters.PrimaryScreenWidth)}x{F(SystemParameters.PrimaryScreenHeight)} " +
                    $"workArea={F(SystemParameters.WorkArea.Width)}x{F(SystemParameters.WorkArea.Height)}");
                Diagnostics_Log("SESSION",
                    $"window={F(ActualWidth)}x{F(ActualHeight)} state={WindowState} " +
                    $"dpi={F(VisualTreeHelper.GetDpi(this).DpiScaleX)}");
                Diagnostics_Log("SESSION",
                    $"library tracks={_tracks.Count} albums={_albums.Count} " +
                    $"leftRevealZoneRight={F(GetLeftRevealZoneRight())}");

                Diagnostics_CaptureStateSilently();
            }
            catch (Exception ex)
            {
                // Журнал не имеет права мешать плееру работать.
                _diagFailed = true;
                try
                {
                    _diagWriter?.Dispose();
                }
                catch
                {
                }
                _diagWriter = null;
                System.Diagnostics.Debug.WriteLine(
                    "playerr diagnostics init failed: " + ex);
            }
        }

        private static string F(double value)
        {
            return value.ToString("F1", CultureInfo.InvariantCulture);
        }

        private void Diagnostics_Log(string category, string message)
        {
            StreamWriter? writer = _diagWriter;
            if (writer == null)
                return;

            string line =
                $"[{DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)}] " +
                $"[{category}] {message}";

            lock (_diagLock)
            {
                try
                {
                    writer.WriteLine(line);
                }
                catch
                {
                }
            }
        }

        // ------------------------------------------------------------
        // ОПРОС СОСТОЯНИЯ
        // ------------------------------------------------------------
        private void DiagnosticsPoll_Tick(object? sender, EventArgs e)
        {
            if (_diagWriter == null)
                return;

            try
            {
                bool motionSampled = Diagnostics_LogMotionSample();
                Diagnostics_LogStateChanges(motionSampled);
                Diagnostics_LogRowOpacity();
            }
            catch
            {
            }
        }

        private void Diagnostics_CaptureStateSilently()
        {
            _diagPrevVinylOpen = _isVinylOpen;
            _diagPrevVinylClosing = _isVinylClosing;
            _diagPrevVinylAnimating = _isVinylAnimating;
            _diagPrevSwitchingList = _isSwitchingList;
            _diagPrevWaitingSwitch = _isWaitingToSwitchAfterScroll;
            _diagPrevBrakingSwitch = _isBrakingForListSwitch;
            _diagPrevBrakingClose = _isBrakingBeforeVinylClose;
            _diagPrevScrollActive = _renderingScrollActive;
            _diagPrevSnapping = _isSnapping;
            _diagPrevBoundarySpring = _boundarySpringTriggered;
            _diagPrevSearchMode = _isSearchMode;
            _diagPrevSearchShowsAlbums = _searchShowsAlbums;
            _diagPrevAlbumsMode = _isAlbumsMode;
            _diagPrevAlbumTracksMode = _isAlbumTracksMode;
            _diagPrevSearchBarVisible = _searchBarVisible;
            _diagPrevSearchBarPinned = _searchBarPinned;
            _diagPrevCarryOver = _transitionCarryOverList;
            _diagPrevCloseTimerEnabled = _closeTimer.IsEnabled;
            _diagPrevCloseRequestedInSwitch = _closeRequestedDuringListSwitch;
            _diagPrevOpenAlbumId = _openAlbumId ?? string.Empty;
            _diagPrevSearchArtistId = _searchArtistId ?? string.Empty;
            _diagPrevAppliedQuery = _lastAppliedSearchQuery;
            _diagPrevPendingQuery = _pendingSearchQuery;
            _diagPrevCenterText = CenterButtonText.Text;
            _diagPrevSearchText = SearchTextBox.Text;
            _diagPrevDisplayedCount = TrackList.Items.Count;
            _diagPrevTracksCount = _tracks.Count;
            _diagPrevAlbumsCount = _albums.Count;

            var panel = FindVisualChild<ArcTrackPanel>(TrackList);
            _diagPrevIdleOffset = panel?.VerticalOffset ?? 0;
        }

        private void Diagnostics_LogStateChanges(bool motionSampled)
        {
            DiagFlag("vinylOpen", _isVinylOpen, ref _diagPrevVinylOpen);
            DiagFlag("vinylClosing", _isVinylClosing, ref _diagPrevVinylClosing);
            DiagFlag("vinylAnimating", _isVinylAnimating, ref _diagPrevVinylAnimating);
            DiagFlag("switchingList", _isSwitchingList, ref _diagPrevSwitchingList);
            DiagFlag("waitingSwitch", _isWaitingToSwitchAfterScroll, ref _diagPrevWaitingSwitch);
            DiagFlag("brakingSwitch", _isBrakingForListSwitch, ref _diagPrevBrakingSwitch);
            DiagFlag("brakingClose", _isBrakingBeforeVinylClose, ref _diagPrevBrakingClose);
            DiagFlag("scrollActive", _renderingScrollActive, ref _diagPrevScrollActive);
            DiagFlag("snapping", _isSnapping, ref _diagPrevSnapping);
            DiagFlag("boundarySpring", _boundarySpringTriggered, ref _diagPrevBoundarySpring);
            DiagFlag("searchMode", _isSearchMode, ref _diagPrevSearchMode);
            DiagFlag("searchShowsAlbums", _searchShowsAlbums, ref _diagPrevSearchShowsAlbums);
            DiagFlag("albumsMode", _isAlbumsMode, ref _diagPrevAlbumsMode);
            DiagFlag("albumTracksMode", _isAlbumTracksMode, ref _diagPrevAlbumTracksMode);
            DiagFlag("searchBarVisible", _searchBarVisible, ref _diagPrevSearchBarVisible);
            DiagFlag("searchBarPinned", _searchBarPinned, ref _diagPrevSearchBarPinned);
            DiagFlag("carryOverList", _transitionCarryOverList, ref _diagPrevCarryOver);
            DiagFlag("closeTimer", _closeTimer.IsEnabled, ref _diagPrevCloseTimerEnabled);
            DiagFlag("closeRequestedInSwitch", _closeRequestedDuringListSwitch, ref _diagPrevCloseRequestedInSwitch);

            DiagText("openAlbumId", _openAlbumId, ref _diagPrevOpenAlbumId);
            DiagText("searchArtistId", _searchArtistId, ref _diagPrevSearchArtistId);
            DiagText("appliedQuery", _lastAppliedSearchQuery, ref _diagPrevAppliedQuery);
            DiagText("pendingQuery", _pendingSearchQuery, ref _diagPrevPendingQuery);
            DiagText("centerText", CenterButtonText.Text, ref _diagPrevCenterText);
            DiagText("searchText", SearchTextBox.Text, ref _diagPrevSearchText);

            DiagCount("displayedItems", TrackList.Items.Count, ref _diagPrevDisplayedCount);
            DiagCount("libraryTracks", _tracks.Count, ref _diagPrevTracksCount);
            DiagCount("libraryAlbums", _albums.Count, ref _diagPrevAlbumsCount);

            if (motionSampled)
                return;

            var panel = FindVisualChild<ArcTrackPanel>(TrackList);
            double offset = panel?.VerticalOffset ?? 0;
            if (double.IsNaN(_diagPrevIdleOffset) ||
                Math.Abs(offset - _diagPrevIdleOffset) > 0.5)
            {
                Diagnostics_Log("STATE",
                    $"offset: {F(_diagPrevIdleOffset)} -> {F(offset)}");
                _diagPrevIdleOffset = offset;
            }
        }

        private bool Diagnostics_LogMotionSample()
        {
            bool motionActive =
                _isVinylAnimating ||
                _renderingScrollActive ||
                _isSwitchingList;

            if (!motionActive)
                return false;

            DateTime now = DateTime.UtcNow;
            if ((now - _diagLastMotionLog).TotalSeconds < DiagnosticsMotionLogInterval)
                return true;
            _diagLastMotionLog = now;

            var panel = FindVisualChild<ArcTrackPanel>(TrackList);
            if (panel == null)
                return true;

            Diagnostics_Log("MOTION",
                $"vinylX={F(VinylTransform.X)} angle={F(VinylRotation.Angle)} " +
                $"coverX={F(CoverTransform.X)} offset={F(panel.VerticalOffset)} " +
                $"scrollVel={F(_scrollVelocity)} driver={Diagnostics_GetScrollDriver(panel)}");

            _diagPrevIdleOffset = panel.VerticalOffset;
            return true;
        }

        // Причина текущего движения списка: какое именно правило
        // физики или анимации ведёт смещение в этот момент.
        private string Diagnostics_GetScrollDriver(ArcTrackPanel panel)
        {
            if (_isBrakingForListSwitch)
                return "brakeSwitch";
            if (_isBrakingBeforeVinylClose)
                return "brakeClose";
            if (_isSwitchingList)
                return "transition";

            double maxOffset =
                GetMaximumOffset(GetCurrentActiveItemCount(), panel);
            double position = panel.VerticalOffset;
            if (position < -0.5 || position > maxOffset + 0.5)
                return "boundarySpring";
            if (_isSnapping)
                return "snap";
            if (Math.Abs(_scrollVelocity) > 0.5)
                return "inertia";
            return "idle";
        }

        // ------------------------------------------------------------
        // ПРОЗРАЧНОСТЬ ВИДИМЫХ СТРОК
        // arc — затухание по дуге и краям (ставит панель),
        // item — затухание самой строки (переходы, поиск).
        // ------------------------------------------------------------
        private void Diagnostics_LogRowOpacity()
        {
            if (_diagWriter == null)
                return;

            var panel = FindVisualChild<ArcTrackPanel>(TrackList);
            if (panel == null)
                return;

            double spacing = (panel.EndY - panel.StartY) / 6.0;
            int count = TrackList.Items.Count;
            if (spacing <= 0 || count == 0)
                return;

            DateTime now = DateTime.UtcNow;
            if ((now - _diagLastRowOpacityLog).TotalSeconds < DiagnosticsRowLogInterval)
                return;

            int first = Math.Max(
                0,
                (int)Math.Floor(panel.VerticalOffset / spacing) - 1);
            int last = Math.Min(count - 1, first + VisibleRows + 3);
            int length = last - first + 1;

            var arcValues = new double[length];
            var itemValues = new double[length];
            bool changed =
                _diagPrevRowFirst != first ||
                _diagPrevArcOpacity == null ||
                _diagPrevItemOpacity == null ||
                _diagPrevArcOpacity.Length != length;

            for (int i = first; i <= last; i++)
            {
                int slot = i - first;
                UIElement? container = TrackList.ItemContainerGenerator
                    .ContainerFromIndex(i) as UIElement;
                arcValues[slot] = container?.Opacity ?? -1;
                itemValues[slot] = TrackList.Items[i] is LibraryItem item
                    ? item.ItemOpacity
                    : -1;

                if (!changed &&
                    (Math.Abs(arcValues[slot] - _diagPrevArcOpacity![slot]) > 0.01 ||
                     Math.Abs(itemValues[slot] - _diagPrevItemOpacity![slot]) > 0.01))
                {
                    changed = true;
                }
            }

            if (!changed)
                return;

            _diagLastRowOpacityLog = now;
            _diagPrevRowFirst = first;
            _diagPrevArcOpacity = arcValues;
            _diagPrevItemOpacity = itemValues;

            Diagnostics_Log("ROWS",
                $"idx {first}..{last} arc: {Diagnostics_FormatRow(arcValues)} | " +
                $"item: {Diagnostics_FormatRow(itemValues)}");
        }

        private static string Diagnostics_FormatRow(double[] values)
        {
            var builder = new StringBuilder(values.Length * 5);
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0)
                    builder.Append(' ');
                builder.Append(values[i].ToString("F2", CultureInfo.InvariantCulture));
            }
            return builder.ToString();
        }

        private void DiagFlag(string name, bool current, ref bool previous)
        {
            if (current == previous)
                return;

            Diagnostics_Log("STATE", $"{name}: {previous} -> {current}");
            previous = current;
        }

        private void DiagText(string name, string? current, ref string previous)
        {
            string value = current ?? string.Empty;
            if (string.Equals(value, previous, StringComparison.Ordinal))
                return;

            Diagnostics_Log("STATE", $"{name}: '{previous}' -> '{value}'");
            previous = value;
        }

        private void DiagCount(string name, int current, ref int previous)
        {
            if (current == previous)
                return;

            Diagnostics_Log("STATE", $"{name}: {previous} -> {current}");
            previous = current;
        }

        // ------------------------------------------------------------
        // ВВОД ПОЛЬЗОВАТЕЛЯ
        // ------------------------------------------------------------
        private void Diagnostics_OnMouseMove(
            object sender,
            MouseEventArgs e)
        {
            if (_diagWriter == null)
                return;

            DateTime now = DateTime.UtcNow;
            if ((now - _diagLastMouseLog).TotalSeconds < DiagnosticsMouseLogInterval)
                return;
            _diagLastMouseLog = now;

            Point position = e.GetPosition(this);
            Diagnostics_Log("INPUT",
                $"mouse ({F(position.X)}, {F(position.Y)}) zone={Diagnostics_DescribeZone()}");
        }

        private string Diagnostics_DescribeZone()
        {
            var parts = new List<string>(5);

            if (IsPointerInLeftRevealZone())
                parts.Add("left");
            if (VinylPanel.IsMouseOver)
                parts.Add("vinyl");
            if (IsPointerInSearchRevealZone() || SearchPanel.IsMouseOver)
                parts.Add("search");
            if (IsPointerOverAlbumCoverInteractionArea())
                parts.Add("cover");

            Point position = Mouse.GetPosition(this);
            if (position.X >= ActualWidth - WindowMenuRevealWidth &&
                position.X <= ActualWidth &&
                position.Y >= 0 &&
                position.Y <= WindowMenuRevealHeight)
            {
                parts.Add("menu");
            }

            return parts.Count == 0 ? "-" : string.Join("+", parts);
        }

        private void Diagnostics_OnPointerDown(
            object sender,
            MouseButtonEventArgs e)
        {
            if (_diagWriter == null)
                return;

            try
            {
                Point position = e.GetPosition(this);
                DependencyObject? source = e.OriginalSource as DependencyObject;

                Diagnostics_Log("INPUT",
                    $"click ({F(position.X)}, {F(position.Y)}) " +
                    $"target={Diagnostics_DescribeElement(source)}" +
                    Diagnostics_DescribeDataContext(source));
            }
            catch (Exception exception)
            {
                // Ошибка диагностического наблюдателя не должна прерывать
                // маршрутизацию пользовательского ввода WPF.
                Diagnostics_Log(
                    "DIAGNOSTICS_ERROR",
                    "pointer logging failed: " + exception);
            }
        }

        private void Diagnostics_OnWheel(
            object sender,
            MouseWheelEventArgs e)
        {
            if (_diagWriter == null)
                return;

            try
            {
                var panel = FindVisualChild<ArcTrackPanel>(TrackList);
                Diagnostics_Log("INPUT",
                    $"wheel delta={e.Delta} " +
                    $"target={Diagnostics_DescribeElement(e.OriginalSource as DependencyObject)} " +
                    $"offset={F(panel?.VerticalOffset ?? 0)} scrollVel={F(_scrollVelocity)}");
            }
            catch (Exception exception)
            {
                // Колесо прокрутки должно работать и при сбое логирования.
                Diagnostics_Log(
                    "DIAGNOSTICS_ERROR",
                    "wheel logging failed: " + exception);
            }
        }

        private void Diagnostics_OnKeyDown(
            object sender,
            KeyEventArgs e)
        {
            if (_diagWriter == null)
                return;

            Diagnostics_Log("INPUT", $"key={e.Key} modifiers={Keyboard.Modifiers}");
        }

        // Именованный элемент или, для безымянных кнопок (сердцевина,
        // имя артиста, строки списка), пометка UnnamedButton> плюс
        // ближайший именованный предок: так клик по кнопке всегда
        // отличим от клика по фону.
        private static string Diagnostics_DescribeElement(DependencyObject? source)
        {
            DependencyObject? current = source;
            bool passedButton = false;

            while (current != null)
            {
                if (current is Button)
                    passedButton = true;

                if (current is FrameworkElement element &&
                    !string.IsNullOrEmpty(element.Name))
                {
                    return passedButton
                        ? "UnnamedButton>" + element.Name
                        : element.Name;
                }

                current = Diagnostics_GetParent(current);
            }

            return (passedButton ? "UnnamedButton>" : string.Empty) +
                   (source?.GetType().Name ?? "null");
        }

        private static string Diagnostics_DescribeDataContext(DependencyObject? source)
        {
            DependencyObject? current = source;

            while (current != null)
            {
                if (current is FrameworkElement element &&
                    element.DataContext is LibraryItem item)
                {
                    return $" item='{item.Title}' album={item.AlbumId ?? "-"} entry={item.IsAlbumEntry}";
                }

                if (current is FrameworkContentElement contentElement &&
                    contentElement.DataContext is LibraryItem contentItem)
                {
                    return $" item='{contentItem.Title}' album={contentItem.AlbumId ?? "-"} entry={contentItem.IsAlbumEntry}";
                }

                current = Diagnostics_GetParent(current);
            }

            return string.Empty;
        }

        // OriginalSource маршрутизированного ввода может быть не Visual,
        // а ContentElement (например, Run внутри Hyperlink). Для них
        // VisualTreeHelper.GetParent недопустим: используем родителя
        // содержимого и только затем переходим к визуальному/логическому дереву.
        // Этот метод является частью диагностики и никогда не должен
        // выбрасывать исключение в обработчик пользовательского ввода.
        private static DependencyObject? Diagnostics_GetParent(
            DependencyObject current)
        {
            try
            {
                if (current is ContentElement contentElement)
                {
                    DependencyObject? contentParent =
                        System.Windows.Documents.ContentOperations.GetParent(
                            contentElement);

                    if (contentParent != null)
                        return contentParent;

                    if (contentElement is FrameworkContentElement frameworkContent &&
                        frameworkContent.Parent != null)
                    {
                        return frameworkContent.Parent;
                    }
                }

                if (current is Visual ||
                    current is System.Windows.Media.Media3D.Visual3D)
                {
                    return VisualTreeHelper.GetParent(current);
                }

                return LogicalTreeHelper.GetParent(current);
            }
            catch
            {
                try
                {
                    return LogicalTreeHelper.GetParent(current);
                }
                catch
                {
                    return null;
                }
            }
        }

        // ------------------------------------------------------------
        // ЗАВЕРШЕНИЕ СЕССИИ И ОШИБКИ
        // ------------------------------------------------------------
        private void Diagnostics_OnClosing(
            object? sender,
            CancelEventArgs e)
        {
            Diagnostics_Log("SESSION", "closing window");
            Diagnostics_Shutdown();
        }

        private void Diagnostics_OnDispatcherException(
            object sender,
            DispatcherUnhandledExceptionEventArgs e)
        {
            Diagnostics_Log("ERROR", "unhandled UI exception: " + e.Exception);
        }

        private void Diagnostics_OnDomainException(
            object sender,
            UnhandledExceptionEventArgs e)
        {
            Diagnostics_Log("ERROR",
                "unhandled domain exception: " +
                (e.ExceptionObject as Exception)?.ToString() ?? e.ExceptionObject?.ToString() ?? "unknown");
        }

        private void Diagnostics_Shutdown()
        {
            if (_diagPollTimer != null)
            {
                _diagPollTimer.Stop();
                _diagPollTimer = null;
            }

            PreviewMouseMove -= Diagnostics_OnMouseMove;
            PreviewMouseLeftButtonDown -= Diagnostics_OnPointerDown;
            PreviewMouseWheel -= Diagnostics_OnWheel;
            PreviewKeyDown -= Diagnostics_OnKeyDown;
            Closing -= Diagnostics_OnClosing;
            Dispatcher.UnhandledException -= Diagnostics_OnDispatcherException;
            AppDomain.CurrentDomain.UnhandledException -= Diagnostics_OnDomainException;

            lock (_diagLock)
            {
                try
                {
                    _diagWriter?.Flush();
                    _diagWriter?.Dispose();
                }
                catch
                {
                }

                _diagWriter = null;
            }
        }
    }
}