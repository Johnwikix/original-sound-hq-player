using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using System.Windows.Input;
using WinUIMusicPlayer.Extensions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.View.Controls;

public sealed partial class MusicGroupGridCardControl : UserControl
{
    public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(
        nameof(Music), typeof(Music), typeof(MusicGroupGridCardControl),
        new PropertyMetadata(null, static (sender, _) => ((MusicGroupGridCardControl)sender).CloseMenu()));

    public static readonly DependencyProperty IsArtistProperty = DependencyProperty.Register(
        nameof(IsArtist), typeof(bool), typeof(MusicGroupGridCardControl), new PropertyMetadata(false));

    public static readonly DependencyProperty PlayCommandProperty = DependencyProperty.Register(
        nameof(PlayCommand), typeof(ICommand), typeof(MusicGroupGridCardControl), new PropertyMetadata(null));

    private bool _actionsActive;
    private bool _menuOpen;
    private MusicGroupGridCardActions? _menuTracker;

    public Music? Music
    {
        get => (Music?)GetValue(MusicProperty);
        set => SetValue(MusicProperty, value);
    }

    public bool IsArtist
    {
        get => (bool)GetValue(IsArtistProperty);
        set => SetValue(IsArtistProperty, value);
    }

    public ICommand? PlayCommand
    {
        get => (ICommand?)GetValue(PlayCommandProperty);
        set => SetValue(PlayCommandProperty, value);
    }

    public MusicGroupGridCardControl()
    {
        InitializeComponent();
        Unloaded += (_, _) => { if (!IsLoaded) ResetActions(); };
    }

    private CornerRadius GetCoverCornerRadius(bool isArtist) => new(isArtist ? 79 : 10);
    private double GetCardHeight(bool isArtist) => isArtist ? 200 : 210;
    private string GetCoverGlyph(bool isArtist) => isArtist ? "\uE77B" : "\uE93C";
    private Music? GetCoverSource(Music? group, Music? artistSource) => artistSource ?? group;
    private string? GetTitle(string? album, string? artist, bool isArtist) => isArtist ? artist : album;
    private string GetAlbumSongCount(string? album, bool isArtist) =>
        isArtist || album is null ? string.Empty : BindUtils.AlbumSongsConverter(album);

    internal void SetActionsActive(bool active)
    {
        _actionsActive = active;
        UpdateActions();
    }

    internal void ResetActions()
    {
        _actionsActive = false;
        CloseMenu();
        UpdateActions();
    }

    internal void CloseMenu()
    {
        if (_menuOpen) MoreBtn.Flyout.Hide();
    }

    private void OnMenuOpening(object sender, object args)
    {
        if (sender is not MenuFlyout flyout || Music is not { } group) return;

        // 菜单项捕获这次打开对应的卡片，网格回收后也不会切换目标。
        MenuFlyoutExtensions.RebuildItems(flyout, MusicGroupCommands.CreateMenu(group, IsArtist));
        _menuOpen = true;
        _menuTracker = MusicGroupGridCardActions.TrackOpenMenu(this);
        UpdateActions();
    }

    private void OnMenuClosed(object sender, object args)
    {
        if (sender is MenuFlyout flyout) flyout.Items.Clear();
        _menuOpen = false;
        _menuTracker?.ClearOpenMenu(this);
        _menuTracker = null;
        UpdateActions();
    }

    private void UpdateActions()
    {
        bool show = _actionsActive || _menuOpen;
        // Inactive and recycled cards must not create a flyout just to hide it.
        var overlay = ActionOverlay;
        if (overlay is null)
        {
            if (!show) return;
            overlay = (Grid)FindName(nameof(ActionOverlay));
        }
        if (overlay.IsHitTestVisible == show) return;

        overlay.IsHitTestVisible = show;
        overlay.Opacity = show ? 1 : 0;
        DeviceBadge.Opacity = show ? 0 : 1;
        SetButtonActive(PlayBtn, show);
        SetButtonActive(MoreBtn, show);
    }

    private static void SetButtonActive(Button button, bool active)
    {
        button.IsTabStop = active;
        AutomationProperties.SetAccessibilityView(button, active ? AccessibilityView.Control : AccessibilityView.Raw);
    }
}
