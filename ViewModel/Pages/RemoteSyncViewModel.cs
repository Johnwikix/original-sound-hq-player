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
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Pages;

public sealed record RemoteSyncIssueRow(int SourceId, RemoteSyncIssue Issue, string Description, string Action)
{
    public string Title => Issue.Title;
    public bool HasAction => Action.Length != 0;
}

public sealed record RemotePlaylistPairRow(RemoteLocalPlaylist Local, RemotePlaylistSummary? Remote)
{
    public string LocalName => RemoteSyncViewModel.PlaylistChoiceName(Local.Name, Local.Disambiguator);
    public string RemoteName => Remote is { } remote
        ? RemoteSyncViewModel.PlaylistChoiceName(remote.Name, remote.Disambiguator)
        : ToolUtils.GetString("RemoteSyncPairedUnavailable");
    public string LocalLabel => string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("RemoteSyncPairLocalName"), LocalName);
    public string RemoteLabel => string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("RemoteSyncPairRemoteName"), RemoteName);
    public string AccessibleName => $"{LocalLabel}. {RemoteLabel}";
}

internal sealed record RemotePlaylistDeleteTarget(int SourceId, int LocalId, string LocalName, string RemoteGuid,
    string RemoteName, string AccountKey);

internal sealed record RemoteSyncPushTarget(int SourceId, string SourceName);

