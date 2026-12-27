using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace playerr.WinUI;

/// <summary>
/// WinUI 3 exposes RectangleGeometry as UIElement.Clip.
/// Shape clips that must be circular or rounded are applied to the
/// backing Composition visuals instead of using WPF-only XAML geometry.
/// </summary>
public sealed partial class MainWindow
{
    private bool _compositionClipsApplied;

    private void ApplyCompositionClips()
    {
        if (_compositionClipsApplied)
            return;

        ApplyEllipseClip(
            VinylPanel,
            width: 1500,
            height: 1500,
            radiusX: 750,
            radiusY: 750);

        ApplyRoundedRectangleClip(
            AlbumCoverImage,
            width: 460,
            height: 460,
            cornerRadius: 11);

        ApplyEllipseClip(
            VinylCenterImage,
            width: 410,
            height: 410,
            radiusX: 205,
            radiusY: 205);

        _compositionClipsApplied = true;
    }

    private static void ApplyRoundedArtworkClip(Image image)
    {
        ApplyRoundedRectangleClip(
            image,
            width: 76,
            height: 76,
            cornerRadius: 4);
    }

    private static void ApplyEllipseClip(
        UIElement element,
        float width,
        float height,
        float radiusX,
        float radiusY)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        Compositor compositor = visual.Compositor;

        CompositionEllipseGeometry geometry =
            compositor.CreateEllipseGeometry();

        geometry.Center = new Vector2(width / 2f, height / 2f);
        geometry.Radius = new Vector2(radiusX, radiusY);

        visual.Clip = compositor.CreateGeometricClip(geometry);
    }

    private static void ApplyRoundedRectangleClip(
        UIElement element,
        float width,
        float height,
        float cornerRadius)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        Compositor compositor = visual.Compositor;

        CompositionRoundedRectangleGeometry geometry =
            compositor.CreateRoundedRectangleGeometry();

        geometry.Size = new Vector2(width, height);
        geometry.CornerRadius =
            new Vector2(cornerRadius, cornerRadius);

        visual.Clip = compositor.CreateGeometricClip(geometry);
    }
}
