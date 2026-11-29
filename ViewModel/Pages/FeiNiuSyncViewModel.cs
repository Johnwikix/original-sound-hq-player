using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Pages;

public sealed record FeiNiuSyncIssueRow(int SourceId, FeiNiuSyncIssue Issue, string Description, string Action)
{
    public string Title => Issue.Title;
    public bool HasAction => Action.Length != 0;
}

internal sealed record FeiNiuPlaylistDeleteTarget(int SourceId, int LocalId, string LocalName, string RemoteGuid, string AccountKey);

public sealed partial class FeiNiuSyncViewModel(
    FeiNiuSyncService sync, MusicDatabaseService database, WebDavLibraryService sources,
    AppLifecycle lifecycle, ApplicationTasks tasks, ILogger<FeiNiuSyncViewModel> logger) : ObservableObject
{
    private sealed record SettingsEdit(int SourceId, bool Favorites, bool Playlists, bool Playback);

    private readonly Dictionary<int, SettingsEdit> _edits = [];
    private Task _settingsWrites = Task.CompletedTask;
    private DispatcherQueue? _dispatcher;
    private CancellationTokenSource? _panel;
    private int _viewedSourceId;
    private int _issueReadSourceId;
    private int _managerSourceId;
    private int _managerLocalId;
    private string? _managerName;
    private string? _managerAccountKey;
    private bool _ready;
    private bool _running;
    private bool _loadingSettings;
    private bool _applyingSettings;
    private bool _readingIssues;
    private bool _issuesReady;
    private bool _issuesRequested;
    private string _error = "";
    private string _sameNameResult = "";

    public WebDavSource[] Connections { get; private set => SetProperty(ref field, value); } = [];
    public FeiNiuLocalPlaylist[] LocalPlaylists { get; private set => SetProperty(ref field, value); } = [];
    public FeiNiuRemotePlaylist[] RemotePlaylists { get; private set => SetProperty(ref field, value); } = [];
    public string BindingPreview { get; private set => SetProperty(ref field, value); } = "";
    public string ManagerError { get; private set => SetProperty(ref field, value); } = "";
    public FeiNiuSyncIssueRow[] Issues { get; private set => SetProperty(ref field, value); } = [];

    [ObservableProperty] public partial WebDavSource? SelectedSource { get; set; }
    [ObservableProperty] public partial bool FavoritesEnabled { get; set; }
    [ObservableProperty] public partial bool PlaylistsEnabled { get; set; }
    [ObservableProperty] public partial bool PlaybackEnabled { get; set; }
    [ObservableProperty] public partial FeiNiuLocalPlaylist? LocalPlaylist { get; set; }
    [ObservableProperty] public partial FeiNiuRemotePlaylist? RemotePlaylist { get; set; }
    [ObservableProperty] public partial bool UseCloudName { get; set; }

    private int SourceId => SelectedSource?.Id ?? 0;
    private bool IsActive => _panel is not null && lifecycle.IsReady;
    private bool IsManagerCurrent => _managerSourceId != 0 && _managerSourceId == SourceId &&
        (_managerAccountKey is null || _managerAccountKey == sync.GetSettings(SourceId).AccountKey);
    private FeiNiuSyncStatus? CurrentStatus => SourceId > 0 ? sync.GetStatus(SourceId) : null;

    public bool HasConnection => SelectedSource is not null;
    public bool CanEdit => IsActive && _ready && !_running;
    public bool CanToggle => CanEdit && SelectedSource is { Enabled: true };
    public bool CanSync => CanToggle && (FavoritesEnabled || PlaylistsEnabled || PlaybackEnabled);
    public bool CanManagePlaylists => CanToggle && PlaylistsEnabled;
    public bool CanEditPlaylist => IsManagerCurrent && CanManagePlaylists;
    public bool CanSelectLocalPlaylist => CanEditPlaylist && LocalPlaylists.Length != 0;
    public bool CanSelectRemotePlaylist => CanEditPlaylist && RemotePlaylists.Length != 0;
    public bool CanPublishPlaylist => CanEditPlaylist && LocalPlaylist is { IsBound: false };
    public bool CanImportPlaylist => CanEditPlaylist && RemotePlaylist is { IsBound: false };
    public bool CanPreviewBinding => CanEditPlaylist
        && LocalPlaylist is { IsBound: false } or { IsPendingCreate: true }
        && RemotePlaylist is { IsBound: false, CanPair: true };
    public bool CanBindPlaylist => CanPreviewBinding && HasBindingPreview;
    public bool CanDetachPlaylist => CanEditPlaylist && LocalPlaylist is { IsBound: true };
    public bool CanDeleteBoth => CanDetachPlaylist && _managerAccountKey is { Length: > 0 } &&
        LocalPlaylist?.RemoteGuid is { Length: > 0 } guid
        && RemotePlaylists.Any(item => item.Guid == guid && item is { IsOwned: true, IsEditable: true });

    public bool HasBindingPreview => BindingPreview.Length != 0;
    public bool HasUnverifiedRemotePlaylist => RemotePlaylist is { CanPair: true } playlist &&
        (!playlist.IsOwned || !playlist.IsEditable);
    public bool HasManagerError => ManagerError.Length != 0;
    public bool HasIssues => Issues.Length != 0;
    public bool HasNoIssues => HasConnection && !HasIssues;
    public string IssuesSummary => !_issuesReady ? Text("FeiNiuSyncLoading")
        : HasIssues ? Format("FeiNiuSyncIssuesCount", Issues.Length) : Text("FeiNiuSyncIssuesEmpty");
    public string BindingNameChoiceText => RemotePlaylist is { } remote ? Format("FeiNiuSyncUseCloudName", remote.Name) : "";

    public string ConnectionDescription => !_ready ? Text("FeiNiuSyncLoading")
        : HasConnection ? "" : Text("FeiNiuSyncNoSources");

    public string StatusDescription
    {
        get
        {
            var status = CurrentStatus;
            if (_running || _edits.ContainsKey(SourceId) || status?.IsBusy == true) return Text("FeiNiuSyncBusy");
            if (!FavoritesEnabled && !PlaylistsEnabled && !PlaybackEnabled) return Text("FeiNiuSyncOff");
            string description = status?.LastSuccessUtc is { } time && time > DateTime.MinValue
                ? Format("FeiNiuSyncLastSuccess", time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
                : Text("FeiNiuSyncReady");
            if (status is { } current)
            {
                if (current.Pending != 0)
                    description += " 路 " + Format("FeiNiuSyncPendingCount", current.Pending);
                if (current.PlaybackPending != 0 || current.PlaybackUncertain != 0 || current.PlaybackUnsent != 0)
                    description += " 路 " + Format("FeiNiuSyncPlaybackCounts", current.PlaybackPending,
                        current.PlaybackUncertain, current.PlaybackUnsent);
            }
            return description;
        }
    }

    public string Warning => _error.Length != 0 ? _error
        : CurrentStatus?.Problem is { Length: > 0 } problem ? ProblemText(problem) : "";
    public bool HasWarning => Warning.Length != 0;

    public string SameNameDescription => !PlaylistsEnabled ? Text("FeiNiuSyncPlaylistDisabled")
        : _sameNameResult.Length != 0 ? _sameNameResult : Text("FeiNiuSyncSameNameHelp");

    internal void Attach(DispatcherQueue dispatcher)
    {
        if (_panel is not null || lifecycle.StoppingToken.IsCancellationRequested) return;
        _panel = CancellationTokenSource.CreateLinkedTokenSource(lifecycle.StoppingToken);
        _dispatcher = dispatcher;
        _ready = false;
        SelectedSource = null;
        sync.Changed += OnStatusChanged;
        sources.SourcesChanged += OnSourcesChanged;
        lifecycle.Changed += OnLifecycleChanged;
        RequestSettings();
    }

    internal void Detach()
    {
        if (_panel is not { } panel) return;
        sync.Changed -= OnStatusChanged;
        sources.SourcesChanged -= OnSourcesChanged;
        lifecycle.Changed -= OnLifecycleChanged;
        _panel = null;
        _dispatcher = null;
        _ready = false;
        _issuesRequested = false;
        _issueReadSourceId = 0;
        _managerSourceId = 0;
        panel.Cancel();
        panel.Dispose();
        NotifyState();
    }

    private void OnSourcesChanged() => _dispatcher?.TryEnqueue(RequestSettings);
    private void OnLifecycleChanged(object? sender, EventArgs args) => _dispatcher?.TryEnqueue(RequestSettings);
    private void OnStatusChanged(FeiNiuSyncStatus status) => _dispatcher?.TryEnqueue(() =>
    {
        if (!IsActive || status.SourceId != SourceId) return;
        NotifyState();
        if (!status.IsBusy) RequestIssues();
    });

    private void RequestSettings()
    {
        if (IsActive)
        {
            _loadingSettings = true;
            if (!_running) _ = ReadSettingsAsync();
        }
        else NotifyState();
    }

    private Task ReadSettingsAsync() => RunAsync(async token =>
    {
        _loadingSettings = false;
        await sync.GetSettingsForSourcesAsync(token);
        var available = await database.GetRemoteSourcesAsync();
        token.ThrowIfCancellationRequested();
        available.RemoveAll(source => !source.Enabled || source.Kind != RemoteSourceKind.FeiNiu);
        var previous = _viewedSourceId;
        Connections = available.ToArray();
        _ready = true;
        SelectedSource = available.Find(source => source.Id == previous) ?? available.FirstOrDefault();
        ApplyConnectionSettings();
        RequestIssues();
    });

    partial void OnSelectedSourceChanged(WebDavSource? value)
    {
        if (value is not null) _viewedSourceId = value.Id;
        if (_managerSourceId != 0 && (value is not null
            ? _managerSourceId != value.Id : !Connections.Any(source => source.Id == _managerSourceId)))
            ClosePlaylistManager();
        _error = "";
        _sameNameResult = "";
        _issueReadSourceId = value?.Id ?? 0;
        _issuesReady = false;
        Issues = [];
        ApplyConnectionSettings();
        NotifyState();
        RequestIssues();
    }

    private void ApplyConnectionSettings()
    {
        _applyingSettings = true;
        try
        {
            var settings = HasConnection ? sync.GetSettings(SourceId) : new FeiNiuSyncSettings();
            _edits.TryGetValue(SourceId, out var edit);
            FavoritesEnabled = HasConnection && (edit?.Favorites ?? settings.FavoritesEnabled);
            PlaylistsEnabled = HasConnection && (edit?.Playlists ?? settings.PlaylistsEnabled);
            PlaybackEnabled = HasConnection && (edit?.Playback ?? settings.PlaybackEnabled);
        }
        finally { _applyingSettings = false; }
    }

    partial void OnFavoritesEnabledChanged(bool value) => SaveToggles();
    partial void OnPlaylistsEnabledChanged(bool value) => SaveToggles();
    partial void OnPlaybackEnabledChanged(bool value) => SaveToggles();

    private void SaveToggles()
    {
        if (_applyingSettings || !CanToggle) return;
        var edit = new SettingsEdit(SourceId, FavoritesEnabled, PlaylistsEnabled, PlaybackEnabled);
        var previous = _settingsWrites;
        _edits[edit.SourceId] = edit;
        if (tasks.TryRunCommittedAsync(() => PersistTogglesAsync(previous, edit), out var completion))
        {
            _error = "";
            _sameNameResult = "";
            _settingsWrites = completion;
        }
        else
        {
            _edits.Remove(edit.SourceId);
            ApplyConnectionSettings();
        }
        NotifyState();
    }

    private async Task PersistTogglesAsync(Task previous, SettingsEdit edit)
    {
        await Task.Yield();
        await previous;
        if (!ReferenceEquals(_edits.GetValueOrDefault(edit.SourceId), edit)) return;
        string error = "";
        try { await sync.ConfigureAsync(edit.SourceId, edit.Favorites, edit.Playlists, edit.Playback); }
        catch (FeiNiuSyncException ex) { error = ProblemText(ex.Failure.ToString()); }
        catch (Exception ex)
        {
            logger.LogWarning("Saving FeiNiu sync settings failed ({ErrorType}).", ex.GetType().Name);
            error = Text("FeiNiuSyncSetFailed");
        }
        finally
        {
            if (ReferenceEquals(_edits.GetValueOrDefault(edit.SourceId), edit))
            {
                _edits.Remove(edit.SourceId);
                if (IsActive && SourceId == edit.SourceId)
                {
                    ApplyConnectionSettings();
                    _error = error;
                    NotifyState();
                    RequestIssues();
                }
            }
        }
    }

    [RelayCommand]
    private Task SyncNowAsync()
    {
        if (!CanSync) return Task.CompletedTask;
        int sourceId = SourceId;
        return RunAsync(token => sync.SyncNowAsync(sourceId, token));
    }

    [RelayCommand]
    private Task SyncSameNameAsync()
    {
        if (!CanManagePlaylists) return Task.CompletedTask;
        int sourceId = SourceId;
        return RunAsync(async token =>
        {
            var result = await sync.SyncSameNamePlaylistsAsync(sourceId, token);
            token.ThrowIfCancellationRequested();
            if (SourceId != sourceId) return;
            _sameNameResult = result is { Paired: 0, AlreadyPaired: 0, NeedsChoice: 0, Skipped: 0 }
                ? Text("FeiNiuSyncSameNameEmpty")
                : Format("FeiNiuSyncSameNameResult", result.Paired, result.AlreadyPaired, result.NeedsChoice, result.Skipped);
            if (result.AwaitingPermission > 0)
                _sameNameResult += " " + Format("FeiNiuSyncSameNameAwaitingPermission", result.AwaitingPermission);
        });
    }

    internal async Task<bool> PreparePlaylistManagerAsync(FeiNiuSyncIssueRow? row = null)
    {
        if (!CanManagePlaylists || row is not null && row.SourceId != SourceId) return false;
        _managerSourceId = SourceId;
        _managerName = row?.Title;
        _managerLocalId = row?.Issue.LocalPlaylistId ?? 0;
        ResetPlaylistManager();
        int sourceId = _managerSourceId;
        if (await RunAsync(token => RefreshPlaylistsAsync(sourceId, token)) && IsManagerCurrent) return true;
        ClosePlaylistManager();
        return false;
    }

    internal void ClosePlaylistManager()
    {
        _managerSourceId = 0;
        _managerName = null;
        _managerLocalId = 0;
        _managerAccountKey = null;
        ResetPlaylistManager();
    }

    private void ResetPlaylistManager()
    {
        LocalPlaylists = [];
        RemotePlaylists = [];
        LocalPlaylist = null;
        RemotePlaylist = null;
        ManagerError = "";
        NotifyState();
    }

    private async Task RefreshPlaylistsAsync(int sourceId, CancellationToken token)
    {
        var lists = await sync.GetPlaylistsAsync(sourceId, token);
        token.ThrowIfCancellationRequested();
        if (_managerSourceId != sourceId || SourceId != sourceId) return;
        if (lists.AccountKey != sync.GetSettings(sourceId).AccountKey ||
            _managerAccountKey is { } earlierAccount && earlierAccount != lists.AccountKey)
        {
            ClosePlaylistManager();
            _error = ProblemText("AccountChanged");
            return;
        }

        _managerAccountKey = lists.AccountKey;
        int previousLocal = LocalPlaylist?.Id ?? _managerLocalId;
        string? previousRemote = RemotePlaylist?.Guid;
        string? name = _managerName;
        var local = lists.Local.Where(item => name is null || item.Name == name || item.Id == _managerLocalId).ToArray();
        var remote = lists.Remote.Where(item => name is null || item.Name == name).ToArray();
        var duplicateLocalNames = FindDuplicateNames(local.Select(item => item.Name));
        var duplicateRemoteNames = FindDuplicateNames(remote.Select(item => item.Name));
        for (int i = 0; i < local.Length; i++)
        {
            var item = local[i];
            if (duplicateLocalNames.Contains(item.Name))
                local[i] = item with { Disambiguator = $"#{item.Id}" };
        }
        for (int i = 0; i < remote.Length; i++)
        {
            var item = remote[i];
            if (duplicateRemoteNames.Contains(item.Name))
                remote[i] = item with { Disambiguator = $"#{i + 1}" };
        }

        LocalPlaylists = local;
        RemotePlaylists = remote;
        LocalPlaylist = LocalPlaylists.FirstOrDefault(item => item.Id == previousLocal) ?? LocalPlaylists.FirstOrDefault();
        RemotePlaylist = RemotePlaylists.FirstOrDefault(item => item.Guid == previousRemote) ?? RemotePlaylists.FirstOrDefault();
    }

    private static HashSet<string> FindDuplicateNames(IEnumerable<string> names)
    {
        var seen = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        var duplicates = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        foreach (string name in names)
            if (!seen.Add(name)) duplicates.Add(name);
        return duplicates;
    }

    partial void OnLocalPlaylistChanged(FeiNiuLocalPlaylist? value) => ResetBinding();
    partial void OnRemotePlaylistChanged(FeiNiuRemotePlaylist? value)
    {
        OnPropertyChanged(nameof(BindingNameChoiceText));
        OnPropertyChanged(nameof(HasUnverifiedRemotePlaylist));
        ResetBinding();
    }

    private void ResetBinding()
    {
        BindingPreview = "";
        UseCloudName = false;
        NotifyState();
    }

    [RelayCommand]
    private Task PublishPlaylistAsync() => CanPublishPlaylist && LocalPlaylist is { } playlist
        ? ChangePlaylistAsync((id, token) => sync.PublishPlaylistAsync(id, playlist.Id, token)) : Task.CompletedTask;

    [RelayCommand]
    private Task ImportPlaylistAsync() => CanImportPlaylist && RemotePlaylist is { } playlist
        ? ChangePlaylistAsync((id, token) => sync.ImportPlaylistAsync(id, playlist.Guid, token)) : Task.CompletedTask;

    [RelayCommand]
    private Task PreviewBindingAsync()
    {
        if (!CanPreviewBinding || LocalPlaylist is not { } local || RemotePlaylist is not { } remote) return Task.CompletedTask;
        int sourceId = _managerSourceId;
        return RunAsync(async token =>
        {
            var preview = await sync.PreviewPlaylistAsync(sourceId, local.Id, remote.Guid, token);
            token.ThrowIfCancellationRequested();
            if (_managerSourceId != sourceId || LocalPlaylist?.Id != local.Id || RemotePlaylist?.Guid != remote.Guid) return;
            BindingPreview = Format("FeiNiuSyncBindingPreview", local.Name, FormatTracks(preview.LocalTracks), remote.Name,
                FormatTracks(preview.RemoteTracks));
        }, manager: true);
    }

    [RelayCommand]
    private Task BindPlaylistAsync()
    {
        if (!CanBindPlaylist || LocalPlaylist is not { } local || RemotePlaylist is not { } remote) return Task.CompletedTask;
        string name = UseCloudName ? remote.Name : local.Name;
        return ChangePlaylistAsync((id, token) => sync.BindPlaylistAsync(id, local.Id, remote.Guid, name, token));
    }

    [RelayCommand]
    private Task DetachPlaylistAsync() => CanDetachPlaylist && LocalPlaylist is { } playlist
        ? ChangePlaylistAsync((id, token) => sync.DetachPlaylistAsync(id, playlist.Id, false, token)) : Task.CompletedTask;

    internal FeiNiuPlaylistDeleteTarget? GetDeleteTarget() =>
        CanDeleteBoth && LocalPlaylist is { RemoteGuid: { Length: > 0 } guid } local && _managerAccountKey is { } accountKey
            ? new(_managerSourceId, local.Id, local.Name, guid, accountKey) : null;

    internal Task<bool> DeleteBothAsync(FeiNiuPlaylistDeleteTarget target) => target == GetDeleteTarget()
        ? ChangePlaylistAsync((id, token) => sync.DeletePlaylistPairAsync(id, target.LocalId, target.RemoteGuid, target.AccountKey, token))
        : Task.FromResult(false);

    private Task<bool> ChangePlaylistAsync(Func<int, CancellationToken, Task> action)
    {
        int sourceId = _managerSourceId;
        return RunAsync(async token =>
        {
            await action(sourceId, token);
            if (_managerSourceId == sourceId) await RefreshPlaylistsAsync(sourceId, token);
        }, manager: true);
    }

    private void RequestIssues()
    {
        if (!IsActive || !_ready || SourceId == 0) return;
        _issueReadSourceId = SourceId;
        _issuesRequested = true;
        if (!_readingIssues) _ = ReadIssuesAsync();
    }

    private async Task ReadIssuesAsync()
    {
        _readingIssues = true;
        try
        {
            while (_issuesRequested && _panel is { } panel && IsActive)
            {
                _issuesRequested = false;
                int sourceId = _issueReadSourceId;
                var token = panel.Token;
                try
                {
                    var issues = await sync.GetIssuesAsync(sourceId, token);
                    if (token.IsCancellationRequested || SourceId != sourceId) continue;
                    _issuesReady = true;
                    Issues = issues.Select(issue => new FeiNiuSyncIssueRow(sourceId, issue, IssueText(issue.Kind),
                        IssueAction(issue))).ToArray();
                    NotifyState();
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    logger.LogWarning("Reading FeiNiu sync issues failed ({ErrorType}).", ex.GetType().Name);
                    if (!token.IsCancellationRequested && SourceId == sourceId)
                    {
                        _issuesReady = true;
                        _error = Text("FeiNiuSyncError");
                        NotifyState();
                    }
                }
            }
        }
        finally { _readingIssues = false; }
    }

    internal async Task<IReadOnlyList<FeiNiuTrackChoice>?> GetTrackChoicesAsync(FeiNiuSyncIssueRow row)
    {
        if (!CanEdit || row.SourceId != SourceId || row.Issue.SongId <= 0) return null;
        IReadOnlyList<FeiNiuTrackChoice>? tracks = null;
        bool loaded = await RunAsync(async token => tracks = await sync.GetTrackChoicesAsync(row.SourceId, row.Issue.SongId, token));
        return loaded && row.SourceId == SourceId ? tracks : null;
    }

    internal Task ChooseTrackAsync(FeiNiuSyncIssueRow row, FeiNiuTrackChoice track) =>
        CanEdit && row.SourceId == SourceId && row.Issue.SongId > 0
            ? RunAsync(token => sync.ChooseTrackAsync(row.SourceId, row.Issue.SongId, track.Guid, token)) : Task.CompletedTask;

    internal Task ResolveIssueAsync(FeiNiuSyncIssueRow row, FeiNiuIssueResolution resolution) =>
        CanEdit && row.SourceId == SourceId
            ? RunAsync(token => sync.ResolveIssueAsync(row.SourceId, row.Issue.Id, resolution, token)) : Task.CompletedTask;

    private async Task<bool> RunAsync(Func<CancellationToken, Task> action, bool manager = false)
    {
        if (_running || _panel is not { } panel || !lifecycle.IsReady) return false;
        var token = panel.Token;
        _running = true;
        if (manager) ManagerError = "";
        else _error = "";
        NotifyState();
        try
        {
            await _settingsWrites.WaitAsync(token);
            await action(token);
            token.ThrowIfCancellationRequested();
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (FeiNiuSyncException ex)
        {
            if (!token.IsCancellationRequested) SetError(ProblemText(ex.Failure.ToString()), manager);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning("FeiNiu sync settings operation failed ({ErrorType}).", ex.GetType().Name);
            if (!token.IsCancellationRequested) SetError(Text("FeiNiuSyncError"), manager);
            return false;
        }
        finally
        {
            _running = false;
            NotifyState();
            RequestIssues();
            if (_loadingSettings) RequestSettings();
        }
    }

    private void SetError(string message, bool manager)
    {
        if (manager && IsManagerCurrent) ManagerError = message;
        else _error = message;
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(HasConnection));
        OnPropertyChanged(nameof(ConnectionDescription));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(CanSync));
        OnPropertyChanged(nameof(CanManagePlaylists));
        OnPropertyChanged(nameof(CanEditPlaylist));
        OnPropertyChanged(nameof(CanSelectLocalPlaylist));
        OnPropertyChanged(nameof(CanSelectRemotePlaylist));
        OnPropertyChanged(nameof(CanPublishPlaylist));
        OnPropertyChanged(nameof(CanImportPlaylist));
        OnPropertyChanged(nameof(CanPreviewBinding));
        OnPropertyChanged(nameof(CanBindPlaylist));
        OnPropertyChanged(nameof(CanDetachPlaylist));
        OnPropertyChanged(nameof(CanDeleteBoth));
        OnPropertyChanged(nameof(StatusDescription));
        OnPropertyChanged(nameof(SameNameDescription));
        OnPropertyChanged(nameof(Warning));
        OnPropertyChanged(nameof(HasWarning));
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(HasNoIssues));
        OnPropertyChanged(nameof(IssuesSummary));
        OnPropertyChanged(nameof(HasBindingPreview));
        OnPropertyChanged(nameof(HasManagerError));
    }

    public static string LocalPlaylistName(string name, bool isBound, bool isPendingCreate) => isPendingCreate
        ? Format("FeiNiuSyncPendingPlaylistName", name) : isBound ? Format("FeiNiuSyncBoundPlaylistName", name) : name;

    public static string RemotePlaylistName(string name, bool isBound, bool isOwned, bool isEditable, bool canPair)
    {
        if (!canPair) return Format("FeiNiuSyncReadOnlyPlaylistName", name);
        if (!isOwned || !isEditable) return Format("FeiNiuSyncRemotePlaylistPermissionPending", name);
        return LocalPlaylistName(name, isBound, false);
    }

    public static string PlaylistChoiceName(string name, string disambiguator) =>
        disambiguator.Length == 0 ? name : $"{name} {disambiguator}";

    public static string LocalPlaylistChoiceName(string name, PlaylistCreationOrigin origin, string disambiguator) =>
        PlaylistPresentation.AccessibleName(PlaylistChoiceName(name, disambiguator), origin);

    public static string RemotePlaylistChoiceName(string name, bool isBound, bool isOwned, bool isEditable, bool canPair, string disambiguator) =>
        PlaylistChoiceName(RemotePlaylistName(name, isBound, isOwned, isEditable, canPair), disambiguator);

    private static string FormatTracks(IReadOnlyList<string> tracks) =>
        tracks.Count == 0 ? Text("FeiNiuSyncNoTracks") : string.Join("\n",
            tracks.Select(static title => title.Length == 0 ? Text("FeiNiuSyncUnavailableTrack") : title));

    private static string ProblemText(string? problem) => Text(problem switch
    {
        "Authentication" or "AuthenticationFailed" => "FeiNiuSyncAuthentication",
        "Forbidden" => "FeiNiuSyncForbidden",
        "AccountChanged" => "FeiNiuSyncAccountChanged",
        "Connection" or "ConnectionFailed" => "FeiNiuSyncConnection",
        "UnknownWriteOutcome" => "FeiNiuSyncUnknown",
        "InvalidResponse" => "FeiNiuSyncInvalidResponse",
        "Rejected" => "FeiNiuSyncRejected",
        _ => "FeiNiuSyncError"
    });

    private static string IssueText(string kind) => Text(kind switch
    {
        "SameName" => "FeiNiuSyncIssueSameName",
        "TrackChoice" => "FeiNiuSyncIssueTrack",
        "Rename" or "Member" => "FeiNiuSyncIssuePlaylist",
        "Unavailable" => "FeiNiuSyncIssueMissing",
        "Verification" => "FeiNiuSyncIssueVerification",
        "Create" => "FeiNiuSyncIssueUnknownCreate",
        "Delete" => "FeiNiuSyncIssueDelete",
        "Favorite" => "FeiNiuSyncIssueFavorite",
        "Playback" => "FeiNiuSyncIssueUnknownPlayback",
        _ => "FeiNiuSyncIssueGeneric"
    });

    private static string IssueAction(FeiNiuSyncIssue issue) => issue.Kind switch
    {
        "SameName" => Text("FeiNiuSyncChoosePlaylists"),
        "TrackChoice" => Text("FeiNiuSyncChooseTrackAction"),
        "Unavailable" when issue.CanKeepLocal => Text("FeiNiuSyncKeepLocal"),
        "Verification" when issue.CanKeepLocal => Text("FeiNiuSyncDetachPlaylist"),
        _ when issue.CanKeepLocal || issue.CanUseRemote || issue.CanRetry => Text("FeiNiuSyncReviewIssue"),
        _ => ""
    };

    private static string Text(string key) => ToolUtils.GetString(key);
    private static string Format(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, Text(key), args);
}
