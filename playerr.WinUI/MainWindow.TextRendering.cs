using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Hosting;

namespace playerr.WinUI;

public sealed partial class MainWindow
{
    private sealed class ScrollTextBitmapState
    {
        public Image? Overlay { get; set; }
        public RenderTargetBitmap? Bitmap { get; set; }
        public string CapturedText { get; set; } = string.Empty;
        public double CapturedWidth { get; set; }
        public double CapturedHeight { get; set; }
        public long TextChangedToken { get; set; }
        public bool IsTextCallbackRegistered { get; set; }
        public int RenderVersion { get; set; }
    }

    private readonly ConditionalWeakTable<TextBlock, ScrollTextBitmapState>
        _scrollTextBitmapStates = new();

    private void ScrollTextBitmap_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is not TextBlock textBlock)
            return;

        ScrollTextBitmapState state =
            _scrollTextBitmapStates.GetValue(
                textBlock,
                static _ => new ScrollTextBitmapState());

        state.Overlay = FindScrollTextBitmapOverlay(textBlock);

        if (!state.IsTextCallbackRegistered)
        {
            state.TextChangedToken =
                textBlock.RegisterPropertyChangedCallback(
                    TextBlock.TextProperty,
                    ScrollTextBitmap_TextChanged);

            state.IsTextCallbackRegistered = true;
        }

        textBlock.SizeChanged -= ScrollTextBitmap_SizeChanged;
        textBlock.SizeChanged += ScrollTextBitmap_SizeChanged;

        QueueScrollTextBitmapRender(textBlock, state);
    }

    private void ScrollTextBitmap_Unloaded(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is not TextBlock textBlock ||
            !_scrollTextBitmapStates.TryGetValue(
                textBlock,
                out ScrollTextBitmapState? state))
        {
            return;
        }

        state.RenderVersion++;

        if (state.IsTextCallbackRegistered)
        {
            textBlock.UnregisterPropertyChangedCallback(
                TextBlock.TextProperty,
                state.TextChangedToken);

            state.IsTextCallbackRegistered = false;
        }

        textBlock.SizeChanged -= ScrollTextBitmap_SizeChanged;
        textBlock.Opacity = 1.0;

        if (state.Overlay != null)
        {
            state.Overlay.Source = null;
            state.Overlay.Visibility = Visibility.Collapsed;
        }

        state.Bitmap = null;
        state.CapturedText = string.Empty;
        state.CapturedWidth = 0.0;
        state.CapturedHeight = 0.0;
    }

    private void ScrollTextBitmap_TextChanged(
        DependencyObject sender,
        DependencyProperty property)
    {
        if (sender is not TextBlock textBlock ||
            !_scrollTextBitmapStates.TryGetValue(
                textBlock,
                out ScrollTextBitmapState? state))
        {
            return;
        }

        state.RenderVersion++;
        state.Bitmap = null;
        state.CapturedText = string.Empty;

        textBlock.Opacity = 1.0;

        if (state.Overlay != null)
        {
            state.Overlay.Source = null;
            state.Overlay.Visibility = Visibility.Collapsed;
        }

        QueueScrollTextBitmapRender(textBlock, state);
    }

    private void ScrollTextBitmap_SizeChanged(
        object sender,
        SizeChangedEventArgs e)
    {
        if (sender is not TextBlock textBlock ||
            !_scrollTextBitmapStates.TryGetValue(
                textBlock,
                out ScrollTextBitmapState? state))
        {
            return;
        }

        QueueScrollTextBitmapRender(textBlock, state);
    }

    private void QueueScrollTextBitmapRender(
        TextBlock textBlock,
        ScrollTextBitmapState state)
    {
        DispatcherQueue? dispatcherQueue =
            DispatcherQueue.GetForCurrentThread();

        if (dispatcherQueue == null)
            return;

        dispatcherQueue.TryEnqueue(
            DispatcherQueuePriority.Low,
            () => _ = RenderScrollTextBitmapAsync(textBlock, state));
    }

    private async System.Threading.Tasks.Task RenderScrollTextBitmapAsync(
        TextBlock textBlock,
        ScrollTextBitmapState state)
    {
        if (!textBlock.IsLoaded ||
            state.Overlay == null ||
            string.IsNullOrEmpty(textBlock.Text))
        {
            return;
        }

        double width = textBlock.ActualWidth;
        double height = textBlock.ActualHeight;

        if (!double.IsFinite(width) ||
            !double.IsFinite(height) ||
            width <= 0.5 ||
            height <= 0.5)
        {
            return;
        }

        string sourceText = textBlock.Text;

        if (state.Bitmap != null &&
            string.Equals(
                state.CapturedText,
                sourceText,
                StringComparison.Ordinal) &&
            Math.Abs(state.CapturedWidth - width) < 0.5 &&
            Math.Abs(state.CapturedHeight - height) < 0.5)
        {
            ApplyScrollTextBitmap(textBlock, state, state.Bitmap, width, height);
            return;
        }

        int renderVersion = ++state.RenderVersion;

        // Snapshot once. The result is displayed as an Image while the
        // parent row moves; the original TextBlock remains measured.
        textBlock.Opacity = 1.0;

        var bitmap = new RenderTargetBitmap();

        try
        {
            await bitmap.RenderAsync(textBlock);
        }
        catch
        {
            // Keep the live TextBlock visible if a snapshot cannot be created.
            return;
        }

        if (renderVersion != state.RenderVersion ||
            !textBlock.IsLoaded ||
            state.Overlay == null ||
            !string.Equals(
                sourceText,
                textBlock.Text,
                StringComparison.Ordinal))
        {
            return;
        }

        double finalWidth = textBlock.ActualWidth;
        double finalHeight = textBlock.ActualHeight;

        if (Math.Abs(finalWidth - width) >= 0.5 ||
            Math.Abs(finalHeight - height) >= 0.5)
        {
            QueueScrollTextBitmapRender(textBlock, state);
            return;
        }

        state.Bitmap = bitmap;
        state.CapturedText = sourceText;
        state.CapturedWidth = width;
        state.CapturedHeight = height;

        ApplyScrollTextBitmap(
            textBlock,
            state,
            bitmap,
            width,
            height);
    }

    private static void ApplyScrollTextBitmap(
        TextBlock textBlock,
        ScrollTextBitmapState state,
        RenderTargetBitmap bitmap,
        double width,
        double height)
    {
        Image? overlay = state.Overlay;
        if (overlay == null)
            return;

        overlay.Width = width;
        overlay.Height = height;

        overlay.Source = bitmap;
        ElementCompositionPreview
            .GetElementVisual(overlay)
            .IsPixelSnappingEnabled = false;
        overlay.Visibility = Visibility.Visible;

        textBlock.Opacity = 0.0;
    }

    private static Image? FindScrollTextBitmapOverlay(
        TextBlock textBlock)
    {
        if (VisualTreeHelper.GetParent(textBlock) is not Panel parent)
            return null;

        int childCount = VisualTreeHelper.GetChildrenCount(parent);

        for (int i = 0; i < childCount; i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is Image image &&
                string.Equals(
                    image.Tag as string,
                    "ScrollTextBitmapOverlay",
                    StringComparison.Ordinal))
            {
                if (parent is Canvas)
                {
                    Canvas.SetLeft(image, Canvas.GetLeft(textBlock));
                    Canvas.SetTop(image, Canvas.GetTop(textBlock));
                }
                else if (parent is Grid)
                {
                    Grid.SetRow(image, Grid.GetRow(textBlock));
                    Grid.SetColumn(image, Grid.GetColumn(textBlock));
                    Grid.SetRowSpan(image, Grid.GetRowSpan(textBlock));
                    Grid.SetColumnSpan(image, Grid.GetColumnSpan(textBlock));

                    image.Margin = textBlock.Margin;
                    image.HorizontalAlignment = textBlock.HorizontalAlignment;
                    image.VerticalAlignment = textBlock.VerticalAlignment;
                }

                image.Stretch = Stretch.Fill;
                image.IsHitTestVisible = false;

                return image;
            }
        }

        return null;
    }
}
