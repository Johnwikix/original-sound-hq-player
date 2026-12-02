using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Model.Recommendations;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Recommendations;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

/// <summary>展示规范 Music 引用和推荐理由，所有操作转发到首页命令。</summary>
public sealed record HomeSong(Music Music, string Reason, IReadOnlyList<Music> Queue,
    IAsyncRelayCommand<HomeSong> PlayCommand);

/// <summary>保存精选轮播的主题和固定播放快照。</summary>
public sealed record HomeTheme(string Title, string Description, Music Artwork, IReadOnlyList<Music> Queue,
    IAsyncRelayCommand<HomeTheme> PlayCommand);

/// <summary>保存打开歌单菜单时的曲目和歌单标识，避免面板换项影响在途操作。</summary>
public sealed record HomePlaylistTarget(int PlaylistId, int MusicId);

/// <summary>拥有首页快照、命令和显式生命周期；后台计算不持有视图或可变曲库。</summary>
public sealed class HomeViewModel : ObservableObject
{
    private readonly AppViewModel _app;
    private readonly MusicDatabaseService _database;
    private readonly PlaybackStatsService _statistics;
    private readonly HomeRecommendationService _recommendations;
    private readonly IAudioRecommendationSource _analysis;
    private readonly ICommunityRecommendationSource _community;
    private readonly PlaybackCoordinator _playback;
    private readonly IAsyncRelayCommand<MusicDetailsRequest> _playDetailsCommand;
    private WeakReference<BulkObservableCollection<Music>>? _homePlaybackQueue;
    private readonly AddFolderViewModel _folders;
    private readonly WebDavLibraryService _remote;
    private readonly ILogger<HomeViewModel> _logger;
    private readonly IMusicDetailsEditorFactory _editors;
    private readonly EditorSessions _editorSessions;
    private Task _editorTasks = Task.CompletedTask;
    private DispatcherQueue? _dispatcher;
    private CancellationTokenSource? _operation;
    private Task _refreshTask = Task.CompletedTask;
    private Task _playlistTask = Task.CompletedTask;
    private bool _started, _active, _stopped, _running, _deferredRefresh, _dirty = true;
    private long _revision, _snapshotVersion = -1;
    private long _historyRevision, _requestedHistoryRevision, _cachedHistoryRevision = -1;
    private int _batch;
    private int? _publishedBatch;
    private bool _recommendationStateLoaded, _canPersistRecommendations, _recommendationSaveFailed;
    private readonly SettingsSaveQueue _recommendationSaves;
    private HomeRecommendationState? _pendingRecommendationState;
    private HomeRecommendation[] _recentRecommendations = [];
    private DateTime _historyDay, _publishedDay, _requestedAtUtc;
    private RecommendationTrack[] _snapshot = [];
    private List<HomeListening> _history = [];
    private INotifyCollectionChanged? _favoriteSource;

    /// <summary>获取主题快照；列表整体替换，不修改已经播放的队列。</summary>
    public List<HomeTheme> Themes { get; private set => SetProperty(ref field, value); } = [];
    /// <summary>获取独立轮播曲目，与侧卡和主栏共用播放队列。</summary>
    public List<HomeSong> FeaturedSongs { get; private set => SetProperty(ref field, value); } = [];
    /// <summary>获取独立侧卡集合，与轮播和主栏共用播放队列。</summary>
    public List<HomeSong> CardSongs { get; private set => SetProperty(ref field, value); } = [];
    /// <summary>获取通用推荐栏目。</summary>
    public List<HomeSong> Songs { get; private set => SetProperty(ref field, value); } = [];
    /// <summary>获取近期有效收听的回顾栏目。</summary>
    public List<HomeSong> Familiar { get; private set => SetProperty(ref field, value); } = [];
    /// <summary>获取有真实流派标签的探索栏目。</summary>
    public List<HomeSong> Discovery { get; private set => SetProperty(ref field, value); } = [];
    public List<HomeSong> Soundalikes { get; private set => SetProperty(ref field, value); } = [];
    public List<HomeSong> Rediscover { get; private set => SetProperty(ref field, value); } = [];

    private bool IsDisplayed(HomeSong song) => Songs.Contains(song) || Familiar.Contains(song) || Discovery.Contains(song)
        || FeaturedSongs.Contains(song) || CardSongs.Contains(song) || Soundalikes.Contains(song) || Rediscover.Contains(song);

