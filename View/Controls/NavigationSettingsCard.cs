using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using System;

namespace WinUIMusicPlayer.View.Controls;

public sealed partial class NavigationSettingsCard : SettingsCard
{
    public event EventHandler? Invoked;

    public NavigationSettingsCard()
    {
        IsClickEnabled = true;
        Click += (_, _) => Invoke();
    }

    private void Invoke()
    {
        if (IsLoaded && IsEnabled && IsClickEnabled && Visibility == Visibility.Visible)
            Invoked?.Invoke(this, EventArgs.Empty);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new NavigationCardAutomationPeer(this);

    // Toolkit 8.2 advertises Invoke on clickable cards but its peer lacks IInvokeProvider.
    private sealed partial class NavigationCardAutomationPeer(NavigationSettingsCard owner)
        : SettingsCardAutomationPeer(owner), IInvokeProvider
    {
        public void Invoke() => owner.DispatcherQueue.TryEnqueue(owner.Invoke);
    }
}
