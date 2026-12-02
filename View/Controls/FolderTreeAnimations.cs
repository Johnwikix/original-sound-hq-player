using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Metrics = Windows.UI.Core.AnimationMetrics;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>复现系统 AddDelete 的缩放和透明度，缩短入场等待及增删时长；拥有本视图复用的 Composition 资源。</summary>
internal sealed class FolderTreeAnimations : IDisposable
{
    // 系统模板提供缩放、透明度和缓动曲线；目录行使用固定时长，避免向 Composition 传入零时长。
    private static readonly TimeSpan EnterDelay = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan EnterDuration = TimeSpan.FromMilliseconds(167);
    internal static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(50);
    private readonly Windows.Foundation.Point _enterOrigin;
    private readonly Windows.Foundation.Point _exitOrigin;
    private readonly Compositor _compositor;
    private readonly List<CompositionObject> _resources = [];
    private readonly CompositionAnimationGroup _show;
    private readonly CompositionAnimationGroup _hide;

    internal FolderTreeAnimations(Compositor compositor)
    {
        _compositor = compositor;
        var add = new Metrics.AnimationDescription(Metrics.AnimationEffect.AddToGrid, Metrics.AnimationEffectTarget.Added);
        var delete = new Metrics.AnimationDescription(Metrics.AnimationEffect.DeleteFromGrid, Metrics.AnimationEffectTarget.Deleted);
        var enterScale = Find<Metrics.ScaleAnimation>(add);
        var exitScale = Find<Metrics.ScaleAnimation>(delete);
        var enterOpacity = Find<Metrics.OpacityAnimation>(add);
        var exitOpacity = Find<Metrics.OpacityAnimation>(delete);
        _enterOrigin = enterScale.NormalizedOrigin;
        _exitOrigin = exitScale.NormalizedOrigin;
        try
        {
            _show = Group(Opacity(enterOpacity, 0, EnterDuration, EnterDelay), Scale(enterScale, EnterDuration, EnterDelay));
            _hide = Group(Opacity(exitOpacity, 1, ExitDuration, TimeSpan.Zero), Scale(exitScale, ExitDuration, TimeSpan.Zero));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal TimeSpan Enter(FrameworkElement row)
    {
        var visual = Prepare(row, _enterOrigin);
        visual.StartAnimationGroup(_show);
        return EnterDelay + EnterDuration;
    }

    internal CompositionAnimationGroup Exit => _hide;
    internal Visual PrepareExit(FrameworkElement row) => Prepare(row, _exitOrigin);

    private static Visual Prepare(FrameworkElement row, Windows.Foundation.Point origin)
    {
        var visual = ElementCompositionPreview.GetElementVisual(row);
        visual.CenterPoint = new Vector3((float)(row.ActualWidth * origin.X), (float)(row.ActualHeight * origin.Y), 0);
        return visual;
    }

    private ScalarKeyFrameAnimation Opacity(Metrics.OpacityAnimation profile, float initial, TimeSpan duration, TimeSpan delay)
    {
        var animation = Own(_compositor.CreateScalarKeyFrameAnimation());
        animation.Target = "Opacity";
        animation.Duration = duration;
        animation.DelayTime = delay;
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        animation.InsertKeyFrame(0, profile.InitialOpacity ?? initial);
        animation.InsertKeyFrame(1, profile.FinalOpacity, Easing(profile.Control1, profile.Control2));
        return animation;
    }

    private Vector3KeyFrameAnimation Scale(Metrics.ScaleAnimation profile, TimeSpan duration, TimeSpan delay)
    {
        var animation = Own(_compositor.CreateVector3KeyFrameAnimation());
        animation.Target = "Scale";
        animation.Duration = duration;
        animation.DelayTime = delay;
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        animation.InsertKeyFrame(0, new Vector3(profile.InitialScaleX ?? 1, profile.InitialScaleY ?? 1, 1));
        animation.InsertKeyFrame(1, new Vector3(profile.FinalScaleX, profile.FinalScaleY, 1), Easing(profile.Control1, profile.Control2));
        return animation;
    }

    private CompositionAnimationGroup Group(CompositionAnimation opacity, CompositionAnimation scale)
    {
        var group = Own(_compositor.CreateAnimationGroup());
        group.Add(opacity);
        group.Add(scale);
        return group;
    }

    private CompositionEasingFunction Easing(Windows.Foundation.Point first, Windows.Foundation.Point second)
        => Own(_compositor.CreateCubicBezierEasingFunction(new Vector2((float)first.X, (float)first.Y), new Vector2((float)second.X, (float)second.Y)));

    private T Own<T>(T resource) where T : CompositionObject
    {
        _resources.Add(resource);
        return resource;
    }

    private static T Find<T>(Metrics.AnimationDescription description) where T : class
    {
        foreach (var animation in description.Animations)
            if (animation is T value) return value;
        throw new InvalidOperationException("The system animation profile is incomplete.");
    }

    public void Dispose()
    {
        for (int i = _resources.Count - 1; i >= 0; i--) _resources[i].Dispose();
        _resources.Clear();
    }
}