    /// <summary>获取覆盖层正在展示的规范曲目；刷新或离页时清空。</summary>
    public HomeSong? PreviewSong { get; private set => SetProperty(ref field, value); }
    /// <summary>显示当前栏目中的曲目，拒绝已经被刷新替换的卡片。</summary>
    public void ShowPreview(HomeSong song)
    {
        if (_active && !_stopped && !HasDetails && IsDisplayed(song)) PreviewSong = song;
    }
    /// <summary>关闭详情，释放视图对封面的消费。</summary>
    public void DismissPreview() => PreviewSong = null;
    /// <summary>获取页内属性面板的曲目；反向动画完成后才释放。</summary>
    public HomeSong? DetailSong
    {
        get;
        private set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(HasDetails)); }
    }
    /// <summary>获取属性面板拥有的标签与歌词编辑会话。</summary>
    public MusicDetailsViewModel? DetailPresentation
    {
        get;
        private set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(DetailEditor)); }
    }
    public MusicDetailsEditorViewModel? DetailEditor => DetailPresentation?.Editor;
    /// <summary>获取属性控件是否仍持有曲目，包含返回过渡期间。</summary>
    public bool HasDetails => DetailSong is not null;
    /// <summary>获取当前是否处于歌曲属性界面。</summary>
    public bool IsInDetailMode { get; private set => SetProperty(ref field, value); }
    /// <summary>打开当前推荐中的规范曲目，不改变播放状态或栏目快照。</summary>
    public bool OpenDetails(HomeSong song, bool preservePreview = false)
    {
        if (!_active || _stopped || !_app.CanPublishState || HasDetails || !IsDisplayed(song)) return false;
        MusicDetailsViewModel? presentation = null;
        try
        {
            var editor = _editors.Create(song.Music);
            presentation = new MusicDetailsViewModel(editor, _app, _database, _editorSessions, _logger,
                _playDetailsCommand, new MusicDetailsRequest(song.Music, null), _editors.CreateSpectrogram(song.Music), song.Reason,
                factory: _editors, dialogs: new MusicVersionDialogs());
            presentation.Start();
        }
        catch (Exception ex)
        {
            if (presentation is not null) RetireEditor(presentation);
            _logger.LogError(ex, "打开首页歌曲编辑器失败");
            ErrorMessage = ToolUtils.GetString("Error") + " " + ex.Message;
            return false;
        }
        DetailPresentation = presentation;
        DetailSong = song;
        IsInDetailMode = true;
        if (!preservePreview) DismissPreview();
        _app.IsBackBtnEnable = true;
        return true;
    }
    /// <summary>切回首页布局，在反向动画期间保留曲目与封面。</summary>
    public void BeginCloseDetails()
    {
        if (!IsInDetailMode) return;
        DetailPresentation?.BeginClose();
        IsInDetailMode = false;
        _app.IsBackBtnEnable = false;
    }
    /// <summary>在反向动画完成或无法启动时释放属性视图。</summary>
    public void CompleteCloseDetails()
    {
        if (IsInDetailMode) return;
        DetailSong = null;
        var presentation = DetailPresentation;
        DetailPresentation = null;
        if (presentation is not null) RetireEditor(presentation);
    }
    private void RetireEditor(MusicDetailsViewModel editor)
        => _editorTasks = Task.WhenAll(_editorTasks, StopEditorAsync(editor));
    private async Task StopEditorAsync(MusicDetailsViewModel editor)
    {
        try { await editor.StopAsync(); }
        catch (Exception ex) { _logger.LogError(ex, "结束首页歌曲编辑会话失败"); }
    }
    private void ClearDetails()
    {
        BeginCloseDetails();
        CompleteCloseDetails();
    }
    /// <summary>获取首页主栏目标题。</summary>
    public string SongsTitle { get; private set => SetProperty(ref field, value); } = ToolUtils.GetString("HomeExplore");
    /// <summary>获取加载状态。</summary>
    public bool IsLoading { get; private set => SetProperty(ref field, value); } = true;
    /// <summary>获取确认加载后的空库状态。</summary>
    public bool IsEmpty { get; private set => SetProperty(ref field, value); }
    /// <summary>获取有库但没有可推荐候选的状态。</summary>
    public bool IsUnavailable { get; private set => SetProperty(ref field, value); }
    /// <summary>区分来源离线与排除已收藏/歌单歌曲后没有新候选。</summary>
    public string UnavailableMessage { get; private set => SetProperty(ref field, value); } = ToolUtils.GetString("HomeUnavailable");
    /// <summary>获取是否显示已有推荐内容。</summary>
    public bool HasContent => Songs.Count > 0 || Familiar.Count > 0 || Discovery.Count > 0 || Soundalikes.Count > 0 || Rediscover.Count > 0;
    /// <summary>获取当前是否有足够独立候选展示精选。</summary>
    public bool HasFeatured => Themes.Count > 0;
    /// <summary>获取错误说明；已有内容在刷新失败时保留。</summary>
    public string ErrorMessage { get; private set => SetProperty(ref field, value); } = "";
    /// <summary>获取换一批与重试命令。</summary>
    public IRelayCommand RefreshCommand { get; }
    /// <summary>获取显式建立栏目播放队列的命令。</summary>
    public IAsyncRelayCommand<HomeSong> PlaySongCommand { get; }
    /// <summary>获取播放精选主题的命令。</summary>
    public IAsyncRelayCommand<HomeTheme> PlayThemeCommand { get; }
    /// <summary>获取歌单菜单项，打开菜单时根据当前规范曲目与歌单重新准备。</summary>
    public List<MenuModel> PlaylistMenuItems { get; } = [];
    /// <summary>获取歌单菜单的准备命令。</summary>
    public IRelayCommand PreparePlaylistMenuCommand { get; }
    /// <summary>获取写入指定歌单的命令，参数保存打开菜单时的曲目标识。</summary>
    public IAsyncRelayCommand<HomePlaylistTarget> AddToPlaylistCommand { get; }
    /// <summary>获取复用现有导入流程的命令。</summary>
    public IAsyncRelayCommand AddFolderCommand => _folders.AddFolderCommand;
    /// <summary>获取扫描状态，供空库反馈使用。</summary>
    public bool IsScanning => _folders.IsScanning;

    /// <summary>初始化依赖，不订阅事件或启动工作。</summary>
    public HomeViewModel(AppViewModel app, MusicDatabaseService database, PlaybackStatsService statistics,
        HomeRecommendationService recommendations, PlaybackCoordinator playback, AddFolderViewModel folders,
        WebDavLibraryService remote, ILogger<HomeViewModel> logger, IMusicDetailsEditorFactory editors, EditorSessions editorSessions,
        IAudioRecommendationSource analysis, ICommunityRecommendationSource community)
    {
        _analysis = analysis;
        _community = community;
        _app = app;
        _database = database;
        _statistics = statistics;
        _recommendations = recommendations;
        _playback = playback;
        _folders = folders;
        _remote = remote;
        _logger = logger;
        _editors = editors;
        _editorSessions = editorSessions;
        _recommendationSaves = new SettingsSaveQueue(SaveRecommendationStateAsync);
        RefreshCommand = new RelayCommand(() => { _batch = unchecked(_batch + 1); RequestRefresh(invalidateSnapshot: true); }, () => !_stopped);
        PlaySongCommand = new AsyncRelayCommand<HomeSong>(song => PlayAsync(song?.Music, song?.Queue),
            song => song is not null && CanPlay, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        PlayThemeCommand = new AsyncRelayCommand<HomeTheme>(theme => PlayAsync(theme?.Artwork, theme?.Queue),
            theme => theme is not null && CanPlay, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        _playDetailsCommand = new AsyncRelayCommand<MusicDetailsRequest>(
            request => PlayAsync(request?.Music, DetailSong?.Queue, request?.ExactVersion == true),
            request => request is not null && CanPlay, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        PreparePlaylistMenuCommand = new RelayCommand(PreparePlaylistMenu);
        AddToPlaylistCommand = new AsyncRelayCommand<HomePlaylistTarget>(QueuePlaylistAdd, CanAddToPlaylist,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
    }

    private bool CanPlay => _active && !_stopped && _app.CanStartPlayback;

    /// <summary>开始接收失效信号；重复调用不会重复订阅。</summary>
    public void Start(DispatcherQueue dispatcher)
    {
        if (_started || _stopped) return;
        _started = true;
        _dispatcher = dispatcher;
        _app.SongsSourceChanged += LibraryChanged;
        _app.PropertyChanged += AppChanged;
        _app.State.Preferences.PropertyChanged += PreferencesChanged;
        ObserveFavorites();
        _app.State.Lifecycle.Changed += LifecycleChanged;
        _statistics.StatsUpdated += HistoryChanged;
        _analysis.ResultsChanged += EnrichmentChanged;
        _community.Changed += EnrichmentChanged;
        _database.RecommendationPreferencesChanged += InvalidateForNextVisit;
        _folders.PropertyChanged += FoldersChanged;
        _remote.SourceAvailabilityChanged += SourceChanged;
    }

    /// <summary>激活页面，在数据已过期或跨日时刷新。</summary>
    public void Activate(DispatcherQueue dispatcher)
    {
        Start(dispatcher);
        if (_stopped) return;
        DateTime now = DateTime.UtcNow;
        if (!_active && _publishedBatch == _batch && _recentRecommendations.Length > 0
            && (now.Date != _publishedDay || now.Ticks - _recentRecommendations[0].ExposedAtUtcTicks >= 30 * TimeSpan.TicksPerMinute))
        {
            _batch = unchecked(_batch + 1);
            _dirty = true;
        }
        _active = true;
        NotifyCommands();
        if (_deferredRefresh || (_app.SongsSource.Count > 0 && _cachedHistoryRevision != _historyRevision)) _dirty = true;
        if (_publishedDay != now.Date || _snapshotVersion != _app.State.Library.Version) _dirty = true;
        if (_dirty) RequestRefresh();
    }

    /// <summary>停止页面消费并取消本次计算；下次激活可以恢复。</summary>
    public void Deactivate()
    {
        DismissPreview();
        ClearDetails();
        _active = false;
        _revision++;
        _operation?.Cancel();
        NotifyCommands();
    }

    /// <summary>退出时解除订阅并等待真实在途查询和计算完成。</summary>
    public async Task StopAsync()
    {
        if (_stopped)
        {
            await Task.WhenAll(_refreshTask, _playlistTask, _editorTasks);
            await FlushRecommendationStateAsync();
            return;
        }
        _stopped = true;
        Deactivate();
        if (_started)
        {
            _app.SongsSourceChanged -= LibraryChanged;
            _app.PropertyChanged -= AppChanged;
            _app.State.Preferences.PropertyChanged -= PreferencesChanged;
            if (_favoriteSource is not null) _favoriteSource.CollectionChanged -= FavoritesChanged;
            _favoriteSource = null;
            _app.State.Lifecycle.Changed -= LifecycleChanged;
            _statistics.StatsUpdated -= HistoryChanged;
            _analysis.ResultsChanged -= EnrichmentChanged;
            _community.Changed -= EnrichmentChanged;
            _database.RecommendationPreferencesChanged -= InvalidateForNextVisit;
            _folders.PropertyChanged -= FoldersChanged;
            _remote.SourceAvailabilityChanged -= SourceChanged;
        }
        await Task.WhenAll(_refreshTask, _playlistTask, _editorTasks);
        await FlushRecommendationStateAsync();
        _pendingRecommendationState = null;
        _recommendationSaveFailed = false;
        _snapshot = [];
        _recentRecommendations = [];
        _history.Clear();
        PlaylistMenuItems.Clear();
    }

    private void PreparePlaylistMenu()
    {
        PlaylistMenuItems.Clear();
        if (!_active || _stopped || (DetailSong ?? PreviewSong) is not { Music: var music }) return;
        foreach (var playlist in _app.AllPlayList)
            PlaylistMenuItems.Add(new MenuModel { Title = playlist.Name, PlaylistOrigin = playlist.CreationOrigin,
                Tag = new HomePlaylistTarget(playlist.Id, music.Id), Command = AddToPlaylistCommand });
        if (PlaylistMenuItems.Count == 0)
            PlaylistMenuItems.Add(new MenuModel { Title = ToolUtils.GetString("HomeNoPlaylists"), IsEnabled = false });
    }
    private bool PlaylistExists(int playlistId)
    {
        foreach (var playlist in _app.AllPlayList) if (playlist.Id == playlistId) return true;
        return false;
    }
    private bool CanAddToPlaylist(HomePlaylistTarget? target) => _active && !_stopped && _app.CanPublishState
        && target is not null && _app.FindById(target.MusicId) is not null && PlaylistExists(target.PlaylistId);
    private Task QueuePlaylistAdd(HomePlaylistTarget? target)
    {
        if (!CanAddToPlaylist(target)) return Task.CompletedTask;
        // 菜单参数为不可变标识；串行写入保留每次点击，避免重复查询/插入并发竞争。
        _playlistTask = AddToPlaylistAfterAsync(_playlistTask, target!);
        return _playlistTask;
    }
    private async Task AddToPlaylistAfterAsync(Task previous, HomePlaylistTarget target)
    {
        await previous;
        if (_app.FindById(target.MusicId) is null || !PlaylistExists(target.PlaylistId)) return;
        try
        {
            await _database.AddMusicToPlayList(target.PlaylistId, target.MusicId);
            if (_active && !_stopped && ErrorMessage == ToolUtils.GetString("HomePlaylistAddFailed")) ErrorMessage = "";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "添加首页歌曲 {MusicId} 到歌单 {PlaylistId} 失败", target.MusicId, target.PlaylistId);
            if (_active && !_stopped) ErrorMessage = ToolUtils.GetString("HomePlaylistAddFailed");
        }
    }

    /// <summary>复用文件夹导入与扫描互斥规则。</summary>
    public Task DropFoldersAsync(IReadOnlyList<Windows.Storage.IStorageItem> folders) => _folders.DropFoldersAsync(folders);

    private void LibraryChanged()
    {
        ValidateDetails();
        RequestRefresh(invalidateSnapshot: true);
    }
    private void ValidateDetails()
    {
        if (DetailSong is { Music: var music } &&
            (!ReferenceEquals(_app.FindById(music.Id), music) || !CanPlaySong(music))) ClearDetails();
    }
    private void FavoritesChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateForNextVisit();
    private void InvalidateForNextVisit()
    {
        if (_stopped) return;
        _deferredRefresh = true;
        // 播放、收藏与会话结算只更新下一次推荐输入，不移动用户正在操作的卡片。
        // 独立于在途刷新的版本，避免结算通知使当前查询失效后立即再洗一遍。
    }
    private void ObserveFavorites()
    {
        if (_favoriteSource is not null) _favoriteSource.CollectionChanged -= FavoritesChanged;
        _favoriteSource = _app.FavoriteSongs;
        _favoriteSource.CollectionChanged += FavoritesChanged;
    }
    private void PreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "ArtistSplitSymbols") RequestRefresh(invalidateSnapshot: true);
    }
    private void SourceChanged(int source, bool offline) => PostInvalidate();
    private void HistoryChanged() => PostInvalidate(history: true);
    private void EnrichmentChanged() => PostInvalidate(history: true);
    private void PostInvalidate(bool history = false)
    {
        _dispatcher?.TryEnqueue(() =>
        {
            if (_stopped) return;
            if (history)
            {
                _historyRevision++;
                InvalidateForNextVisit();
            }
            else RequestRefresh(invalidateSnapshot: true);
        });
    }
    private void LifecycleChanged(object? sender, EventArgs e)
    {
        if (_app.State.Lifecycle.Phase == AppPhase.Stopping) Deactivate();
        else NotifyCommands();
    }
    private void AppChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppViewModel.IsPlaybackEngineReady) or nameof(AppViewModel.IsInitialized)) NotifyCommands();
        if (e.PropertyName == nameof(AppViewModel.FavoriteSongs)) { ObserveFavorites(); InvalidateForNextVisit(); }
        if (e.PropertyName == nameof(AppViewModel.CurrentPlayingMusic)) InvalidateForNextVisit();
    }
    private void FoldersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AddFolderViewModel.IsScanning)) OnPropertyChanged(nameof(IsScanning));
    }
    private void NotifyCommands()
    {
        PlaySongCommand.NotifyCanExecuteChanged();
        PlayThemeCommand.NotifyCanExecuteChanged();
        _playDetailsCommand.NotifyCanExecuteChanged();
        AddToPlaylistCommand.NotifyCanExecuteChanged();
        RefreshCommand.NotifyCanExecuteChanged();
    }
    private void RequestRefresh(bool invalidateSnapshot = false)
    {
        if (_stopped) return;
        _revision++;
        // 同一轮只采纳请求时已知的历史变化，合并请求时使用最新一轮的代际。
        _requestedHistoryRevision = _historyRevision;
        _requestedAtUtc = DateTime.UtcNow;
        _dirty = true;
        if (invalidateSnapshot || _deferredRefresh)
        {
            _snapshot = [];
            _snapshotVersion = -1;
        }
        _deferredRefresh = false;
        if (!_active || _running) return;
        _running = true;
        _refreshTask = RefreshLoopAsync();
    }

    private async Task RefreshLoopAsync()
    {
        await Task.Yield(); // 先登记任务，且在曲库通知推进版本之后读取快照。
        try
        {
            while (_active && !_stopped && _dirty)
            {
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(_app.State.Lifecycle.StoppingToken);
                _operation = operation;
                var token = operation.Token;
                try
                {
                    await Task.Delay(120, token); // 合并扫描批次、标签和来源通知，队列最多保留一个最新请求。
                    _dirty = false;
                    long revision = _revision;
                    long historyRevision = _requestedHistoryRevision;
                    long version = _app.State.Library.Version;
                    DateTime now = _requestedAtUtc;
                    if (_app.SongsSource.Count == 0)
                    {
                        IsEmpty = _app.LibraryEmptyVisibility == Visibility.Visible;
                        IsLoading = !IsEmpty;
                        IsUnavailable = false;
                        if (IsEmpty)
                        {
                            _snapshot = [];
                            _snapshotVersion = version;
                            _publishedDay = now.Date;
                            ErrorMessage = "";
                            _recentRecommendations = [];
                            Publish(new([], [], [], true), _batch);
                        }
                        continue;
                    }
                    IsEmpty = false;
                    IsLoading = !HasContent;
                    bool readHistory = _cachedHistoryRevision != historyRevision || _historyDay != now.Date;
                    await LoadRecommendationStateAsync(token);
                    var snapshot = _snapshot;
                    if (_snapshotVersion != version)
                    {
                        var playlistIds = await _database.GetRecommendationPlaylistIdsAsync(token);
                        var tracks = new List<RecommendationTrack>(_app.SongsSource.Count);
                        HashSet<int> includedSongs = [];
                        for (int i = 0; i < _app.SongsSource.Count; i++)
                        {
                            if (i % 512 == 511) await Task.Yield();
                            token.ThrowIfCancellationRequested();
                            if (revision != _revision || version != _app.State.Library.Version) break;
                            var m = _app.SongsSource[i];
                            if (m.IsCueContainer) continue;
                            bool playable = m.IsPlayable, inPlaylist = playlistIds.Contains(m.Id);
                            int plays = m.PlayCount;
                            if (m.SongId > 0 && _app.FindMultipleVersions(m.SongId) is { } versions)
                            {
                                if (!includedSongs.Add(m.SongId)) continue;
                                if (_app.FindDisplayVersion(m.SongId) is { IsCueContainer: false } display)
                                    m = display;
                                plays = 0;
                                playable = false;
                                for (int j = 0; j < versions.Count; j++)
                                {
                                    var versionFile = versions[j];
                                    if (versionFile.IsCueContainer) continue;
                                    plays += versionFile.PlayCount;
                                    playable |= versionFile.IsPlayable;
                                    inPlaylist |= playlistIds.Contains(versionFile.Id);
                                }
                            }
                            tracks.Add(new(m.Id, ArtistHelper.GetArtistNames(m.Author), m.Album, m.AlbumArtist,
                                m.Genre, m.Year, m.IsFavorite, playable, plays, m.Title, inPlaylist));
                        }
                        if (revision != _revision || version != _app.State.Library.Version) { _dirty = true; continue; }
                        snapshot = tracks.ToArray();
                        _snapshot = snapshot;
                        _snapshotVersion = version;
                    }
                    if (_publishedBatch == _batch && _recentRecommendations.Length > 0
                        && !HomeRecommendationState.IsRecentExposure(_recentRecommendations[0].ExposedAtUtcTicks, now))
                        _batch = unchecked(_batch + 1);
                    var historyRows = readHistory ? await _database.GetHomeListeningAsync(now, token) : _history;
                    var history = GroupListeningVersions(historyRows);
                    int batch = _batch;
                    // 仅已发布的其他批次计入曝光；同批次的后台重算保持一致的输入。
                    var recent = batch == _publishedBatch ? _recentRecommendations[1..] : _recentRecommendations;
                    var community = _community.Snapshot;
                    var result = await Task.Run(async () =>
                    {
                        var audio = await _analysis.GetScoresAsync(snapshot, history, token);
                        return _recommendations.Build(snapshot, history, now, batch, token, audio, community, recent);
                    }, token);
                    if (!_active || _stopped || token.IsCancellationRequested) continue;
                    if (revision != _revision || version != _app.State.Library.Version)
                    {
                        _dirty = true;
                        // 大批导入期间先展示仍在规范库中的首批结果；继续计算最新版本。
                        if (!HasContent)
                        {
                            Publish(result, batch);
                            IsLoading = false;
                        }
                        continue;
                    }
                    Publish(result, batch);
                    // 只有实际采用该轮推荐时才提交历史快照，保留失败、取消和已过时请求的待更新代际。
                    if (readHistory)
                    {
                        _history = historyRows;
                        _historyDay = now.Date;
                        _cachedHistoryRevision = historyRevision;
                    }
                    IsLoading = false;
                    IsUnavailable = !HasContent;
                    if (IsUnavailable)
                        UnavailableMessage = ToolUtils.GetString(snapshot.Any(track => track.IsAvailable) ? "HomeNoNewRecommendations" : "HomeUnavailable");
                    ErrorMessage = "";
                    _publishedDay = now.Date;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { _dirty = true; }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "首页推荐计算失败");
                    if (_active && !_stopped)
                    {
                        IsLoading = false;
                        ErrorMessage = ToolUtils.GetString("HomeError");
                    }
                }
                finally { _operation = null; }
            }
        }
        finally { _running = false; }
    }

    private IReadOnlyList<HomeListening> GroupListeningVersions(IReadOnlyList<HomeListening> source)
    {
        var grouped = new Dictionary<int, HomeListening>(source.Count);
        foreach (var row in source)
        {
            var file = _app.FindById(row.MusicId);
            int id = file?.SongId > 0 ? (_app.FindDisplayVersion(file.SongId)?.Id ?? row.MusicId) : row.MusicId;
            if (!grouped.TryGetValue(id, out var combined)) grouped.Add(id, combined = new HomeListening { MusicId = id });
            combined.Count += row.Count;
            combined.Weight += row.Weight;
            combined.LastPlayedTicks = Math.Max(combined.LastPlayedTicks, row.LastPlayedTicks);
        }
        return new List<HomeListening>(grouped.Values);
    }

    private async Task LoadRecommendationStateAsync(CancellationToken token)
    {
        if (_recommendationStateLoaded) return;
        try
        {
            DateTime now = DateTime.UtcNow;
            var state = await _database.GetHomeRecommendationStateAsync(now, token);
            token.ThrowIfCancellationRequested();
            // 保留读取期间用户已经点击的换批次数。
            _batch = unchecked(_batch + state.NextBatch);
            _recentRecommendations = state.Restore(now);
            _canPersistRecommendations = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _batch = unchecked(_batch + Random.Shared.Next(int.MaxValue));
            _logger.LogWarning(ex, "读取推荐状态失败，本次使用内存状态并保留已有持久化记录");
        }
        _recommendationStateLoaded = true;
    }

    private void QueueRecommendationState(HomeRecommendationState state)
    {
        if (!_canPersistRecommendations) return;
        _pendingRecommendationState = state;
        // 回调观察所有写入异常；合并期间只持有最新的有界快照。
        _ = _recommendationSaves.RequestAsync();
    }

    private async Task SaveRecommendationStateAsync()
    {
        var snapshot = _pendingRecommendationState;
        if (snapshot is null) return;
        try
        {
            await _database.SaveHomeRecommendationStateAsync(snapshot);
            _recommendationSaveFailed = false;
        }
        catch (Exception ex)
        {
            _recommendationSaveFailed = true;
            _logger.LogWarning(ex, "保存推荐状态失败，下次发布或退出时重试");
        }
    }

    private async Task FlushRecommendationStateAsync()
    {
        await _recommendationSaves.FlushAsync();
        if (_recommendationSaveFailed) await _recommendationSaves.RequestAsync();
    }

    private HomeRecommendation CaptureDisplayedExposure(long ticks)
    {
        return new(Ids(Songs), Ids(Familiar), Ids(Discovery), false, Ids(FeaturedSongs), Ids(CardSongs),
            Ids(Soundalikes), Ids(Rediscover))
            { ExposedAtUtcTicks = ticks };

        static RecommendedSong[] Ids(List<HomeSong> songs)
        {
            var result = new RecommendedSong[songs.Count];
            for (int i = 0; i < result.Length; i++) result[i] = new(songs[i].Music.Id, RecommendationReason.Explore);
            return result;
        }
    }

    private void Publish(HomeRecommendation result, int batch)
    {
        DismissPreview();
        ValidateDetails();
        var primary = (result.Featured ?? []).Concat(result.Cards ?? []).Concat(result.Songs);
        var primaryQueue = ResolveQueue(primary, Songs.FirstOrDefault()?.Queue ?? FeaturedSongs.FirstOrDefault()?.Queue);
        Songs = Resolve(result.Songs, Songs, primaryQueue);
        Familiar = Resolve(result.Familiar, Familiar);
        Discovery = Resolve(result.Discovery, Discovery);
        Soundalikes = Resolve(result.Soundalikes ?? [], Soundalikes);
        Rediscover = Resolve(result.Rediscover ?? [], Rediscover);
        SongsTitle = ToolUtils.GetString(result.IsColdStart ? "HomeExplore" : "HomeForYou");
        var themes = new List<HomeTheme>(5);
        FeaturedSongs = Resolve(result.Featured ?? [], FeaturedSongs, primaryQueue);
        CardSongs = Resolve(result.Cards ?? [], CardSongs, primaryQueue);
        var featured = FeaturedSongs;
        foreach (var song in featured)
            themes.Add(new(SongsTitle, ToolUtils.GetString("HomeFeaturedDescription"), song.Music, song.Queue, PlayThemeCommand));
        bool sameThemes = themes.Count == Themes.Count;
        for (int i = 0; sameThemes && i < themes.Count; i++) sameThemes = themes[i] == Themes[i];
        if (!sameThemes) Themes = themes;
        if (HasContent || HasFeatured)
        {
            DateTime now = DateTime.UtcNow;
            // 同批次重算不续期，实际显示的ID才进入曝光历史。
            long ticks = batch == _publishedBatch && _recentRecommendations.Length > 0
                ? _recentRecommendations[0].ExposedAtUtcTicks : now.Ticks;
            int retained = Math.Min(HomeRecommendationService.RecentBatchLimit + 1,
                _recentRecommendations.Length + (batch == _publishedBatch ? 0 : 1));
            var recent = new HomeRecommendation[Math.Max(1, retained)];
            recent[0] = CaptureDisplayedExposure(ticks);
            int start = batch == _publishedBatch ? 1 : 0;
            for (int i = 1; i < recent.Length; i++) recent[i] = _recentRecommendations[start + i - 1];
            _recentRecommendations = recent;
            _publishedBatch = batch;
            QueueRecommendationState(HomeRecommendationState.Capture(batch, recent, now));
        }
        else if (_app.SongsSource.Count == 0)
        {
            _recentRecommendations = [];
            _publishedBatch = null;
            QueueRecommendationState(new() { NextBatch = _batch });
        }
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(HasFeatured));
    }
    private bool CanPlaySong(Music music)
    {
        if (music.IsPlayable) return true;
        if (music.SongId > 0 && _app.FindMultipleVersions(music.SongId) is { } versions)
            foreach (var version in versions)
                if (version.IsPlayable) return true;
        return false;
    }

    private IReadOnlyList<Music> ResolveQueue(IEnumerable<RecommendedSong> songs, IReadOnlyList<Music>? previous)
    {
        var queue = new List<Music>();
        foreach (var song in songs)
            if (_app.FindById(song.MusicId) is { } music && CanPlaySong(music)) queue.Add(music);
        // 复用同一份快照，使无变化的重算保留卡片和轮播位置。
        return previous is not null && queue.SequenceEqual(previous, ReferenceEqualityComparer.Instance) ? previous : queue;
    }

    private List<HomeSong> Resolve(IReadOnlyList<RecommendedSong> songs, List<HomeSong> current, IReadOnlyList<Music>? queue = null)
    {
        queue ??= ResolveQueue(songs, current.FirstOrDefault()?.Queue);
        var result = new List<HomeSong>(songs.Count);
        foreach (var song in songs)
        {
            var music = _app.FindById(song.MusicId);
            if (music is null || !CanPlaySong(music)) continue;
            string key = song.Reason switch
            {
                RecommendationReason.Audio => "HomeReasonAudio",
                RecommendationReason.Community => "HomeReasonCommunity",
                RecommendationReason.Artist => "HomeReasonArtist",
                RecommendationReason.Genre => "HomeReasonGenre",
                RecommendationReason.Favorite => "HomeReasonFavorite",
                RecommendationReason.Rediscover => "HomeReasonRediscover",
                RecommendationReason.Familiar => "HomeReasonFamiliar",
                _ => "HomeReasonExplore"
            };
            string reason = ToolUtils.GetString(key);
            if (song.Detail.Length > 0) reason = string.Format(reason, song.Detail);
            result.Add(new(music, reason, queue, PlaySongCommand));
        }
        if (result.Count == current.Count && (current.Count == 0 || ReferenceEquals(queue, current[0].Queue)))
        {
            bool same = true;
            for (int i = 0; i < result.Count; i++)
                if (!ReferenceEquals(result[i].Music, current[i].Music) || result[i].Reason != current[i].Reason) { same = false; break; }
            if (same) return current;
        }
        return result;
    }
    private async Task PlayAsync(Music? selected, IReadOnlyList<Music>? songs, bool exactVersion = false)
    {
        if (!CanPlay || selected is null || songs is null) return;
        selected = _app.FindById(selected.Id);
        if (selected is null) { RequestRefresh(invalidateSnapshot: true); return; }
        var queue = new List<Music>(songs.Count);
        bool containsSelected = false;
        foreach (var song in songs)
        {
            if (_app.FindById(song.Id) is not { } music) continue;
            bool isSelected = music.Id == selected.Id || selected.SongId > 0 && selected.SongId == music.SongId;
            // 显式选曲交给播放协调器重新探活，保留远程来源恢复后的重试入口。
            if (!isSelected && !CanPlaySong(music)) continue;
            queue.Add(music);
            containsSelected |= isSelected;
        }
        if (!containsSelected || !CanPlay) return;
        // 在同一次推荐队列中点另一首时保留队列条目标识和已有的随机顺序。
        // 其他页面建立的同曲列表可能带有歌单或指定版本信息，不能冒充首页队列。
        var active = _app.SequentialPlayingList;
        if (_homePlaybackQueue is null || !_homePlaybackQueue.TryGetTarget(out var installed)
            || !ReferenceEquals(active, installed) || !queue.SequenceEqual(active, ReferenceEqualityComparer.Instance))
        {
            var replacement = new BulkObservableCollection<Music>(queue);
            _app.SequentialPlayingList = replacement;
            _homePlaybackQueue = new(replacement);
        }
        try { await _playback.PlayAsync(selected, exactVersion: exactVersion); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "播放首页推荐失败");
            if (_active && !_stopped) ErrorMessage = ToolUtils.GetString("HomePlaybackError");
        }
    }
}
