using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public sealed record MusicSourceChoice(int Id, string Name);

/// <summary>来源管理与缓存设置的 UI 状态；服务负责后台工作和停止。</summary>
public partial class WebDavSourcesViewModel : ObservableObject
{
    private readonly MusicDatabaseService _database;
    private readonly WebDavLibraryService _library;
    private readonly RemotePlaybackService _playback;
    private readonly RemoteAudioCache _cache;
    private readonly AppViewModel _app;
    private readonly LibraryQueries _queries;
    private bool _loaded, _loading, _stopped;
    private Task _save = Task.CompletedTask;
    private readonly HashSet<Task> _sourceSaves = [];
    private Task _sizeRefresh = Task.CompletedTask;
    private int _sizeRefreshVersion;
    private readonly System.Threading.SemaphoreSlim _loadGate = new(1, 1);
    public ObservableCollection<WebDavSourceItem> Sources { get; } = [];
    public ObservableCollection<MusicSourceChoice> Choices { get; } = [];
    public string Status { get; private set => SetProperty(ref field, value); } = "";
    public bool IsSavingSource => _sourceSaves.Count != 0;
    public string SourceSaveError { get; private set => SetProperty(ref field, value); } = "";
    public bool CacheEnabled { get; set { if (SetProperty(ref field, value) && !_loading) SaveCache(); } }
    public bool DiskLimitEnabled { get; set { if (SetProperty(ref field, value) && !_loading) SaveCache(); } }
    public double CacheLimitGiB
    {
        get;
        set
        {
            double normalized = double.IsFinite(value) ? Math.Clamp(Math.Truncate(value), 1, 1024) : field;
            if (SetProperty(ref field, normalized) && !_loading) SaveCache();
            if (normalized != value) OnPropertyChanged();
        }
    } = 10;
    public string CacheSize { get; private set => SetProperty(ref field, value); } = "";
    public MusicSourceChoice? SelectedSource
    {
        get;
        set
        {
            if (!SetProperty(ref field, value) || value is null) return;
            _app.State.Browse.SourceFilterId = value.Id;
            _queries.SetSourceFilter(value.Id);
            _app.RefreshDataSource();
        }
    }
    public WebDavSourcesViewModel(MusicDatabaseService database, WebDavLibraryService library, RemotePlaybackService playback,
        RemoteAudioCache cache, AppViewModel app, LibraryQueries queries)
    {
        _database = database; _library = library; _playback = playback; _cache = cache; _app = app; _queries = queries;
        Choices.Add(new(-1, ToolUtils.GetString("WebDavAllSources")));
        Choices.Add(new(0, ToolUtils.GetString("WebDavLocalSources")));
        Choices.Add(new(-2, ToolUtils.GetString("MusicSourcesRemote")));
        SelectedSource = Choices[0];
        library.StatusChanged += OnStatus;
        library.SourceAvailabilityChanged += OnSourceAvailabilityChanged;
        library.SourcesChanged += OnSourcesChanged;
    }
    public async Task LoadAsync(bool refreshCacheSize = true)
    {
        if (_stopped) return;
        await _loadGate.WaitAsync();
        try
        {
            if (_stopped) return;
            var sources = await _database.GetRemoteSourcesAsync();
            if (_stopped) return;
            var trackCounts = await _database.GetWebDavSourceTrackCountsAsync();
            if (_stopped) return;
            foreach (var music in _app.SongsSource)
                if (music.IsRemote) music.IsRemoteOffline = _library.IsSourceOffline(music.SourceId);
            Sources.Clear();
            int selected = SelectedSource?.Id ?? -1;
            while (Choices.Count > 3) Choices.RemoveAt(Choices.Count - 1);
            foreach (var source in sources)
            {
                var item = new WebDavSourceItem(source, this);
                item.Update(_library.GetStatus(source.Id));
                item.UpdateAvailability(_library.IsSourceOffline(source.Id));
                item.SongCount = trackCounts.TryGetValue(source.Id, out int count) ? count : 0;
                Sources.Add(item);
                Choices.Add(new(source.Id, source.Name));
            }
            var nextSelection = Choices[0];
            foreach (var choice in Choices) if (choice.Id == selected) { nextSelection = choice; break; }
            // 移除选项时 ComboBox 会通过双向绑定写回 null，仍须恢复选择和来源过滤器。
            SelectedSource = nextSelection;
            if (!_loaded)
            {
                var settings = await _database.GetWebDavCacheSettingsAsync();
                if (_stopped) return;
                _loading = true;
                CacheEnabled = settings.Enabled;
                DiskLimitEnabled = settings.DiskLimitEnabled;
                CacheLimitGiB = settings.LimitGiB;
                _loading = false;
                _loaded = true;
                _app.State.Preferences.PropertyChanged += OnPreferencesChanged;
            }
            if (refreshCacheSize) await RefreshCacheSizeAsync();
        }
        catch { Status = ToolUtils.GetString("WebDavErrorConnectionFailed"); }
        finally { _loadGate.Release(); }
    }
    private void OnSourcesChanged() { if (!_stopped) _ = LoadAsync(); }
    private void OnPreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_stopped || e.PropertyName != nameof(AppSettings.MusicCoverCache)) return;
        _ = RefreshCacheSizeAsync();
    }
    public Task RefreshCacheSizeAsync()
    {
        if (_stopped) return Task.CompletedTask;
        string root = _app.MusicCoverCache;
        int version = ++_sizeRefreshVersion;
        return _sizeRefresh = RefreshSizeAfterAsync(_sizeRefresh, root, version);
    }
    private async Task RefreshSizeAfterAsync(Task previous, string root, int version)
    {
        // 多入口共用一个扫描队列；换目录或连续修改时跳过旧请求，退出等待在途扫描。
        await previous;
        if (_stopped || version != _sizeRefreshVersion) return;
        try
        {
            long size = await Task.Run(() => CacheSizeCalculator.GetSize(root));
            if (!_stopped && version == _sizeRefreshVersion)
                CacheSize = CacheSizeCalculator.FormatSize(size);
        }
        catch
        {
            if (_stopped || version != _sizeRefreshVersion) return;
            CacheSize = "—";
            Status = ToolUtils.GetString("WebDavCacheUnavailable");
        }
    }
    private void OnStatus(WebDavScanStatus status)
    {
        if (_stopped) return;
        foreach (var item in Sources) if (item.Source.Id == status.SourceId) { item.Update(status); break; }
        if (status.Phase is "Completed" or "Failed" or "Cancelled") _ = RefreshTrackCountAsync(status.SourceId);
    }

    /// <summary>扫描结束（含失败/取消）后从数据库刷新该来源的常驻曲目数。</summary>
    private async Task RefreshTrackCountAsync(int sourceId)
    {
        try
        {
            int count = await _database.GetWebDavSourceTrackCountAsync(sourceId);
            if (_stopped) return;
            foreach (var item in Sources)
                if (item.Source.Id == sourceId) { item.SongCount = count; break; }
        }
        catch { /* 计数刷新失败不影响来源行的其他状态。 */ }
    }
    private void OnSourceAvailabilityChanged(int sourceId, bool offline)
    {
        if (_stopped) return;
        foreach (var item in Sources)
        {
            if (item.Source.Id == sourceId)
            {
                item.UpdateAvailability(offline);
                break;
            }
        }
    }
    internal Task ScanAsync(WebDavSource source) => _library.ScanAsync(source);
    internal Task PauseAsync(WebDavSource source) => _library.CancelScanAsync(source.Id);
    private Task StopCurrentSourceAsync(int sourceId) => _app.CurrentPlayingMusic?.SourceId == sourceId
        ? _playback.StopSourceAsync(sourceId) : Task.CompletedTask;

    internal bool TryQueueSourceSave(WebDavSource source, string? password)
    {
        if (_stopped || _library.StoppingToken.IsCancellationRequested) return false;
        SourceSaveError = "";
        var work = CommitSourceAsync(source, password);
        _sourceSaves.Add(work);
        OnPropertyChanged(nameof(IsSavingSource));
        _ = ObserveSourceSaveAsync(work);
        return true;
    }

    private async Task CommitSourceAsync(WebDavSource source, string? password)
    {
        // 登记后交还 WinUI 点击线程，让原生对话框关闭，再由应用级服务提交并安排扫描。
        await Task.Yield();
        try { await _library.SaveAndScanSourceAsync(source, password); }
        catch (OperationCanceledException) when (_stopped || _library.StoppingToken.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (!_stopped)
            {
                var message = string.Format(ToolUtils.GetString("MusicSourcesSaveFailed"), source.Name);
                SourceSaveError = ex is WebDavException remote ? message + " " + WebDavText.Error(remote.Code) : message;
            }
            return;
        }
        if (!source.Enabled) await StopDisabledSourceAsync(source.Id);
    }

    private async Task ObserveSourceSaveAsync(Task work)
    {
        try { await work; }
        finally
        {
            _sourceSaves.Remove(work);
            if (!_stopped) OnPropertyChanged(nameof(IsSavingSource));
        }
    }

    private async Task StopDisabledSourceAsync(int sourceId)
    {
        if (sourceId <= 0 || _stopped) return;
        try { await StopCurrentSourceAsync(sourceId); }
        catch { Status = ToolUtils.GetString("WebDavErrorConnectionFailed"); }
    }

    internal async Task RemoveAsync(WebDavSource source)
    {
        try
        {
            if (!await DialogHelper.ShowConfirmAsync(App.MainWindow.Content.XamlRoot, "WebDavRemoveConfirm")) return;
            await StopCurrentSourceAsync(source.Id);
            await _library.RemoveSourceAsync(source);
            await StopCurrentSourceAsync(source.Id);
        }
        catch { Status = ToolUtils.GetString("WebDavErrorConnectionFailed"); }
    }
    private void SaveCache()
    {
        if (_stopped || !_loaded) return;
        var snapshot = new WebDavCacheSettings
        {
            Enabled = CacheEnabled,
            DiskLimitEnabled = DiskLimitEnabled,
            LimitGiB = (int)CacheLimitGiB
        };
        _save = SaveAfterAsync(_save, snapshot);
    }
    private async Task SaveAfterAsync(Task previous, WebDavCacheSettings settings)
    {
        await previous;
        try { await _library.ApplyCacheSettingsAsync(settings); }
        catch { Status = ToolUtils.GetString("WebDavCacheUnavailable"); }
    }
    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        try { await Task.Run(_cache.Clear); await RefreshCacheSizeAsync(); }
        catch { Status = ToolUtils.GetString("WebDavCacheUnavailable"); }
    }
    public async Task StopAsync()
    {
        _stopped = true;
        _library.StatusChanged -= OnStatus;
        _library.SourceAvailabilityChanged -= OnSourceAvailabilityChanged;
        _library.SourcesChanged -= OnSourcesChanged;
        _app.State.Preferences.PropertyChanged -= OnPreferencesChanged;
        await Task.WhenAll(_sourceSaves);
        await _save;
        await _sizeRefresh;
        await _loadGate.WaitAsync();
        _loadGate.Release();
    }
}

