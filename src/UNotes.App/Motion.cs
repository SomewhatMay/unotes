using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace UNotes.App;

/// <summary>
/// The app's one set of durations and motions. Everything here runs on the compositor after a single
/// property change, so nothing ticks on the UI thread or repaints the ink canvas.
/// </summary>
public static class Motion
{
    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan Panel = TimeSpan.FromMilliseconds(200);

    private static readonly UISettings SystemSettings = new();

    /// <summary>False when the user turned off "Animation effects" in Windows.</summary>
    public static bool Enabled => SystemSettings.AnimationsEnabled;

    /// <summary>Fades (and slides from <paramref name="slideFrom"/>) whenever the element's Visibility changes.</summary>
    public static void AnimateVisibility(UIElement element, Vector2 slideFrom = default)
    {
        if (!Enabled) return;
        var compositor = ElementCompositionPreview.GetElementVisual(element).Compositor;
        bool slides = slideFrom != default;
        if (slides) ElementCompositionPreview.SetIsTranslationEnabled(element, true);

        var offset = new Vector3(slideFrom, 0);
        ElementCompositionPreview.SetImplicitShowAnimation(element, Build(compositor, 0, 1, slides ? offset : null, Vector3.Zero, Panel, easeOut: true));
        ElementCompositionPreview.SetImplicitHideAnimation(element, Build(compositor, 1, 0, slides ? Vector3.Zero : null, offset, Fast, easeOut: false));
    }

    /// <summary>One-off entrance for content that was just replaced.</summary>
    public static void Enter(UIElement element, float slideUp = 8)
    {
        if (!Enabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        visual.StartAnimationGroup(Build(visual.Compositor, 0, 1, new Vector3(0, slideUp, 0), Vector3.Zero, Panel, easeOut: true));
    }

    /// <summary>Card lift on hover and dip on press. Growing (never moving) keeps the pointer inside, so the edge cannot flicker.</summary>
    public static void AddCardHover(FrameworkElement card)
    {
        if (!Enabled) return;
        card.ScaleTransition = new Vector3Transition { Duration = Fast };

        void ScaleTo(float s)
        {
            card.CenterPoint = new Vector3((float)card.ActualWidth / 2, (float)card.ActualHeight / 2, 0);
            card.Scale = new Vector3(s, s, 1);
        }

        card.PointerEntered += (_, _) => ScaleTo(1.02f);
        card.PointerExited += (_, _) => ScaleTo(1f);
        card.PointerCanceled += (_, _) => ScaleTo(1f);
        card.PointerCaptureLost += (_, _) => ScaleTo(1f);
        card.PointerPressed += (_, _) => ScaleTo(0.99f);
        card.PointerReleased += (_, _) => ScaleTo(1.02f);
    }

    private static CompositionAnimationGroup Build(
        Compositor compositor, float fromOpacity, float toOpacity, Vector3? fromOffset, Vector3 toOffset, TimeSpan duration, bool easeOut)
    {
        var ease = easeOut
            ? compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f))
            : compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(1f, 1f));
        var group = compositor.CreateAnimationGroup();

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Target = "Opacity";
        fade.Duration = duration;
        fade.InsertKeyFrame(0, fromOpacity);
        fade.InsertKeyFrame(1, toOpacity, ease);
        group.Add(fade);

        if (fromOffset is { } start)
        {
            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.Target = "Translation";
            slide.Duration = duration;
            slide.InsertKeyFrame(0, start);
            slide.InsertKeyFrame(1, toOffset, ease);
            group.Add(slide);
        }
        return group;
    }
}
