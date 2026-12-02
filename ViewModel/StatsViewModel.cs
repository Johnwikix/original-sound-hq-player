using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Model.Stats;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.ViewModel
{
    /// <summary>统计时间段（滚动口径含今天；AllTime 为全部历史记录）。</summary>
    public enum StatsRange
    {
        PastWeek = 0,
        PastMonth = 1,
        PastQuarter = 2,
        PastYear = 3,
        AllTime = 4,
        Custom = 5,
    }

    /// <summary>
    /// 播放统计页 ViewModel：负责时间范围筛选、数据加载与 Top 列表绑定。
    /// </summary>
    public partial class StatsViewModel : ObservableObject
    {
        private readonly AppViewModel _appViewModel;
        private readonly PlaybackStatsService _statsService;
        private readonly ILogger<StatsViewModel> _logger;
        private bool _active;
        private long _requestedVersion;
        private Task _loadTask = Task.CompletedTask;
        private CancellationTokenSource? _loadCancellation;
        private (DateTimeFormatInfo? LabelFormat, DateTimeFormatInfo? DateFormat, int MaxPlayCount) _appliedHeatmapFormat;
        internal double ReportReturnOffset { get; set; }

        public StatsViewModel(
            AppViewModel appViewModel,
            PlaybackStatsService statsService,
            ILogger<StatsViewModel> logger, ShutdownCoordinator shutdown)
        {
            _appViewModel = appViewModel;
            _statsService = statsService;
            _logger = logger;
            shutdown.RegisterStop(StopAsync);
        }

        // ───────────────────────── 时间范围 ─────────────────────────

        public int SelectedTimeRangeIndex
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    IsCustomRangeSelected = value == (int)StatsRange.Custom;
                    RequestLoad();
                }
            }
        } = (int)StatsRange.PastWeek;

        public bool IsCustomRangeSelected { get => field; set => SetProperty(ref field, value); }
        public DateTimeOffset? CustomStartDate { get => field; set { if (SetProperty(ref field, value) && IsCustomRangeSelected) RequestLoad(); } }
        public DateTimeOffset? CustomEndDate { get => field; set { if (SetProperty(ref field, value) && IsCustomRangeSelected) RequestLoad(); } }
        public TimeSpan CustomStartTime { get => field; set { if (SetProperty(ref field, value) && IsCustomRangeSelected) RequestLoad(); } }
        public TimeSpan CustomEndTime { get => field; set { if (SetProperty(ref field, value) && IsCustomRangeSelected) RequestLoad(); } }

        // ───────────────────────── 汇总数据 ─────────────────────────

        public bool IsLoading { get => field; set => SetProperty(ref field, value); }
        public string TotalDurationText { get => field; set => SetProperty(ref field, value); } = "--";
        public int TracksPlayedCount { get => field; set => SetProperty(ref field, value); }

        /// <summary>时间段内活跃收听的天数。</summary>
        public int ActiveDaysCount { get => field; set => SetProperty(ref field, value); }

        public string PeakHourText { get => field; set => SetProperty(ref field, value); } = "--:--";
        public string QuietHourText { get => field; set => SetProperty(ref field, value); } = "--:--";

        /// <summary>热度图每列 7 天，用空格子对齐一周的首日。首次查询完成前为 null。</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasHeatmapData), nameof(IsHeatmapEmpty))]
        public partial ObservableCollection<HeatmapNode>? HeatmapData { get; private set; }

        public bool HasHeatmapData => HeatmapData is { Count: > 0 };
        public bool IsHeatmapEmpty => HeatmapData is { Count: 0 };

        /// <summary>热度图顶部月份标签（Offset 为所在列像素偏移）。</summary>
        public ObservableCollection<MonthLabel> MonthLabels { get => field; set => SetProperty(ref field, value); } = [];

        /// <summary>24 小时活跃度柱状图数据。</summary>
        public ObservableCollection<HourlyActivityItem> HourlySeriesValues { get => field; set => SetProperty(ref field, value); } = [];

        public ObservableCollection<SongPlayStat> TopSongs { get; } = [];
        public ObservableCollection<ArtistPlayStat> TopArtists { get; } = [];
        public ObservableCollection<AlbumPlayStat> TopAlbums { get; } = [];

        /// <summary>Top 10 歌曲前 5 首（分段视图，与歌手/专辑列逐行对齐）。</summary>
        public ObservableCollection<SongPlayStat> TopSongsFirst { get; } = [];

        /// <summary>Top 10 歌曲第 6-10 首（分段视图，与歌手/专辑列逐行对齐）。</summary>
        public ObservableCollection<SongPlayStat> TopSongsSecond { get; } = [];

        // ── 页面生命周期 ─────────────────────────────────────────

        public void OnPageActive()
        {
            if (_active) return;
            _active = true;
            _appViewModel.IsBackBtnEnable = false;
            _statsService.StatsUpdated += OnStatsUpdated;
            _appViewModel.SongsSourceChanged += RefreshCoverMusic;
            RefreshCoverMusic();
            RequestLoad();
        }

        public void OnPageInactive()
        {
            if (!_active) return;
            _active = false;
            _requestedVersion++;
            _loadCancellation?.Cancel();
            _statsService.StatsUpdated -= OnStatsUpdated;
            _appViewModel.SongsSourceChanged -= RefreshCoverMusic;
        }

        public async Task StopAsync()
        {
            OnPageInactive();
            await _loadTask;
        }

        private void OnStatsUpdated()
        {
            var dq = App.MainWindow?.DispatcherQueue;
            if (dq is null) return;
            _ = dq.TryEnqueue(DispatcherQueuePriority.Normal, RequestLoad);
        }

        private void RequestLoad()
        {
            _requestedVersion++;
            _loadCancellation?.Cancel();
            // 立即刷新；已有查询时，由加载循环在其结束后读取最新请求，避免并行查库。
            if (_active && _loadTask.IsCompleted) _loadTask = LoadDataCoreAsync();
        }

        private (DateTime startUtc, DateTime endUtc) CalculateRange(DateTime now)
        {
            if ((StatsRange)SelectedTimeRangeIndex == StatsRange.Custom)
            {
                DateTime customStart = Combine(CustomStartDate?.LocalDateTime ?? now.Date, CustomStartTime);
                DateTime customEnd = Combine(CustomEndDate?.LocalDateTime ?? now, CustomEndTime);
                if (customEnd < customStart)
                {
                    (customStart, customEnd) = (customEnd, customStart);
                }
                return (customStart.ToUniversalTime(), customEnd.ToUniversalTime());
            }

            if ((StatsRange)SelectedTimeRangeIndex == StatsRange.AllTime)
            {
                // 全部历史记录：起点用 UTC 纪元下限覆盖所有入库会话；必须构造 UTC Kind，本地 Kind 的下限转 UTC 会溢出。
                var allTimeStart = new DateTime(0, DateTimeKind.Utc);
                return (allTimeStart, now.Date.AddDays(1).AddTicks(-1).ToUniversalTime());
            }

            // 滚动口径：过去 N 天（含今天）。
            DateTime startLocal = SelectedTimeRangeIndex switch
            {
                (int)StatsRange.PastMonth => now.Date.AddDays(-29),
                (int)StatsRange.PastQuarter => now.Date.AddDays(-89),
                (int)StatsRange.PastYear => now.Date.AddDays(-364),
                _ => now.Date.AddDays(-6),
            };

            DateTime endLocal = now.Date.AddDays(1).AddTicks(-1);

            return (startLocal.ToUniversalTime(), endLocal.ToUniversalTime());
        }

        private static DateTime Combine(DateTime date, TimeSpan time)
            => new(date.Year, date.Month, date.Day, time.Hours, time.Minutes, time.Seconds, DateTimeKind.Local);

        private async Task LoadDataCoreAsync()
        {
            IsLoading = true;
            try
            {
                while (_active)
                {
                    long version = _requestedVersion;
                    int range = SelectedTimeRangeIndex;
                    DateTime now = DateTime.Now;
                    var (startUtc, endUtc) = CalculateRange(now);
                    DateTime today = now.Date;
                    var heatmapStart = today.AddDays(-364);
                    var heatmapEnd = today.AddDays(1).AddTicks(-1);
                    using var request = new CancellationTokenSource();
                    _loadCancellation = request;
                    try
                    {
                        var snapshot = await _statsService.GetStatsSnapshotAsync(startUtc, endUtc, cancellationToken: request.Token);
                        if (!_active) return;
                        if (version != _requestedVersion) continue;
                        Dictionary<DateTime, int> dailyCounts;
                        if (range == (int)StatsRange.PastYear)
                        {
                            dailyCounts = snapshot.DailyCounts;
                        }
                        else if (range == (int)StatsRange.AllTime)
                        {
                            // 全部时间的快照已含全量每日计数，直接筛出热度图的年度区间，不再扫一遍库。
                            dailyCounts = [];
                            foreach (var pair in snapshot.DailyCounts)
                            {
                                if (pair.Key >= heatmapStart && pair.Key <= heatmapEnd)
                                {
                                    dailyCounts[pair.Key] = pair.Value;
                                }
                            }
                        }
                        else
                        {
                            dailyCounts = await _statsService.GetDailyCountsAsync(heatmapStart, heatmapEnd, request.Token);
                        }
                        if (!_active) return;
                        if (version != _requestedVersion) continue;

                        TotalDurationText = FormatHours(snapshot.TotalListeningSeconds);
                        TracksPlayedCount = snapshot.TracksPlayedCount;
                        ActiveDaysCount = snapshot.ActiveDaysCount;
                        ApplyTopSongs(snapshot.TopSongs);
                        ApplyTopArtists(snapshot.TopArtists);
                        ApplyTopAlbums(snapshot.TopAlbums);
                        UpdateHourlyPeaks(snapshot.HourlyCounts);
                        UpdateHourlySeries(snapshot.HourlyCounts);
                        ApplyHeatmap(dailyCounts, heatmapStart, heatmapEnd);
                    }
                    catch (OperationCanceledException) when (request.IsCancellationRequested)
                    {
                        if (_active) continue;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "加载播放统计失败");
                        if (_active && version != _requestedVersion) continue;
                    }
                    finally { if (ReferenceEquals(_loadCancellation, request)) _loadCancellation = null; }
                    return;
                }
            }
            finally { IsLoading = false; }
        }

        /// <summary>
        /// 增量应用 Top 歌曲：相同歌曲仅更新数值属性（行与封面不重建，避免闪烁）；
        /// 仅对榜单变化项做替换/增删。
        /// </summary>
        private void ApplyTopSongs(List<SongPlayStat> fresh)
        {
            int oldCount = TopSongs.Count;
            int min = Math.Min(oldCount, fresh.Count);
            for (int i = 0; i < min; i++)
            {
                var old = TopSongs[i];
                var next = fresh[i];
                if (old.Title == next.Title && old.Artist == next.Artist && old.MusicId == next.MusicId)
                {
                    ResolveMusic(old);
                    old.PlayCount = next.PlayCount;
                    old.TotalDurationSeconds = next.TotalDurationSeconds;
                    continue;
                }
                ResolveMusic(next);
                TopSongs[i] = next;
            }
            for (int i = oldCount; i < fresh.Count; i++)
            {
                ResolveMusic(fresh[i]);
                TopSongs.Add(fresh[i]);
            }
            for (int i = fresh.Count; i < oldCount; i++)
            {
                TopSongs.RemoveAt(fresh.Count);
            }
            SyncTopSongSegments();
        }

        /// <summary>把 Top 10 歌曲同步为两段（1-5 / 6-10），与左侧歌手/专辑列逐行对齐。</summary>
        private void SyncTopSongSegments()
        {
            SyncSegment(TopSongsFirst, TopSongs, 0, Math.Min(TopSongs.Count, 5));
            SyncSegment(TopSongsSecond, TopSongs, 5, Math.Max(0, Math.Min(TopSongs.Count, 10) - 5));
        }

        /// <summary>增量同步分段视图：复用同一对象引用，避免行重建闪烁。</summary>
        private static void SyncSegment(ObservableCollection<SongPlayStat> dst, IReadOnlyList<SongPlayStat> src, int start, int len)
        {
            int cur = dst.Count;
            for (int i = 0; i < len; i++)
            {
                var item = src[start + i];
                if (i < cur)
                {
                    if (!ReferenceEquals(dst[i], item))
                    {
                        dst[i] = item;
                    }
                }
                else
                {
                    dst.Add(item);
                }
            }
            for (int i = len; i < cur; i++)
            {
                dst.RemoveAt(len);
            }
        }

        /// <summary>
        /// 增量应用 Top 歌手：相同歌手仅更新数值属性，避免行重建闪烁。
        /// </summary>
        private void ApplyTopArtists(List<ArtistPlayStat> fresh)
        {
            int oldCount = TopArtists.Count;
            int min = Math.Min(oldCount, fresh.Count);
            for (int i = 0; i < min; i++)
            {
                var old = TopArtists[i];
                var next = fresh[i];
                if (old.Artist == next.Artist && old.MusicId == next.MusicId)
                {
                    ResolveMusic(old);
                    old.PlayCount = next.PlayCount;
                    old.TotalDurationSeconds = next.TotalDurationSeconds;
                    continue;
                }
                ResolveMusic(next);
                TopArtists[i] = next;
            }
            for (int i = oldCount; i < fresh.Count; i++)
            {
                ResolveMusic(fresh[i]);
                TopArtists.Add(fresh[i]);
            }
            for (int i = fresh.Count; i < oldCount; i++)
            {
                TopArtists.RemoveAt(fresh.Count);
            }
        }

        private void ApplyTopAlbums(List<AlbumPlayStat> fresh)
        {
            int oldCount = TopAlbums.Count;
            int min = Math.Min(oldCount, fresh.Count);
            for (int i = 0; i < min; i++)
            {
                var old = TopAlbums[i];
                var next = fresh[i];
                if (old.Album == next.Album && old.MusicId == next.MusicId)
                {
                    ResolveMusic(old);
                    old.PlayCount = next.PlayCount;
                    old.TotalDurationSeconds = next.TotalDurationSeconds;
                    continue;
                }
                ResolveMusic(next);
                TopAlbums[i] = next;
            }
            for (int i = oldCount; i < fresh.Count; i++)
            {
                ResolveMusic(fresh[i]);
                TopAlbums.Add(fresh[i]);
            }
            for (int i = fresh.Count; i < oldCount; i++)
            {
                TopAlbums.RemoveAt(fresh.Count);
            }
        }

        private void ResolveMusic(SongPlayStat stat)
        {
            _appViewModel.TryFindById(stat.MusicId, out var music);
            stat.Music = music;
        }

        private void ResolveMusic(ArtistPlayStat stat)
        {
            _appViewModel.TryFindById(stat.MusicId, out var music);
            stat.Music = music ?? FindGroupMusic(stat.Artist, isAlbum: false);
        }

        private void ResolveMusic(AlbumPlayStat stat)
        {
            _appViewModel.TryFindById(stat.MusicId, out var music);
            stat.Music = music ?? FindGroupMusic(stat.Album, isAlbum: true);
        }

        /// <summary>历史文件已删除或重新入库时，从当前完整曲库选取同组封面，不受浏览页来源筛选影响。</summary>
        private Music? FindGroupMusic(ReadOnlySpan<char> name, bool isAlbum)
        {
            if (name.IsEmpty) return null;
            var songs = _appViewModel.SongsSource;
            for (int i = 0; i < songs.Count; i++)
            {
                var music = songs[i];
                // 仅在历史 ID 失效的冷路径扫描；Span 比较不分配临时名称或候选集合。
                if ((isAlbum ? music.Album : music.Author).AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return music;
            }
            return null;
        }

        /// <summary>曲库在 UI 线程发布后只刷新封面引用，保留榜单对象、计数与在途统计查询。</summary>
        private void RefreshCoverMusic()
        {
            if (!_active) return;
            foreach (var stat in TopSongs) ResolveMusic(stat);
            foreach (var stat in TopArtists) ResolveMusic(stat);
            foreach (var stat in TopAlbums) ResolveMusic(stat);
        }

        private static string FormatHours(double totalSeconds)
        {
            return (totalSeconds / 3600.0).ToString("F2");
        }

        private void UpdateHourlyPeaks(int[] counts)
        {
            int maxIdx = 0, minIdx = 0, maxVal = -1, minVal = int.MaxValue;
            bool any = false;
            for (int i = 0; i < 24; i++)
            {
                if (counts[i] > 0) any = true;
                if (counts[i] > maxVal) { maxVal = counts[i]; maxIdx = i; }
                if (counts[i] < minVal) { minVal = counts[i]; minIdx = i; }
            }
            if (!any)
            {
                PeakHourText = "--:--";
                QuietHourText = "--:--";
                return;
            }
            PeakHourText = $"{maxIdx:D2}:00 - {maxIdx + 1:D2}:00";
            QuietHourText = $"{minIdx:D2}:00 - {minIdx + 1:D2}:00";
        }

        /// <summary>
        /// 构建日活跃热度图，每列 7 天，按当前界面文化的一周首日对齐。
        /// 播放天数 ≥ 最大值 25% 分四档强度；月份变化处生成顶部标签。
        /// 传入本地日期范围（含起止日）。
        /// </summary>
        private void ApplyHeatmap(Dictionary<DateTime, int> dailyCounts, DateTime startLocal, DateTime endLocal)
        {
            if (dailyCounts.Count == 0)
            {
                if (IsHeatmapEmpty) return;
                _appliedHeatmapFormat = default;
                HeatmapData = [];
                if (MonthLabels.Count > 0) MonthLabels = [];
                return;
            }

            var labelFormat = CultureInfo.CurrentUICulture.DateTimeFormat;
            var dateFormat = CultureInfo.CurrentCulture.DateTimeFormat;
            var startDate = startLocal.Date;
            var endDate = endLocal.Date;
            int firstDayOfWeek = (int)labelFormat.FirstDayOfWeek;
            int leadingEmptyCells = ((int)startDate.DayOfWeek - firstDayOfWeek + 7) % 7;

            var maxCount = 0;
            foreach (var value in dailyCounts.Values)
            {
                if (value > maxCount) maxCount = value;
            }

            if (ReferenceEquals(_appliedHeatmapFormat.LabelFormat, labelFormat) &&
                ReferenceEquals(_appliedHeatmapFormat.DateFormat, dateFormat) &&
                _appliedHeatmapFormat.MaxPlayCount == maxCount &&
                HeatmapDatesAndCountsMatch(dailyCounts, startDate, endDate, leadingEmptyCells))
            {
                return;
            }

            int days = (endDate - startDate).Days + 1;
            var nodes = new List<HeatmapNode>(days + leadingEmptyCells);
            var monthLabels = new List<MonthLabel>();

            for (var i = 0; i < leadingEmptyCells; i++) nodes.Add(new HeatmapNode { IsEmpty = true });

            var currentMonth = startDate.Month;
            var currentYear = startDate.Year;

            if (DateTime.DaysInMonth(startDate.Year, startDate.Month) - startDate.Day >= 15)
            {
                monthLabels.Add(new MonthLabel
                {
                    Name = startDate.ToString("MMM", labelFormat),
                    Offset = 0
                });
            }

            for (var i = 0; i < days; i++)
            {
                var currentDate = startDate.AddDays(i);

                if (currentDate.Month != currentMonth)
                {
                    currentMonth = currentDate.Month;

                    var colIndex = nodes.Count / 7;
                    double offset = colIndex * 18 + 2;

                    string labelName;
                    if (currentDate.Year != currentYear)
                    {
                        currentYear = currentDate.Year;
                        labelName = currentDate.ToString("y", labelFormat);
                    }
                    else
                    {
                        labelName = currentDate.ToString("MMM", labelFormat);
                    }

                    monthLabels.Add(new MonthLabel
                    {
                        Name = labelName,
                        Offset = offset
                    });
                }

                dailyCounts.TryGetValue(currentDate, out var count);
                var level = 0;
                if (count > 0)
                {
                    if (maxCount <= 4)
                    {
                        level = count;
                    }
                    else
                    {
                        var ratio = (double)count / maxCount;
                        if (ratio <= 0.25) level = 1;
                        else if (ratio <= 0.5) level = 2;
                        else if (ratio <= 0.75) level = 3;
                        else level = 4;
                    }
                }

                nodes.Add(new HeatmapNode
                {
                    Date = currentDate,
                    PlayCount = count,
                    Level = level,
                    IsEmpty = false,
                    TooltipDate = currentDate.ToString("d", dateFormat)
                });
            }

            MonthLabels = new ObservableCollection<MonthLabel>(monthLabels);
            HeatmapData = new ObservableCollection<HeatmapNode>(nodes);
            // 只读的日期格式可按实例复用，可变格式始终重新生成文本。
            _appliedHeatmapFormat = (labelFormat.IsReadOnly ? labelFormat : null, dateFormat.IsReadOnly ? dateFormat : null, maxCount);
        }

        private bool HeatmapDatesAndCountsMatch(Dictionary<DateTime, int> dailyCounts, DateTime startDate, DateTime endDate, int leadingEmptyCells)
        {
            if (HeatmapData is not { } nodes || nodes.Count <= leadingEmptyCells ||
                nodes[leadingEmptyCells].Date != startDate || nodes[^1].Date != endDate)
            {
                return false;
            }

            // 节点保留了实际发布的逐日计数，无需保存查询返回的可变字典。
            for (int i = leadingEmptyCells; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node.PlayCount != dailyCounts.GetValueOrDefault(node.Date)) return false;
            }
            return true;
        }

        /// <summary>由小时计数生成 24 根柱状图数据（高度按峰值归一化）。</summary>
        private void UpdateHourlySeries(int[] counts)
        {
            var maxHourCount = 0;
            for (int i = 0; i < counts.Length; i++)
            {
                if (counts[i] > maxHourCount) maxHourCount = counts[i];
            }

            var items = new List<HourlyActivityItem>(24);
            for (int i = 0; i < 24; i++)
            {
                items.Add(new HourlyActivityItem
                {
                    TimeLabel = $"{i:D2}:00",
                    Count = counts[i],
                    HeightPercentage = maxHourCount == 0 ? 0 : (double)counts[i] / maxHourCount,
                    TooltipText = counts[i].ToString()
                });
            }

            HourlySeriesValues = new ObservableCollection<HourlyActivityItem>(items);
        }
    }
}