public partial class WebDavSourceItem : ObservableObject
{
    public WebDavSource Source { get; }
    public string Name => Source.Name;
    public string Address { get; }
    public string Status { get; private set => SetProperty(ref field, value); } = "";
    public bool IsOffline { get; private set => SetProperty(ref field, value); }
    public int SongCount { get; internal set => SetProperty(ref field, value); }
    public IAsyncRelayCommand ScanCommand { get; }
    public IAsyncRelayCommand PauseCommand { get; }
    public IAsyncRelayCommand RemoveCommand { get; }
    private bool _busy;
    private WebDavScanStatus? _scanStatus;
    public WebDavSourceItem(WebDavSource source, WebDavSourcesViewModel owner)
    {
        Source = source;
        Address = $"{WebDavText.SourceName(source.Kind)} · {source.BaseUri}";
        ScanCommand = new AsyncRelayCommand(() => owner.ScanAsync(source), () => !_busy && source.Enabled);
        PauseCommand = new AsyncRelayCommand(() => owner.PauseAsync(source), () => _busy);
        RemoveCommand = new AsyncRelayCommand(() => owner.RemoveAsync(source));
    }
    public void Update(WebDavScanStatus? status)
    {
        _scanStatus = status;
        _busy = status?.Phase is "Scanning" or "Metadata";
        RefreshStatus();
        ScanCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
    }

    public void UpdateAvailability(bool offline)
    {
        IsOffline = offline;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        if (IsOffline)
        {
            Status = ToolUtils.GetString("WebDavFailed");
            return;
        }

        var status = _scanStatus;
        if (status is null)
            Status = ToolUtils.GetString("WebDavReady");
        else
        {
            string phase = Source.Kind != RemoteSourceKind.WebDav && status.Phase == "Scanning"
                ? ToolUtils.GetString("MusicSourcesScanning") : ToolUtils.GetString("WebDav" + status.Phase);
            Status = string.Format(ToolUtils.GetString("WebDavScanSummary"), phase, status.Found, status.Tagged);
        }
        if (status?.Error is not null) Status += " · " + WebDavText.Error(status.Error);
    }
}
