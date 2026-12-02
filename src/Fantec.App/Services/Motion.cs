using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace Fantec.App.Services;

/// <summary>Short fades for elements that appear and disappear through Visibility. Composition runs them on the GPU.</summary>
internal static class Motion
{
    public static void Fade(UIElement element)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(element).Compositor;
        ElementCompositionPreview.SetImplicitShowAnimation(element, Opacity(compositor, 0, 1, 150));
        ElementCompositionPreview.SetImplicitHideAnimation(element, Opacity(compositor, 1, 0, 100));
    }

    /// <summary>For elements inside templates: <c>Loaded="OnFadeLoaded"</c>.</summary>
    public static void FadeLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement element) Fade(element);
    }

    private static ScalarKeyFrameAnimation Opacity(Compositor compositor, float from, float to, int milliseconds)
    {
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.Target = "Opacity";
        animation.InsertKeyFrame(0, from);
        animation.InsertKeyFrame(1, to, compositor.CreateCubicBezierEasingFunction(new(0.2f, 0), new(0, 1)));
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
        return animation;
    }
}
