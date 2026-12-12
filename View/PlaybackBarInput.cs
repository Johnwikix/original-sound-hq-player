using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using System;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View;

/// <summary>两套布局复用同一组输入规则和命令。这里不保存控件或独立的播放状态。</summary>
internal sealed class PlaybackBarInput(MainViewModel model)
{
    internal void Attach(Slider progress, Button volumeButton, Slider volume)
    {
        progress.Loaded += OnProgressLoaded;
        progress.PointerEntered += OnProgressEntered;
        progress.PointerExited += OnProgressExited;
        volumeButton.PointerWheelChanged += OnVolumeWheel;
        volume.PointerEntered += OnVolumeEntered;
        volume.PointerExited += OnVolumeExited;
        volume.PointerWheelChanged += OnVolumeWheel;
    }

    private void OnProgressLoaded(object sender, RoutedEventArgs args)
    {
        if (ToolUtils.FindVisualChild<Thumb>((Slider)sender) is not { } thumb) return;
        thumb.DragStarted -= OnDragStarted;
        thumb.DragCompleted -= OnDragCompleted;
        thumb.DragStarted += OnDragStarted;
        thumb.DragCompleted += OnDragCompleted;
    }

    private void OnProgressEntered(object sender, PointerRoutedEventArgs args) => model.AppViewModel.IsMouseOverProgressBar = true;
    private void OnProgressExited(object sender, PointerRoutedEventArgs args) => model.AppViewModel.IsMouseOverProgressBar = false;
    private void OnVolumeEntered(object sender, PointerRoutedEventArgs args) => model.AppViewModel.IsMouseOverVolumeSlider = true;
    private void OnVolumeExited(object sender, PointerRoutedEventArgs args) => model.AppViewModel.IsMouseOverVolumeSlider = false;

    private void OnVolumeWheel(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Slider && !model.AppViewModel.IsMouseOverVolumeSlider) return;
        int step = sender is Slider ? 1 : 5;
        int delta = args.GetCurrentPoint((UIElement)sender).Properties.MouseWheelDelta;
        if (delta != 0) model.AppViewModel.AdjustVolume(Math.Sign(delta) * step);
        args.Handled = true;
    }

    private void OnDragStarted(object sender, DragStartedEventArgs args)
    {
        if (model.AppViewModel.CanSeekDisplayedPlayback)
            model.AppViewModel.IsUserDraggingProgressSlider = true;
    }

    private void OnDragCompleted(object sender, DragCompletedEventArgs args)
    {
        var playback = model.AppViewModel;
        bool dragging = playback.IsUserDraggingProgressSlider;
        playback.IsUserDraggingProgressSlider = false;
        if (!dragging || args.Canceled || !playback.CanSeekDisplayedPlayback) return;
        var (_, totalMs) = playback.GetDisplayedTimeProgressCache();
        long position = Math.Max(0, Math.Min((long)(playback.ProgressSlider * 1000), totalMs));
        playback.IsManualSelect = true;
        try { model.PlayerCommandService.ChangeWaveChannelTime(position); }
        finally { playback.IsManualSelect = false; }
    }
}
