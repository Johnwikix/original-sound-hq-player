using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View
{
    public sealed partial class ArtistPage : Page, ILibraryTab
    {
        private readonly ConnectedAnimationScope _coverAnimation;
        public ArtistViewModel ViewModel { get; }

        public ArtistPage()
        {
            ViewModel = App.Services.GetRequiredService<ArtistViewModel>();
            this.InitializeComponent();
            _coverAnimation = new ConnectedAnimationScope(this, "ArtistCover");
            DataContext = this;
        }

        LibraryTabViews ILibraryTab.Views => new(ArtistsGridView, BrowseZoom, ZoomedOutGridView, DetailView, ViewModel.AppViewModel.CurrentArtistObj?.Id);

        void ILibraryTab.Release()
        {
            Bindings.StopTracking();
            ArtistsGridView.ItemsSource = null;
            DetailView?.ReleaseView();
            ZoomedOutGridView.ItemsSource = null;
        }

        void ILibraryTab.Activate()
        {
            ViewModel.ReceiveNavigation();
            Bindings.Initialize();
            if (ViewModel.IsInDetailMode) EnsureDetail();
            DetailView?.ViewModel.IsClosingForTransition = false;
        }

        void ILibraryTab.Deactivate()
        {
            ViewModel.LeaveNavigation();
            _coverAnimation.Cancel();
            DetailView?.ViewModel.IsClosingForTransition = false;
            // 缓存的网格仍需接收空 View，解除隐藏页对旧曲库分组的引用。
        }

        private void ArtistGridView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (DetailView?.ViewModel.IsClosingForTransition == true) return;
            var gridView = sender as GridView;
            var item = gridView?.ContainerFromItem(e.ClickedItem)?.As<GridViewItem>();
            var coverBorder = FindCoverBorderInItem(item);
            bool animate = _coverAnimation.Prepare(coverBorder);
            SetEntryTransitions();
            ViewModel.ArtistGridView_ItemClick(sender, e);
            if (animate) _coverAnimation.StartDeferred(() => DetailView?.DetailCoverBorder);
        }

        public void CollapseDetail()
        {
            if (!ViewModel.IsInDetailMode) return;
            var item = ViewModel.AppViewModel.CurrentArtistObj is { } selected
                ? ArtistsGridView.ContainerFromItem(selected)?.As<GridViewItem>() : null;
            var source = FindCoverBorderInItem(item);
            bool animate = source is not null && _coverAnimation.Prepare(DetailView.DetailCoverBorder);
            if (!animate) _coverAnimation.Cancel();
            SetExitTransitions();
            DetailView.ViewModel.IsClosingForTransition = animate;
            ViewModel.CollapseDetail();
            if (animate) _coverAnimation.StartDeferred(() => source, FinishCoverTransition);
        }

        private void FinishCoverTransition()
        {
            DetailView.ViewModel.IsClosingForTransition = false;
            DetailView.ViewModel.RefreshFromAppState();
        }

        private static Border? FindCoverBorderInItem(GridViewItem? item)
        {
            if (item is null) return null;
            return ToolUtils.FindVisualChild<Border>(item, b => b.Name == "CoverBorder");
        }

        public void EnterDetailFromCrossLink()
        {
            _coverAnimation.Cancel();
            SetEntryTransitions();
            DetailView.ViewModel.IsClosingForTransition = false;
            ViewModel.EnterDetailFromCrossLink();
        }
        public void RefreshDetailView() => ViewModel.RefreshDetailView();

        // FindName materializes the x:Load placeholder. Keep it through the return
        // animation and warm tab switches, then release it with this tab.
        private void EnsureDetail()
        {
            if (DetailView is null) FindName(nameof(DetailView));
        }

        private void SetEntryTransitions()
        {
            EnsureDetail();
            DetailView.OpacityTransition = TransitionCache.Slow;
            BrowseZoom.OpacityTransition = TransitionCache.Fast;
        }

        private void SetExitTransitions()
        {
            DetailView.OpacityTransition = TransitionCache.Fast;
            BrowseZoom.OpacityTransition = TransitionCache.Slow;
        }
    }
}
