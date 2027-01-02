using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace WinOTP.Controls;

internal static class UiMotion
{
    private static readonly UISettings Settings = new();
    private static readonly Dictionary<UIElement, Storyboard> PopupAnimations = new();
    public static bool Enabled => Settings.AnimationsEnabled;
    public static bool? OverlayAnimations { get; set; }
    public static bool OverlaysEnabled => OverlayAnimations ?? Enabled;

    public static void SetOpacity(UIElement element, float opacity)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.Opacity = opacity;
    }

    public static async Task FadeTo(float target, int milliseconds, params UIElement[] elements)
    {
        if (!OverlaysEnabled)
        {
            foreach (var element in elements) SetOpacity(element, target);
            return;
        }

        var visuals = Array.ConvertAll(elements, ElementCompositionPreview.GetElementVisual);
        var compositor = visuals[0].Compositor;
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        using var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.3f), new Vector2(0.3f, 1));
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.Duration = duration;
        animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        animation.InsertExpressionKeyFrame(0, "this.StartingValue");
        animation.InsertKeyFrame(1, target, easing);
        using var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.Completed += (_, _) => completed.TrySetResult();
        foreach (var visual in visuals) visual.StartAnimation("Opacity", animation);
        batch.End();

        // A window can be destroyed while its composition batch is still running.
        await Task.WhenAny(completed.Task, Task.Delay(duration + TimeSpan.FromMilliseconds(50)));
    }

    public static void PreparePopup(UIElement element, Point origin, double scale)
    {
        if (PopupAnimations.Remove(element, out var active)) active.Stop();
        element.RenderTransformOrigin = origin;
        element.RenderTransform = new ScaleTransform { ScaleX = scale, ScaleY = scale };
        element.Opacity = 0;
    }

    public static async Task AnimatePopup(UIElement element, double opacity, double scale, int milliseconds)
    {
        if (!OverlaysEnabled || element.RenderTransform is not ScaleTransform transform)
        {
            ResetPopup(element);
            return;
        }

        // XAML owns the transform so pointer targets follow what is drawn.
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var storyboard = new Storyboard();
        AddAnimation(element, nameof(UIElement.Opacity), element.Opacity, opacity);
        AddAnimation(transform, nameof(ScaleTransform.ScaleX), transform.ScaleX, scale);
        AddAnimation(transform, nameof(ScaleTransform.ScaleY), transform.ScaleY, scale);
        if (PopupAnimations.Remove(element, out var previous)) previous.Stop();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storyboard.Completed += (_, _) => completed.TrySetResult();
        PopupAnimations[element] = storyboard;
        storyboard.Begin();
        await Task.WhenAny(completed.Task, Task.Delay(duration + TimeSpan.FromMilliseconds(50)));
        if (!PopupAnimations.TryGetValue(element, out var active) || active != storyboard) return;
        PopupAnimations.Remove(element);
        element.Opacity = opacity;
        transform.ScaleX = transform.ScaleY = scale;
        storyboard.Stop();

        void AddAnimation(DependencyObject target, string property, double from, double to)
        {
            var animation = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = duration,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
    }

    public static void ResetPopup(UIElement element)
    {
        if (PopupAnimations.Remove(element, out var active)) active.Stop();
        if (element.RenderTransform is ScaleTransform transform) transform.ScaleX = transform.ScaleY = 1;
        element.Opacity = 1;
    }

    public static void Enter(UIElement element, float verticalOffset = 4)
    {
        if (!Enabled) return;

        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.23f, 1), new Vector2(0.32f, 1));
        using var fade = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.3f), new Vector2(0.3f, 1));
        using var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = TimeSpan.FromMilliseconds(140);
        opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        opacity.InsertKeyFrame(0, 0);
        opacity.InsertKeyFrame(1, 1, fade);
        visual.StartAnimation("Opacity", opacity);

        using var translation = compositor.CreateVector3KeyFrameAnimation();
        translation.Duration = TimeSpan.FromMilliseconds(160);
        translation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        translation.InsertKeyFrame(0, new Vector3(0, verticalOffset, 0));
        translation.InsertKeyFrame(1, Vector3.Zero, easing);
        visual.Properties.StartAnimation("Translation", translation);
    }
}
