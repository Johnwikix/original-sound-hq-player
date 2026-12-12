namespace WinUIMusicPlayer.View.Controls;

public sealed partial class MusicGroupDetailControl
{
    internal Microsoft.UI.Xaml.Controls.ListViewBase TrackList => MusicListView;

    // Songs is owned by the library. Its Count binding can retain the tracking
    // object, the ScrollViewer and all realized rows after the outer page dies.
    internal void ReleaseView()
    {
        Bindings.StopTracking();
        MusicListView.ItemsSource = null;
        Content = null;
    }
}
