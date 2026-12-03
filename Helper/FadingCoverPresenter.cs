using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace WinUIMusicPlayer.Helper;

/// <summary>Owns the decoded sources for the current image and its outgoing layer.</summary>
internal sealed class FadingCoverPresenter(
    Image image, UIElement? placeholder = null, Func<bool>? animationsEnabled = null) : IDisposable
{
    private static readonly UISettings MotionSettings = new();
    private Image? _outgoing;
    private Border? _blendHost;
    private CoverFadeTransition? _motion;
    private bool _fadingToPlaceholder;

    internal void Show(ImageSource? source, TimeSpan duration)
    {
        var old = image.Source;
        if (ReferenceEquals(old, source))
        {
            if (_fadingToPlaceholder)
            {
                _motion?.Stop();
                _fadingToPlaceholder = false;
                Finish();
            }
            return;
        }

        _motion?.Stop();
        _fadingToPlaceholder = false;
        ClearOutgoing(source);

        bool animate = duration > TimeSpan.Zero && image.IsLoaded && image.Visibility == Visibility.Visible &&
            double.IsFinite(image.ActualWidth) && image.ActualWidth > 0 &&
            double.IsFinite(image.ActualHeight) && image.ActualHeight > 0 &&
            (animationsEnabled?.Invoke() ?? MotionSettings.AnimationsEnabled);
        if (!animate)
        {
            _motion = null;
            RemoveLayers();
            image.Source = source;
            (old as IDisposable)?.Dispose();
            Finish();
            return;
        }

        if (source is null)
        {
            if (placeholder is not null) placeholder.Visibility = Visibility.Visible;
            _fadingToPlaceholder = old is not null;
            if (_fadingToPlaceholder && GetMotion().TryStart(duration, fadeOut: true)) return;
            Finish();
            return;
        }

        if (old is not null && image.Parent is Grid parent)
        {
            PrepareLayers(parent, old);
            image.Source = source;
            if (GetMotion().TryStart(duration, blend: (_outgoing!, _blendHost!))) return;
        }
        else
        {
            image.Source = source;
            (old as IDisposable)?.Dispose();
            if (placeholder is not null && GetMotion().TryStart(duration)) return;
        }
        Finish();
    }

    private CoverFadeTransition GetMotion() => _motion ??= new CoverFadeTransition(image, Finish);

    private void PrepareLayers(Grid parent, ImageSource old)
    {
        if (!ReferenceEquals(_outgoing?.Parent, parent))
        {
            RemoveLayers();
            _outgoing = new Image { IsHitTestVisible = false };
            _blendHost = new Border { IsHitTestVisible = false };
            int position = parent.Children.IndexOf(image) + 1;
            parent.Children.Insert(position, _outgoing);
            parent.Children.Insert(position + 1, _blendHost);
        }
        var outgoing = _outgoing!;
        outgoing.Stretch = image.Stretch;
        outgoing.HorizontalAlignment = image.HorizontalAlignment;
        outgoing.VerticalAlignment = image.VerticalAlignment;
        outgoing.Width = image.Width;
        outgoing.Height = image.Height;
        outgoing.MinWidth = image.MinWidth;
        outgoing.MinHeight = image.MinHeight;
        outgoing.MaxWidth = image.MaxWidth;
        outgoing.MaxHeight = image.MaxHeight;
        outgoing.Margin = image.Margin;
        CopyGridPosition(outgoing);
        CopyGridPosition(_blendHost!);
        outgoing.Source = old;
        outgoing.Visibility = Visibility.Visible;
        _blendHost!.Visibility = Visibility.Visible;
    }

    private void CopyGridPosition(FrameworkElement layer)
    {
        Grid.SetRow(layer, Grid.GetRow(image));
        Grid.SetColumn(layer, Grid.GetColumn(image));
        Grid.SetRowSpan(layer, Grid.GetRowSpan(image));
        Grid.SetColumnSpan(layer, Grid.GetColumnSpan(image));
        Canvas.SetZIndex(layer, Canvas.GetZIndex(image));
    }

    private void Finish()
    {
        if (_fadingToPlaceholder)
        {
            _fadingToPlaceholder = false;
            var old = image.Source;
            image.Source = null;
            (old as IDisposable)?.Dispose();
        }
        ClearOutgoing();
        if (placeholder is not null)
            placeholder.Visibility = image.Source is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearOutgoing(ImageSource? keep = null)
    {
        if (_outgoing is null) return;
        var old = _outgoing.Source;
        _outgoing.Source = null;
        _outgoing.Visibility = Visibility.Collapsed;
        if (_blendHost is not null) _blendHost.Visibility = Visibility.Collapsed;
        if (!ReferenceEquals(old, keep)) (old as IDisposable)?.Dispose();
    }

    private void RemoveLayers()
    {
        if (_outgoing?.Parent is Grid imageParent) imageParent.Children.Remove(_outgoing);
        if (_blendHost?.Parent is Grid hostParent) hostParent.Children.Remove(_blendHost);
        _outgoing = null;
        _blendHost = null;
    }

    internal void ReleaseTransitions()
    {
        _motion?.Dispose();
        _motion = null;
        Finish();
        RemoveLayers();
    }

    public void Dispose()
    {
        ReleaseTransitions();
        var source = image.Source;
        image.Source = null;
        (source as IDisposable)?.Dispose();
        if (placeholder is not null) placeholder.Visibility = Visibility.Visible;
    }
}
