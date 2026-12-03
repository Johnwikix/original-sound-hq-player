using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace WinUIMusicPlayer.Helper;

/// <summary>Owns the decoded sources for a single image and its reusable outgoing layer.</summary>
internal sealed class FadingCoverPresenter(Image image, UIElement? placeholder = null) : IDisposable
{
    private Image? _outgoing;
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
        ClearOutgoing();

        bool animate = duration > TimeSpan.Zero && image.IsLoaded && image.Visibility == Visibility.Visible;
        if (source is null)
        {
            if (placeholder is not null) placeholder.Visibility = Visibility.Visible;
            _fadingToPlaceholder = old is not null;
            if (_fadingToPlaceholder && animate && TryFade(duration, fadeOut: true)) return;
            Finish();
            return;
        }

        if (animate && source is not null && old is not null && image.Parent is Grid parent)
        {
            if (!ReferenceEquals(_outgoing?.Parent, parent))
            {
                RemoveOutgoing();
                _outgoing = new Image
                {
                    IsHitTestVisible = false,
                    Stretch = image.Stretch,
                    HorizontalAlignment = image.HorizontalAlignment,
                    VerticalAlignment = image.VerticalAlignment,
                    Width = image.Width,
                    Height = image.Height,
                    Margin = image.Margin
                };
                Grid.SetRow(_outgoing, Grid.GetRow(image));
                Grid.SetColumn(_outgoing, Grid.GetColumn(image));
                Grid.SetRowSpan(_outgoing, Grid.GetRowSpan(image));
                Grid.SetColumnSpan(_outgoing, Grid.GetColumnSpan(image));
                Canvas.SetZIndex(_outgoing, Canvas.GetZIndex(image));
                // Fade the previous image too, so holes in either image blend with the background.
                parent.Children.Insert(parent.Children.IndexOf(image) + 1, _outgoing);
            }
            _outgoing!.Source = old;
            _outgoing.Visibility = Visibility.Visible;
        }
        image.Source = source;
        if (!ReferenceEquals(old, _outgoing?.Source))
            (old as IDisposable)?.Dispose();

        var outgoing = _outgoing?.Source is null ? null : _outgoing;
        if (animate && (outgoing is not null || placeholder is not null) &&
            TryFade(duration, fadeOut: false, outgoing)) return;
        Finish();
    }

    private bool TryFade(TimeSpan duration, bool fadeOut, Image? outgoing = null)
    {
        _motion ??= new CoverFadeTransition(image, Finish);
        return _motion.TryStart(duration, fadeOut, outgoing);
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

    private void ClearOutgoing()
    {
        if (_outgoing is null) return;
        var old = _outgoing.Source;
        _outgoing.Source = null;
        _outgoing.Visibility = Visibility.Collapsed;
        (old as IDisposable)?.Dispose();
    }

    private void RemoveOutgoing()
    {
        if (_outgoing?.Parent is Grid parent) parent.Children.Remove(_outgoing);
        _outgoing = null;
    }

    internal void ReleaseTransitions()
    {
        _motion?.Dispose();
        _motion = null;
        Finish();
        RemoveOutgoing();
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
