using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Globalization;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View
{
    /// <summary>
    /// 播放统计页面：展示选定时间范围内的收听统计（总时长、热度图、时段活跃度、Top 歌曲 / 歌手 / 专辑）。
    /// </summary>
    public sealed partial class StatsPage : Page
    {
        public StatsViewModel ViewModel { get; }
        private string[] BreadcrumbItems { get; } = [ToolUtils.GetString("StatsTitle")];
        private bool _restoreReportScroll;

        public StatsPage()
        {
            ViewModel = App.Services.GetRequiredService<StatsViewModel>();
            this.InitializeComponent();

            this.NavigationCacheMode = NavigationCacheMode.Disabled;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _restoreReportScroll = e.NavigationMode == NavigationMode.Back;
            ViewModel.OnPageActive();
        }

        private void OpenListeningReport(object? sender, EventArgs e)
        {
            if (Frame?.Content != this) return;
            ViewModel.ReportReturnOffset = StatsScroll.VerticalOffset;
            Frame.Navigate(typeof(ListeningReportPage), null,
                new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight });
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            ViewModel.OnPageInactive();
        }

        /// <summary>按当前 UI 文化设置热度图左侧 7 个星期刻度（首日起，逐行递增）。</summary>
        private void StatsPage_Loaded(object sender, RoutedEventArgs e)
        {
            var dtfi = CultureInfo.CurrentUICulture.DateTimeFormat;
            int first = (int)dtfi.FirstDayOfWeek;
            HeatmapLabel0.Text = dtfi.GetDayName((DayOfWeek)(first % 7));
            HeatmapLabel1.Text = dtfi.GetDayName((DayOfWeek)((first + 1) % 7));
            HeatmapLabel2.Text = dtfi.GetDayName((DayOfWeek)((first + 2) % 7));
            HeatmapLabel3.Text = dtfi.GetDayName((DayOfWeek)((first + 3) % 7));
            HeatmapLabel4.Text = dtfi.GetDayName((DayOfWeek)((first + 4) % 7));
            HeatmapLabel5.Text = dtfi.GetDayName((DayOfWeek)((first + 5) % 7));
            HeatmapLabel6.Text = dtfi.GetDayName((DayOfWeek)((first + 6) % 7));
            if (!_restoreReportScroll) return;
            _restoreReportScroll = false;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsLoaded) return;
                StatsScroll.UpdateLayout();
                StatsScroll.ChangeView(null, ViewModel.ReportReturnOffset, null, disableAnimation: true);
            });
        }
    }
}