public sealed partial class RemoteSyncViewModel(
    RemoteSyncService sync, MusicDatabaseService database, WebDavLibraryService sources,
    LastFmService lastFm, AppLifecycle lifecycle, ApplicationTasks tasks, ILogger<RemoteSyncViewModel> logger) : ObservableObject
{
    private const int PairedPlaylists = 0;
    private const int AddPlaylists = 1;
    private const int PairPlaylists = 2;
    private const int PullPlaylists = 3;

    private readonly Dictionary<int, RemoteSyncSettings> _edits = [];
    private Task _settingsWrites = Task.CompletedTask;
    private DispatcherQueue? _dispatcher;
    private CancellationTokenSource? _panel;
    private int _viewedSourceId;
    private int _issueReadSourceId;
    private int _managerSourceId;
    private int _managerLocalId;
    private string? _managerName;
    private string? _managerAccountKey;
    private RemoteLocalPlaylist[] _localCandidates = [];
    private RemotePlaylistSummary[] _remoteCandidates = [];
    private RemotePlaylistSummary[] _pullCandidates = [];
    private bool _ready;
    private bool _running;
    private bool _loadingSettings;
    private bool _readingIssues;
    private bool _issuesReady;
    private bool _issuesRequested;
    private string _error = "";
    private string _sameNameResult = "";
    private string _pushNotice = "";
    private string _syncNotice = "";

    public WebDavSource[] Connections { get; private set => SetProperty(ref field, value); } = [];
    public RemoteLocalPlaylist[] LocalPlaylists { get; private set => SetProperty(ref field, value); } = [];
    public RemotePlaylistSummary[] RemotePlaylists { get; private set => SetProperty(ref field, value); } = [];
    public RemotePlaylistPairRow[] PlaylistPairs { get; private set => SetProperty(ref field, value); } = [];
    public string BindingPreview { get; private set => SetProperty(ref field, value); } = "";
    public string ManagerError { get; private set => SetProperty(ref field, value); } = "";
    public string ManagerNotice { get; private set => SetProperty(ref field, value); } = "";
    public string PlaylistCoverage { get; private set => SetProperty(ref field, value); } = "";
    public RemoteSyncIssueRow[] Issues { get; private set => SetProperty(ref field, value); } = [];

    [ObservableProperty] public partial WebDavSource? SelectedSource { get; set; }
    [ObservableProperty] public partial RemoteLocalPlaylist? LocalPlaylist { get; set; }
    [ObservableProperty] public partial RemotePlaylistSummary? RemotePlaylist { get; set; }
    [ObservableProperty] public partial RemotePlaylistPairRow? SelectedPlaylistPair { get; set; }
    [ObservableProperty] public partial int PlaylistManagerMode { get; set; }
    [ObservableProperty] public partial bool UseCloudName { get; set; }

    private int SourceId => SelectedSource?.Id ?? 0;
    private bool IsActive => _panel is not null && lifecycle.IsReady;
    private bool IsManagerCurrent => _managerSourceId != 0 && _managerSourceId == SourceId &&
        (_managerAccountKey is null || _managerAccountKey == sync.GetSettings(SourceId).AccountKey);
    private RemoteSyncStatus? CurrentStatus => SourceId > 0 ? sync.GetStatus(SourceId) : null;

    private RemoteSyncSettings? CurrentSettings => SelectedSource is { } source
        ? _edits.GetValueOrDefault(source.Id) ?? sync.GetSettings(source.Id)
        : null;

    public bool HasConnection => SelectedSource is not null;
    public bool CanSelectConnection => CanEdit && Connections.Length != 0;
    public bool SyncEnabled
    {
        get => CurrentSettings?.Enabled == true;
        set
        {
            if (CanToggle && CurrentSettings is { } current && current.Enabled != value)
                SaveSettings(current with { FavoritesEnabled = value, PlaylistsEnabled = value, PlaybackEnabled = value });
        }
    }

    public string SyncDescription
    {
        get
        {
            var settings = CurrentSettings;
            if (settings is not { Enabled: true } || settings.FavoritesEnabled && settings.PlaylistsEnabled && settings.PlaybackEnabled)
                return Text("RemoteSyncEnabledHelp");

            List<string> active = [];
            if (settings.FavoritesEnabled) active.Add(Text("RemoteSyncFavorites"));
            if (settings.PlaylistsEnabled) active.Add(Text("RemoteSyncPlaylists"));
            if (settings.PlaybackEnabled) active.Add(Text("RemoteSyncPlayback"));
            return Format("RemoteSyncPartialHelp", string.Join(" · ", active));
        }
    }

    private bool HasLibrarySyncEnabled => CurrentSettings is { } settings &&
        (settings.FavoritesEnabled || settings.PlaylistsEnabled);
    public bool CanEdit => IsActive && _ready && !_running;
    public bool CanToggle => CanEdit && SelectedSource is { Enabled: true };
    public bool CanSync => CanToggle && SyncEnabled;
    public bool CanEditSyncMode => CanToggle && HasLibrarySyncEnabled;
    public bool CanPush => CanSync && HasLibrarySyncEnabled;
    public int SyncModeIndex
    {
        get => CurrentSettings?.SyncMode == RemoteSyncMode.Bidirectional ? 1 : 0;
        set
        {
            if (CanEditSyncMode && CurrentSettings is { } current && value is 0 or 1)
            {
                var mode = value == 1 ? RemoteSyncMode.Bidirectional : RemoteSyncMode.PullOnly;
                if (current.SyncMode != mode)
                    SaveSettings(current with { SyncMode = mode });
            }
        }
    }
    public string SyncModeDescription => CurrentSettings?.SyncMode == RemoteSyncMode.Bidirectional
        ? Text("RemoteSyncModeBidirectionalHelp")
        : Text("RemoteSyncModePullOnlyHelp");
    public string SyncNowLabel => CurrentSettings is { AutoPushEnabled: false } settings &&
        (settings.FavoritesEnabled || settings.PlaylistsEnabled)
        ? Text("RemoteSyncPullNow")
        : Text("RemoteSyncNow");
    public string PushDescription => _pushNotice.Length != 0 && SelectedSource is { Enabled: true } && HasLibrarySyncEnabled
        ? _pushNotice
        : CurrentSettings?.SyncMode == RemoteSyncMode.Bidirectional
            ? Text("RemoteSyncPushBidirectionalHelp")
            : Text("RemoteSyncPushHelp");
    public bool CanManagePlaylists => CanToggle && CurrentSettings?.PlaylistsEnabled == true;
    public bool CanEditPlaylist => IsManagerCurrent && CanManagePlaylists;
    public bool ShowPlaylistManagerNavigation => _managerName is null;
    public bool ShowPlaylistPairs => PlaylistManagerMode == PairedPlaylists;
    public bool ShowPlaylistCandidates => PlaylistManagerMode is AddPlaylists or PairPlaylists or PullPlaylists;
    public bool ShowLocalPlaylistCandidates => PlaylistManagerMode is AddPlaylists or PairPlaylists;
    public bool ShowAddPlaylists => PlaylistManagerMode == AddPlaylists;
    public bool ShowPairPlaylists => PlaylistManagerMode == PairPlaylists;
    public bool ShowPullPlaylists => PlaylistManagerMode == PullPlaylists;
    public bool ShowNoPullPlaylists => ShowPullPlaylists && _pullCandidates.Length == 0;
    public bool ShowPullProgress => ShowPullPlaylists && IsManagerCurrent && _running;
    public bool HasPlaylistPairs => PlaylistPairs.Length > 0;
    public bool HasSelectedPlaylistPair => SelectedPlaylistPair is not null;
    public bool HasPlaylistCoverage => PlaylistCoverage.Length != 0;
    public bool CanCheckPlaylistCoverage => CanDetachPlaylist && _managerAccountKey is { Length: > 0 } &&
        SelectedPlaylistPair?.Remote is not null;
    public bool HasPendingPlaylistCreation => ShowAddPlaylists && LocalPlaylist is { IsPendingCreate: true };
    public bool CanSelectLocalPlaylist => CanEditPlaylist && LocalPlaylists.Length != 0;
    public bool CanSelectRemotePlaylist => CanEditPlaylist && RemotePlaylists.Length != 0;
    public bool CanPublishPlaylist => CanEditPlaylist && ShowAddPlaylists && LocalPlaylist is { IsBound: false };
    public bool CanImportPlaylist => CanEditPlaylist && (ShowAddPlaylists || ShowPullPlaylists)
        && RemotePlaylist is { IsBound: false, CanImport: true };
    public bool CanPullAllPlaylists => CanEditPlaylist && ShowPullPlaylists && _pullCandidates.Length != 0;
    public bool CanPreviewBinding => CanEditPlaylist && ShowPairPlaylists
        && LocalPlaylist is { IsBound: false } or { IsPendingCreate: true }
        && RemotePlaylist is { IsBound: false, CanPair: true };
    public bool CanBindPlaylist => CanPreviewBinding && HasBindingPreview;
    public bool CanDetachPlaylist => CanEditPlaylist && ShowPlaylistPairs && SelectedPlaylistPair is not null;
    public bool CanDeleteBoth => CanDetachPlaylist && _managerAccountKey is { Length: > 0 } &&
        SelectedPlaylistPair?.Remote is { CanDelete: true };
    public bool HasDeleteRestriction => SelectedPlaylistPair is { Remote: not { CanDelete: true } };

    public bool HasBindingPreview => BindingPreview.Length != 0;
    public bool HasUnverifiedRemotePlaylist => RemotePlaylist is { CanPair: true, IsEditable: false };
    public bool HasManagerError => ManagerError.Length != 0;
    public bool HasManagerNotice => ManagerNotice.Length != 0;
    public bool HasIssues => Issues.Length != 0;
    public string IssuesSummary => HasConnection && !_issuesReady ? Text("RemoteSyncLoading")
        : HasIssues ? Format("RemoteSyncIssuesCount", Issues.Length) : Text("RemoteSyncIssuesEmpty");
    public string BindingNameChoiceText => RemotePlaylist is { } remote ? Format("RemoteSyncUseCloudName", remote.Name) : "";

    public string ConnectionDescription => !_ready ? Text("RemoteSyncLoading")
        : SelectedSource is null ? Text("RemoteSyncNoSources") : "";

    public bool ShowLastFmNotice => IsActive
        && SelectedSource is { Kind: RemoteSourceKind.Navidrome, Enabled: true }
        && CurrentSettings?.PlaybackEnabled == true
        && lastFm.Status is { IsAuthenticated: true, Enabled: true };

    public static string ConnectionSuffix(RemoteSourceKind kind, bool enabled) => ConnectionLabel("", kind, enabled);

    public static string ConnectionLabel(string name, RemoteSourceKind kind, bool enabled)
    {
        string protocol = kind switch
        {
            RemoteSourceKind.FeiNiu => Text("MusicSourcesFeiNiu"),
            RemoteSourceKind.Jellyfin => "Jellyfin",
            RemoteSourceKind.Navidrome => "Navidrome",
            _ => ""
        };
        return Format(enabled ? "RemoteSyncConnectionLabel" : "RemoteSyncDisabledConnectionLabel", name, protocol);
    }

    public string StatusDescription
    {
        get
        {
            if (SelectedSource is null) return "";
            if (!SelectedSource.Enabled) return Text("RemoteSyncConnectionDisabled");
            if (!SyncEnabled) return Text("RemoteSyncOff");
            var status = CurrentStatus;
            bool busy = _running || _edits.ContainsKey(SourceId) || status?.IsBusy == true;
            string lastSuccess = status?.LastSuccessUtc is { } time && time > DateTime.MinValue
                ? Format("RemoteSyncLastSuccess", time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)) : "";
            string description = busy ? Text("RemoteSyncBusy") : _syncNotice.Length != 0 ? _syncNotice
                : lastSuccess.Length == 0 ? Text("RemoteSyncReady") : "";
            if (lastSuccess.Length != 0)
                description = description.Length == 0 ? lastSuccess : description + " · " + lastSuccess;
            if (status is { } current)
            {
                if (current.Pending != 0)
                    description += " · " + Format("RemoteSyncPendingCount", current.Pending);
                if (current.Conflicts != 0)
                    description += " · " + Format("RemoteSyncConflictCount", current.Conflicts);
                if (current.PlaybackPending != 0 || current.PlaybackUncertain != 0 || current.PlaybackUnsent != 0)
                    description += " · " + Format("RemoteSyncPlaybackCounts", current.PlaybackPending,
                        current.PlaybackUncertain, current.PlaybackUnsent);
            }
            return description;
        }
    }

    public string Warning => _error.Length != 0 ? _error
        : CurrentStatus?.Problem is { Length: > 0 } problem ? ProblemText(problem) : "";
    public bool HasWarning => Warning.Length != 0;

    public string SameNameDescription => SelectedSource is { Enabled: true } && CurrentSettings is { PlaylistsEnabled: true } settings
        ? _sameNameResult.Length != 0 ? _sameNameResult
            : settings.AutoPushEnabled ? Text("RemoteSyncSameNameHelp") : Text("RemoteSyncSameNamePullHelp")
        : Text("RemoteSyncSameNameHelp");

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
        lastFm.Changed += OnLastFmChanged;
        RequestSettings();
    }

    internal void Detach()
    {
        if (_panel is not { } panel) return;
        sync.Changed -= OnStatusChanged;
        sources.SourcesChanged -= OnSourcesChanged;
        lifecycle.Changed -= OnLifecycleChanged;
        lastFm.Changed -= OnLastFmChanged;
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
    private void OnLastFmChanged(LastFmStatus status) => _dispatcher?.TryEnqueue(() =>
    {
        if (IsActive && SelectedSource is { Kind: RemoteSourceKind.Navidrome, Enabled: true } && CurrentSettings?.PlaybackEnabled == true)
            OnPropertyChanged(nameof(ShowLastFmNotice));
    });

    private void OnStatusChanged(RemoteSyncStatus status) => _dispatcher?.TryEnqueue(() =>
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
        available.RemoveAll(static source => source.Kind is not
            (RemoteSourceKind.FeiNiu or RemoteSourceKind.Jellyfin or RemoteSourceKind.Navidrome));
        var previous = _viewedSourceId;
        Connections = available.ToArray();
        _ready = true;
        SelectedSource = available.Find(source => source.Id == previous) ?? available.FirstOrDefault();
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
        _pushNotice = "";
        _syncNotice = "";
        _issueReadSourceId = value?.Id ?? 0;
        _issuesReady = false;
        Issues = [];
        NotifyState();
        RequestIssues();
    }

    private void SaveSettings(RemoteSyncSettings edit)
    {
        var previous = _settingsWrites;
        _edits[edit.SourceId] = edit;
        if (tasks.TryRunCommittedAsync(() => PersistSettingsAsync(previous, edit), out var completion))
        {
            _error = "";
            _sameNameResult = "";
            _pushNotice = "";
            _syncNotice = "";
            _settingsWrites = completion;
        }
        else
        {
            _edits.Remove(edit.SourceId);
        }
        NotifyState();
    }

    private async Task PersistSettingsAsync(Task previous, RemoteSyncSettings edit)
    {
        await Task.Yield();
        await previous;
        if (!ReferenceEquals(_edits.GetValueOrDefault(edit.SourceId), edit)) return;
        string error = "";
        try { await sync.ConfigureAsync(edit.SourceId, edit.FavoritesEnabled, edit.PlaylistsEnabled, edit.PlaybackEnabled, edit.SyncMode); }
        catch (RemoteSyncException ex) { error = ProblemText(ex.Failure.ToString()); }
        catch (Exception ex)
        {
            logger.LogWarning("Saving media sync settings failed ({ErrorType}).", ex.GetType().Name);
            error = Text("RemoteSyncSetFailed");
        }
        finally
        {
            if (ReferenceEquals(_edits.GetValueOrDefault(edit.SourceId), edit))
            {
                _edits.Remove(edit.SourceId);
                if (IsActive && SourceId == edit.SourceId)
                {
                    _error = error;
                    NotifyState();
                    RequestIssues();
                }
            }
        }
    }

    [RelayCommand]
    private Task SyncNowAsync() => CanSync
        ? RunManualSyncAsync(SourceId, push: false)
        : Task.CompletedTask;

    internal RemoteSyncPushTarget? GetPushTarget() =>
        CanPush && SelectedSource is { } source ? new(source.Id, source.Name) : null;

    internal Task<bool> PushNowAsync(RemoteSyncPushTarget target) => target == GetPushTarget()
        ? RunManualSyncAsync(target.SourceId, push: true)
        : Task.FromResult(false);

    private async Task<bool> RunManualSyncAsync(int sourceId, bool push)
    {
        _syncNotice = "";
        _pushNotice = "";
        var result = new RemoteSyncOperationResult(RemoteSyncOutcome.Cancelled);
        bool completed = await RunAsync(async token =>
        {
            result = push ? await sync.PushNowAsync(sourceId, token) : await sync.SyncNowAsync(sourceId, token);
            if (token.IsCancellationRequested || SourceId != sourceId) return;
            string notice = result.Outcome switch
            {
                RemoteSyncOutcome.Succeeded => Text(push ? "RemoteSyncPushCompleted" : "RemoteSyncManualCompleted"),
                RemoteSyncOutcome.NoChanges => Text("RemoteSyncManualNoChanges"),
                RemoteSyncOutcome.Partial => Text("RemoteSyncManualPartial"),
                RemoteSyncOutcome.Cancelled => Text("RemoteSyncManualCancelled"),
                _ => ""
            };
            if (push) _pushNotice = notice;
            else _syncNotice = notice;
            if (result.Problem is { } problem) _error = ProblemText(problem);
        });
        return completed && result.Outcome is RemoteSyncOutcome.Succeeded or RemoteSyncOutcome.NoChanges;
    }

    [RelayCommand]
    private Task SyncSameNameAsync()
    {
        if (!CanManagePlaylists) return Task.CompletedTask;
        _pushNotice = "";
        int sourceId = SourceId;
        return RunAsync(async token =>
        {
            var result = await sync.SyncSameNamePlaylistsAsync(sourceId, token);
            token.ThrowIfCancellationRequested();
            if (SourceId != sourceId) return;
            _sameNameResult = result is { Paired: 0, AlreadyPaired: 0, NeedsChoice: 0, Skipped: 0 }
                ? Text("RemoteSyncSameNameEmpty")
                : Format("RemoteSyncSameNameResult", result.Paired, result.AlreadyPaired, result.NeedsChoice, result.Skipped);
            if (result.AwaitingPermission > 0)
                _sameNameResult += " " + Format("RemoteSyncSameNameAwaitingPermission", result.AwaitingPermission);
        });
    }

    internal async Task<bool> PreparePlaylistManagerAsync(RemoteSyncIssueRow? row = null)
    {
        if (!CanManagePlaylists || row is not null && row.SourceId != SourceId) return false;
        _managerSourceId = SourceId;
        _managerName = row?.Title;
        _managerLocalId = row?.Issue.LocalPlaylistId ?? 0;
        ResetPlaylistManager();
        PlaylistManagerMode = row is null ? PairedPlaylists : PairPlaylists;
        int sourceId = _managerSourceId;
        if (await RunAsync(token => RefreshPlaylistsAsync(sourceId, token)) && IsManagerCurrent)
        {
            if (row is null && !HasPlaylistPairs) PlaylistManagerMode = AddPlaylists;
            return true;
        }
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
        _localCandidates = [];
        _remoteCandidates = [];
        _pullCandidates = [];
        LocalPlaylists = [];
        RemotePlaylists = [];
        PlaylistPairs = [];
        LocalPlaylist = null;
        RemotePlaylist = null;
        SelectedPlaylistPair = null;
        ManagerError = "";
        ManagerNotice = "";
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
        var previousPair = SelectedPlaylistPair;
        string? name = _managerName;
        var local = lists.Local.Where(item => name is null || item.Name == name || item.Id == _managerLocalId).ToArray();
        var remote = lists.Remote.ToArray();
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

        var remoteById = remote.ToDictionary(item => item.Guid, StringComparer.Ordinal);
        PlaylistPairs = local.Where(item => item.IsBound && item.RemoteGuid is { Length: > 0 })
            .Select(item => new RemotePlaylistPairRow(item, remoteById.GetValueOrDefault(item.RemoteGuid!))).ToArray();
        SelectedPlaylistPair = previousPair is null ? null : PlaylistPairs.FirstOrDefault(pair =>
            pair.Local.Id == previousPair.Local.Id && pair.Local.RemoteGuid == previousPair.Local.RemoteGuid);
        _localCandidates = local.Where(item => !item.IsBound || item.IsPendingCreate).ToArray();
        _remoteCandidates = remote.Where(item => !item.IsBound && (name is null || item.Name == name)).ToArray();
        _pullCandidates = _remoteCandidates.Where(item => item.CanImport).ToArray();
        ApplyPlaylistCandidates();
    }

    private void ApplyPlaylistCandidates()
    {
        int previousLocal = LocalPlaylist?.Id ?? _managerLocalId;
        string? previousRemote = RemotePlaylist?.Guid;
        LocalPlaylists = _localCandidates;
        RemotePlaylists = PlaylistManagerMode switch
        {
            PairPlaylists => _remoteCandidates.Where(item => item.CanPair).ToArray(),
            AddPlaylists or PullPlaylists => _pullCandidates,
            _ => _remoteCandidates
        };
        LocalPlaylist = LocalPlaylists.FirstOrDefault(item => item.Id == previousLocal) ?? LocalPlaylists.FirstOrDefault();
        RemotePlaylist = RemotePlaylists.FirstOrDefault(item => item.Guid == previousRemote) ?? RemotePlaylists.FirstOrDefault();
        ResetBinding();
    }

    private static HashSet<string> FindDuplicateNames(IEnumerable<string> names)
    {
        var seen = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        var duplicates = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        foreach (string name in names)
            if (!seen.Add(name)) duplicates.Add(name);
        return duplicates;
    }

    partial void OnLocalPlaylistChanged(RemoteLocalPlaylist? value) => ResetBinding();
    partial void OnSelectedPlaylistPairChanged(RemotePlaylistPairRow? value)
    {
        PlaylistCoverage = "";
        NotifyState();
    }

    partial void OnPlaylistManagerModeChanged(int value)
    {
        PlaylistCoverage = "";
        ApplyPlaylistCandidates();
    }
    partial void OnRemotePlaylistChanged(RemotePlaylistSummary? value)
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
        ? ChangePlaylistAsync(async (id, token) =>
        {
            bool pullOnly = !sync.GetSettings(id).AutoPushEnabled;
            await sync.PublishPlaylistAsync(id, playlist.Id, token);
            if (pullOnly && IsManagerCurrent)
                ManagerNotice = Text("RemoteSyncPublishPendingPush");
        }) : Task.CompletedTask;

    [RelayCommand]
    private Task ImportPlaylistAsync() => CanImportPlaylist && RemotePlaylist is { } playlist
        ? PullSelectedPlaylistsAsync([playlist.Guid]) : Task.CompletedTask;

    [RelayCommand]
    private Task PullAllPlaylistsAsync() => CanPullAllPlaylists
        ? PullSelectedPlaylistsAsync(_pullCandidates.Select(playlist => playlist.Guid).ToArray()) : Task.CompletedTask;

    private Task PullSelectedPlaylistsAsync(string[] guids)
    {
        if (_managerAccountKey is not { } accountKey) return Task.CompletedTask;
        return ChangePlaylistAsync(async (id, token) =>
        {
            int imported = await sync.PullPlaylistsAsync(id, guids, accountKey, token);
            if (imported != 0 && IsManagerCurrent && _managerAccountKey == accountKey)
                ManagerNotice = Format("RemoteSyncPulledPlaylists", imported);
        });
    }

    [RelayCommand]
    private Task PreviewBindingAsync()
    {
        if (!CanPreviewBinding || LocalPlaylist is not { } local || RemotePlaylist is not { } remote) return Task.CompletedTask;
        int sourceId = _managerSourceId;
        return RunAsync(async token =>
        {
            var preview = await sync.PreviewPlaylistAsync(sourceId, local.Id, remote.Guid, token);
            token.ThrowIfCancellationRequested();
            if (!IsManagerCurrent || !ShowPairPlaylists || _managerSourceId != sourceId ||
                LocalPlaylist?.Id != local.Id || RemotePlaylist?.Guid != remote.Guid) return;
            BindingPreview = Format("RemoteSyncBindingPreview", local.Name, FormatTracks(preview.LocalTracks), remote.Name,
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
    private Task CheckPlaylistCoverageAsync()
    {
        if (!CanCheckPlaylistCoverage || SelectedPlaylistPair is not { Remote: { } remote } pair ||
            _managerAccountKey is not { } accountKey) return Task.CompletedTask;

        int sourceId = _managerSourceId;
        PlaylistCoverage = "";
        return RunAsync(async token =>
        {
            var coverage = await sync.CheckPlaylistCoverageAsync(sourceId, pair.Local.Id, remote.Guid, accountKey, token);
            token.ThrowIfCancellationRequested();
            if (!IsManagerCurrent || _managerSourceId != sourceId || _managerAccountKey != accountKey ||
                !ShowPlaylistPairs || SelectedPlaylistPair != pair) return;

            PlaylistCoverage = Format("RemoteSyncPlaylistCoverage", coverage.LocalEntries, coverage.MatchedEntries,
                coverage.LocalEntries - coverage.MatchedEntries, coverage.PresentTargets, coverage.MatchTargets);
        }, manager: true);
    }

    [RelayCommand]
    private Task DetachPlaylistAsync() => CanDetachPlaylist && SelectedPlaylistPair is { Local: { RemoteGuid: { Length: > 0 } guid } local }
        && _managerAccountKey is { Length: > 0 } accountKey
        ? ChangePlaylistAsync((id, token) => sync.DetachPlaylistPairAsync(id, local.Id, guid, accountKey, token)) : Task.CompletedTask;

    internal RemotePlaylistDeleteTarget? GetDeleteTarget() =>
        CanDeleteBoth && SelectedPlaylistPair is { Local: { RemoteGuid: { Length: > 0 } guid } local } pair
        && _managerAccountKey is { Length: > 0 } accountKey
            ? new(_managerSourceId, local.Id, pair.LocalName, guid, pair.RemoteName, accountKey) : null;

    internal Task<bool> DeleteBothAsync(RemotePlaylistDeleteTarget target) => target == GetDeleteTarget()
        ? ChangePlaylistAsync(async (id, token) =>
        {
            await sync.DeletePlaylistPairAsync(id, target.LocalId, target.RemoteGuid, target.AccountKey, token);
            if (SourceId == target.SourceId && !sync.GetSettings(id).AutoPushEnabled)
            {
                _pushNotice = Text("RemoteSyncDeletePendingPush");
                OnPropertyChanged(nameof(PushDescription));
            }
        })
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
                    Issues = issues.Select(issue => new RemoteSyncIssueRow(sourceId, issue, IssueText(issue),
                        IssueAction(issue))).ToArray();
                    NotifyState();
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    logger.LogWarning("Reading media sync issues failed ({ErrorType}).", ex.GetType().Name);
                    if (!token.IsCancellationRequested && SourceId == sourceId)
                    {
                        _issuesReady = true;
                        _error = Text("RemoteSyncError");
                        NotifyState();
                    }
                }
            }
        }
        finally { _readingIssues = false; }
    }

    internal async Task<IReadOnlyList<RemoteTrackChoice>?> GetTrackChoicesAsync(RemoteSyncIssueRow row)
    {
        if (!CanToggle || row.SourceId != SourceId || row.Issue.SongId <= 0) return null;
        IReadOnlyList<RemoteTrackChoice>? tracks = null;
        bool loaded = await RunAsync(async token => tracks = await sync.GetTrackChoicesAsync(row.SourceId, row.Issue.SongId, token));
        return loaded && row.SourceId == SourceId ? tracks : null;
    }

    internal Task ChooseTrackAsync(RemoteSyncIssueRow row, RemoteTrackChoice track) =>
        CanToggle && row.SourceId == SourceId && row.Issue.SongId > 0
            ? RunAsync(token => sync.ChooseTrackAsync(row.SourceId, row.Issue.SongId, track.Guid, token)) : Task.CompletedTask;

    internal Task ResolveIssueAsync(RemoteSyncIssueRow row, RemoteIssueResolution resolution) =>
        CanToggle && row.SourceId == SourceId
            ? RunAsync(token => sync.ResolveIssueAsync(row.SourceId, row.Issue.Id, resolution, token)) : Task.CompletedTask;

    private async Task<bool> RunAsync(Func<CancellationToken, Task> action, bool manager = false)
    {
        if (_running || _panel is not { } panel || !lifecycle.IsReady) return false;
        var token = panel.Token;
        _running = true;
        if (manager)
        {
            ManagerError = "";
            ManagerNotice = "";
        }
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
        catch (RemoteSyncException ex)
        {
            if (!token.IsCancellationRequested) SetError(ProblemText(ex.Failure.ToString()), manager);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Media sync settings operation failed ({ErrorType}).", ex.GetType().Name);
            if (!token.IsCancellationRequested) SetError(Text("RemoteSyncError"), manager);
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
        OnPropertyChanged(nameof(CanEditSyncMode));
        OnPropertyChanged(nameof(CanPush));
        OnPropertyChanged(nameof(SyncModeIndex));
        OnPropertyChanged(nameof(SyncModeDescription));
        OnPropertyChanged(nameof(SyncNowLabel));
        OnPropertyChanged(nameof(PushDescription));
        OnPropertyChanged(nameof(CanManagePlaylists));
        OnPropertyChanged(nameof(CanEditPlaylist));
        OnPropertyChanged(nameof(ShowPlaylistManagerNavigation));
        OnPropertyChanged(nameof(ShowPlaylistPairs));
        OnPropertyChanged(nameof(ShowPlaylistCandidates));
        OnPropertyChanged(nameof(ShowLocalPlaylistCandidates));
        OnPropertyChanged(nameof(ShowAddPlaylists));
        OnPropertyChanged(nameof(ShowPairPlaylists));
        OnPropertyChanged(nameof(ShowPullPlaylists));
        OnPropertyChanged(nameof(ShowNoPullPlaylists));
        OnPropertyChanged(nameof(ShowPullProgress));
        OnPropertyChanged(nameof(HasPlaylistPairs));
        OnPropertyChanged(nameof(HasSelectedPlaylistPair));
        OnPropertyChanged(nameof(HasPlaylistCoverage));
        OnPropertyChanged(nameof(CanCheckPlaylistCoverage));
        OnPropertyChanged(nameof(HasPendingPlaylistCreation));
        OnPropertyChanged(nameof(HasDeleteRestriction));
        OnPropertyChanged(nameof(CanSelectLocalPlaylist));
        OnPropertyChanged(nameof(CanSelectRemotePlaylist));
        OnPropertyChanged(nameof(CanPublishPlaylist));
        OnPropertyChanged(nameof(CanImportPlaylist));
        OnPropertyChanged(nameof(CanPullAllPlaylists));
        OnPropertyChanged(nameof(CanPreviewBinding));
        OnPropertyChanged(nameof(CanBindPlaylist));
        OnPropertyChanged(nameof(CanDetachPlaylist));
        OnPropertyChanged(nameof(CanDeleteBoth));
        OnPropertyChanged(nameof(StatusDescription));
        OnPropertyChanged(nameof(ShowLastFmNotice));
        OnPropertyChanged(nameof(SameNameDescription));
        OnPropertyChanged(nameof(Warning));
        OnPropertyChanged(nameof(HasWarning));
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(CanSelectConnection));
        OnPropertyChanged(nameof(SyncEnabled));
        OnPropertyChanged(nameof(SyncDescription));
        OnPropertyChanged(nameof(IssuesSummary));
        OnPropertyChanged(nameof(HasBindingPreview));
        OnPropertyChanged(nameof(HasManagerError));
        OnPropertyChanged(nameof(HasManagerNotice));
    }

    public static string LocalPlaylistName(string name, bool isBound, bool isPendingCreate) => isPendingCreate
        ? Format("RemoteSyncPendingPlaylistName", name) : isBound ? Format("RemoteSyncBoundPlaylistName", name) : name;

    public static string RemotePlaylistName(string name, bool isBound, bool isOwned, bool isEditable, bool canPair)
    {
        if (!canPair) return Format("RemoteSyncReadOnlyPlaylistName", name);
        if (!isEditable) return Format("RemoteSyncRemotePlaylistPermissionPending", name);
        string label = LocalPlaylistName(name, isBound, false);
        return isOwned ? label : Format("RemoteSyncSharedPlaylistName", label);
    }

    public static string PlaylistChoiceName(string name, string disambiguator) =>
        disambiguator.Length == 0 ? name : $"{name} {disambiguator}";

    public static string LocalPlaylistChoiceName(string name, PlaylistCreationOrigin origin, string disambiguator) =>
        PlaylistPresentation.AccessibleName(PlaylistChoiceName(name, disambiguator), origin);

    public static string RemotePlaylistChoiceName(string name, bool isBound, bool isOwned, bool isEditable, bool canPair, string disambiguator) =>
        PlaylistChoiceName(RemotePlaylistName(name, isBound, isOwned, isEditable, canPair), disambiguator);

    private static string FormatTracks(IReadOnlyList<string> tracks) =>
        tracks.Count == 0 ? Text("RemoteSyncNoTracks") : string.Join("\n",
            tracks.Select(static title => title.Length == 0 ? Text("RemoteSyncUnavailableTrack") : title));

    private static string ProblemText(string? problem) => Text(problem switch
    {
        "Authentication" or "AuthenticationFailed" => "RemoteSyncAuthentication",
        "Forbidden" => "RemoteSyncForbidden",
        "AccountChanged" => "RemoteSyncAccountChanged",
        "Connection" or "ConnectionFailed" => "RemoteSyncConnection",
        "UnknownWriteOutcome" => "RemoteSyncUnknown",
        "InvalidResponse" => "RemoteSyncInvalidResponse",
        "Rejected" => "RemoteSyncRejected",
        _ => "RemoteSyncError"
    });

    private static string IssueText(RemoteSyncIssue issue) => Text(issue.Kind switch
    {
        "SameName" => "RemoteSyncIssueSameName",
        "TrackChoice" => "RemoteSyncIssueTrack",
        "Rename" or "Member" => "RemoteSyncIssuePlaylist",
        "Unavailable" => "RemoteSyncIssueMissing",
        "Verification" => "RemoteSyncIssueVerification",
        "Create" => "RemoteSyncIssueUnknownCreate",
        "Delete" => issue.CanRetry ? "RemoteSyncIssueDelete" : "RemoteSyncIssueDeleteApproval",
        "Favorite" => "RemoteSyncIssueFavorite",
        "Playback" => "RemoteSyncIssueUnknownPlayback",
        _ => "RemoteSyncIssueGeneric"
    });

    private static string IssueAction(RemoteSyncIssue issue) => issue.Kind switch
    {
        "SameName" => Text("RemoteSyncChoosePlaylists"),
        "TrackChoice" => Text("RemoteSyncChooseTrackAction"),
        "Unavailable" when issue.CanKeepLocal => Text("RemoteSyncKeepLocal"),
        "Verification" when issue.CanKeepLocal => Text("RemoteSyncDetachPlaylist"),
        _ when issue.CanKeepLocal || issue.CanUseRemote || issue.CanRetry => Text("RemoteSyncReviewIssue"),
        _ => ""
    };

    private static string Text(string key) => ToolUtils.GetString(key);
    private static string Format(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, Text(key), args);
}
