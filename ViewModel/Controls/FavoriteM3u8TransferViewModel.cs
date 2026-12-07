using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Controls;

internal interface IFavoriteM3u8Dialogs
{
    Task<string?> PickImportFileAsync(CancellationToken token);
    Task<bool> ReviewAsync(FavoriteM3u8ReviewViewModel review, CancellationToken token);
    Task<string?> PickExportFileAsync(CancellationToken token);
    Task ShowDetailsAsync(FavoriteM3u8ReviewViewModel review, CancellationToken token);
}

public sealed class FavoriteM3u8TransferViewModel(
    MusicDatabaseService database, AppViewModel app, AppLifecycle lifecycle, ApplicationTasks tasks,
    ILogger<FavoriteM3u8TransferViewModel> logger, NotificationService notifications) : ObservableObject
{
    private const string ProgressKey = nameof(FavoriteM3u8TransferViewModel);
    private int _countRevision;
    private bool _busy;
    private int? _favoriteCount;
    private IReadOnlyList<FavoriteM3u8Issue> _resultIssues = [];

    public bool CanImport => !_busy && lifecycle.IsReady;
    public bool CanExport => CanImport && _favoriteCount is > 0;
    public bool CanShowDetails => CanImport && HasNoticeDetails;
    public bool HasNoticeDetails => IsNoticeOpen && _resultIssues.Count > 0;

    public bool IsNoticeOpen
    {
        get;
        set
        {
            if (field == value) return;
            if (!value) _resultIssues = [];
            SetProperty(ref field, value);
            OnPropertyChanged(nameof(HasNoticeDetails));
            OnPropertyChanged(nameof(CanShowDetails));
        }
    }
    public string NoticeTitle { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string NoticeMessage { get; private set => SetProperty(ref field, value); } = string.Empty;
    public InfoBarSeverity NoticeSeverity { get; private set => SetProperty(ref field, value); }

    internal async Task RefreshMenuAsync()
    {
        int revision = ++_countRevision;
        SetFavoriteCount(null);
        OnPropertyChanged(nameof(CanImport));
        if (!CanImport) return;
        try
        {
            await tasks.RunAsync(async token =>
            {
                int count = await database.GetFavoriteM3u8CountAsync(token);
                if (revision == _countRevision && !token.IsCancellationRequested) SetFavoriteCount(count);
            });
        }
        catch (OperationCanceledException) when (lifecycle.StoppingToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not count the full favorite library");
            if (revision == _countRevision) PublishFailure("FavoriteM3u8ExportFailed");
        }
    }

    internal Task ImportAsync(IFavoriteM3u8Dialogs dialogs) => RunAsync(async token =>
    {
        string? path = await dialogs.PickImportFileAsync(token);
        if (path is null) return;

        var preview = await WithProgressAsync("FavoriteM3u8Reading",
            () => database.PreviewFavoritesM3u8Async(path, token: token));
        var review = FavoriteM3u8ReviewViewModel.ForImport(preview,
            (mappings, retryToken) => database.PreviewFavoritesM3u8Async(path, mappings, retryToken), logger);
        if (!await dialogs.ReviewAsync(review, token) || !review.CanConfirm) return;
        token.ThrowIfCancellationRequested();

        preview = review.ImportPreview!;
        var result = await WithProgressAsync("FavoriteM3u8Applying",
            () => database.ApplyFavoritesM3u8Async(preview, token));
        if (!app.CanPublishState) return;

        var issues = new List<FavoriteM3u8Issue>(review.Issues.Count + result.Changed);
        issues.AddRange(review.Issues);
        foreach (var item in result.Rejected)
        {
            string reason = ToolUtils.GetString(item.Reason switch
            {
                FavoriteM3u8RejectionReason.Ambiguous => "FavoriteM3u8Ambiguous",
                FavoriteM3u8RejectionReason.UnverifiedRemote => "FavoriteM3u8UnverifiedRemote",
                FavoriteM3u8RejectionReason.VersionChanged => "FavoriteM3u8ReviewVersionChanged",
                FavoriteM3u8RejectionReason.FavoriteChanged => "FavoriteM3u8ReviewFavoriteChanged",
                _ => "FavoriteM3u8Unmatched"
            });
            issues.Add(new(item.Title, item.Path, reason));
        }
        int skipped = issues.Count;
        string summary = string.Format(ToolUtils.GetString("FavoriteM3u8ImportResultCounts"),
            result.Added, result.AlreadyFavorite, skipped, preview.DuplicateCount);
        if (result.Changed > 0) summary += Environment.NewLine + ToolUtils.GetString("FavoriteM3u8Changed");
        ++_countRevision;
        SetFavoriteCount(null);
        ShowNotice("FavoriteM3u8ImportDone", summary,
            skipped > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success, issues);
    }, "FavoriteM3u8ImportFailed");

    internal Task ExportAsync(IFavoriteM3u8Dialogs dialogs)
    {
        if (!CanExport) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var preview = await WithProgressAsync("FavoriteM3u8Reading",
                () => database.PreviewFavoritesM3u8ExportAsync(token));
            SetFavoriteCount(preview.Count);
            if (preview.Count == 0)
            {
                ShowNotice("FavoriteM3u8ExportTitle", ToolUtils.GetString("FavoriteM3u8Empty"),
                    InfoBarSeverity.Informational, []);
                return;
            }

            var review = FavoriteM3u8ReviewViewModel.ForExport(preview);
            if (!await dialogs.ReviewAsync(review, token) || !review.CanConfirm) return;

            string? path = await dialogs.PickExportFileAsync(token);
            if (path is null) return;
            token.ThrowIfCancellationRequested();
            await WithProgressAsync("FavoriteM3u8Writing", () => notifications.CompleteFavoriteExportAsync(path,
                () => database.ExportFavoritesM3u8Async(path, preview, token)));
        }, "FavoriteM3u8ExportFailed");
    }

    internal Task ShowResultDetailsAsync(IFavoriteM3u8Dialogs dialogs)
    {
        if (!CanShowDetails) return Task.CompletedTask;
        var details = FavoriteM3u8ReviewViewModel.ForDetails(NoticeMessage, _resultIssues);
        return RunAsync(token => dialogs.ShowDetailsAsync(details, token), "FavoriteM3u8DetailsFailed");
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation, string errorKey)
    {
        if (!CanImport) return;
        SetBusy(true);
        try { await tasks.RunAsync(operation); }
        catch (OperationCanceledException) when (lifecycle.StoppingToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "Favorite M3U8 operation failed");
            PublishFailure(errorKey);
        }
        finally { SetBusy(false); }
    }

    private async Task<T> WithProgressAsync<T>(string key, Func<Task<T>> operation)
    {
        app.Progress.Begin(ProgressKey, ToolUtils.GetString(key));
        try { return await operation(); }
        finally { app.Progress.Complete(ProgressKey); }
    }

    private void SetFavoriteCount(int? count)
    {
        if (_favoriteCount == count) return;
        _favoriteCount = count;
        OnPropertyChanged(nameof(CanExport));
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanShowDetails));
    }

    private void PublishFailure(string key)
    {
        if (app.CanPublishState)
            ShowNotice("Error", ToolUtils.GetString(key), InfoBarSeverity.Error, []);
    }

    private void ShowNotice(string titleKey, string message, InfoBarSeverity severity, IReadOnlyList<FavoriteM3u8Issue> issues)
    {
        IsNoticeOpen = false;
        _resultIssues = issues;
        NoticeTitle = ToolUtils.GetString(titleKey);
        NoticeMessage = message;
        NoticeSeverity = severity;
        IsNoticeOpen = true;
    }
}
