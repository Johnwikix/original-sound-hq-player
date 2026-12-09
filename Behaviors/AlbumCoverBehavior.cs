using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Xaml.Interactivity;
using System;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Behaviors;

public class AlbumCoverBehavior : Behavior<Image>, IBehavior
{
    public static readonly DependencyProperty MusicProperty =
        DependencyProperty.Register(nameof(Music), typeof(Music), typeof(AlbumCoverBehavior),
            new PropertyMetadata(null, OnMusicChanged));

    public Music? Music
    {
        get => (Music?)GetValue(MusicProperty);
        set => SetValue(MusicProperty, value);
    }

    public bool Prioritize
    {
        get => _prioritize;
        set
        {
            _prioritize = value;
            _loader?.SetSizing(0, value);
        }
    }

    private bool _prioritize;
    private VisibleCoverLoader? _loader;
    private Storyboard? _fadeInStoryboard;

    private static void OnMusicChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        ((AlbumCoverBehavior)sender)._loader?.SetMusic((Music?)args.NewValue, retainSource: false);
    }

    protected override void OnAttached()
    {
        base.OnAttached();
        var image = AssociatedObject;
        _loader = new VisibleCoverLoader(image, ShowSource, ClearSource, usesCoverSize: true);
        _loader.SetSizing(0, Prioritize);
        _loader.SetMusic(Music, retainSource: false);
        image.Loaded += OnLoaded;
        image.Unloaded += OnUnloaded;
        if (image.IsLoaded) Activate(image);
    }

    void IBehavior.Detach()
    {
        // Interaction also detaches on a stale Unloaded after WinUI reuses an already loaded image.
        // Keep its hooks while it is still loaded and still owns this behavior instance.
        if (AssociatedObject is { IsLoaded: true } image &&
            image.GetValue(Interaction.BehaviorsProperty) is BehaviorCollection behaviors &&
            behaviors.Contains(this)) return;

        Detach();
    }

    protected override void OnDetaching()
    {
        var image = AssociatedObject;
        image.Loaded -= OnLoaded;
        image.Unloaded -= OnUnloaded;
        _loader?.Detach();
        _loader = null;
        ClearSource();
        _fadeInStoryboard = null;
        base.OnDetaching();
    }

    private void OnLoaded(object sender, RoutedEventArgs args) => Activate((Image)sender);

    private void Activate(Image image)
    {
        // Centered images can measure to zero before the first source is assigned.
        _loader?.Attach(VisualTreeHelper.GetParent(image) as FrameworkElement ?? image);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        var image = (Image)sender;
        if (!image.IsLoaded) _loader?.Detach();
        else image.DispatcherQueue.TryEnqueue(CheckUnloaded);
    }

    private void CheckUnloaded()
    {
        if (AssociatedObject is { IsLoaded: false }) _loader?.Detach();
    }

    private void ShowSource(CoverLoadQueue.CoverArtwork artwork)
    {
        if (artwork.Source is null)
        {
            ClearSource();
            return;
        }

        if (AssociatedObject is not { } image)
        {
            DisposeSource(artwork.Source);
            return;
        }
        var previous = image.Source;
        if (!ReferenceEquals(previous, artwork.Source))
        {
            image.Source = null;
            image.Source = artwork.Source;
            DisposeSource(previous);
        }
        if (_fadeInStoryboard is null)
        {
            var animation = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(300),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(animation, image);
            Storyboard.SetTargetProperty(animation, "Opacity");
            _fadeInStoryboard = new Storyboard();
            _fadeInStoryboard.Children.Add(animation);
        }
        _fadeInStoryboard.Stop();
        image.Opacity = 1;
        _fadeInStoryboard.Begin();
    }

    private void ClearSource()
    {
        _fadeInStoryboard?.Stop();
        if (AssociatedObject is not { } image) return;
        var previous = image.Source;
        image.Source = null;
        image.Opacity = 0;
        DisposeSource(previous);
    }

    private static void DisposeSource(ImageSource? source)
    {
        try { (source as IDisposable)?.Dispose(); }
        catch { }
    }
}
