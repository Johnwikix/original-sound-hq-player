using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Controls;

public sealed record FavoriteM3u8Issue(string Title, string Path, string Reason);

public sealed class FavoriteM3u8ReviewViewModel : ObservableObject
{
    private readonly Func<IReadOnlyList<FavoriteM3u8PathMapping>, CancellationToken, Task<FavoriteM3u8ImportPreview>>? _previewAgain;
    private readonly ILogger? _logger;
    private readonly int _writableCount;
    private Dictionary<string, string> _mappings = new(StringComparer.OrdinalIgnoreCase);
    internal FavoriteM3u8ImportPreview? ImportPreview { get; private set; }

    public bool IsImport => ImportPreview is not null;
    public string SourcePath => ImportPreview?.SourcePath ?? string.Empty;
    public int NewCount => ImportPreview?.NewCount ?? 0;
    public int AlreadyCount => ImportPreview?.AlreadyFavoriteCount ?? 0;
    public int UnresolvedCount => ImportPreview is { } preview
        ? preview.UnmatchedCount + preview.AmbiguousCount + preview.UnverifiedRemoteCount : 0;
    public string PrimaryText => IsImport
        ? NewCount > 0 ? string.Format(ToolUtils.GetString("FavoriteM3u8MergeCount"), NewCount) : ToolUtils.GetString("FavoriteM3u8Merge")
        : ToolUtils.GetString("FavoriteM3u8ContinueSave");
    public bool CanConfirm => !IsMapping && (IsImport ? NewCount > 0 : _writableCount > 0);
    public string Description { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string DuplicateSummary { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string MappingSummary { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string MappingError { get; private set => SetProperty(ref field, value); } = string.Empty;
    public IReadOnlyList<FavoriteM3u8Issue> Issues { get; private set => SetProperty(ref field, value); } = [];
    public bool HasIssues => Issues.Count > 0;
    public bool IsDetailsExpanded { get; set => SetProperty(ref field, value); }
    public string[] SourceDirectories { get; private set => SetProperty(ref field, value); } = [];
    public string? MappingSource
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(CanMap));
        }
    }
    public bool CanMap => !IsMapping && MappingSource is not null;
    public bool HasMappingOptions => SourceDirectories.Length > 0;
    public bool IsMapping
    {
        get;
        private set
        {
            if (!SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(CanMap));
            OnPropertyChanged(nameof(CanConfirm));
        }
    }

    private FavoriteM3u8ReviewViewModel(int writableCount,
        Func<IReadOnlyList<FavoriteM3u8PathMapping>, CancellationToken, Task<FavoriteM3u8ImportPreview>>? previewAgain = null,
        ILogger? logger = null)
    {
        _writableCount = writableCount;
        _previewAgain = previewAgain;
        _logger = logger;
    }

    internal static FavoriteM3u8ReviewViewModel ForImport(FavoriteM3u8ImportPreview preview,
        Func<IReadOnlyList<FavoriteM3u8PathMapping>, CancellationToken, Task<FavoriteM3u8ImportPreview>> previewAgain,
        ILogger logger)
    {
        var viewModel = new FavoriteM3u8ReviewViewModel(0, previewAgain, logger);
        viewModel.UpdateImport(preview);
        return viewModel;
    }

    internal static FavoriteM3u8ReviewViewModel ForExport(FavoriteM3u8ExportPreview preview) => new(preview.Writable)
    {
        Description = string.Format(ToolUtils.GetString("FavoriteM3u8ExportSummary"), preview.Count, preview.Writable, preview.SkippedItems.Count),
        Issues = preview.SkippedItems.Select(static item => new FavoriteM3u8Issue(item.Title, item.Path ?? string.Empty,
            ToolUtils.GetString("FavoriteM3u8NoLocator"))).ToArray(),
        IsDetailsExpanded = preview.SkippedItems.Count > 0
    };

    internal static FavoriteM3u8ReviewViewModel ForDetails(string description, IReadOnlyList<FavoriteM3u8Issue> issues) => new(0)
    {
        Description = description,
        Issues = issues,
        IsDetailsExpanded = true
    };

    private void UpdateImport(FavoriteM3u8ImportPreview preview)
    {
        ImportPreview = preview;
        Description = NewCount > 0 ? ToolUtils.GetString("FavoriteM3u8MergeSummary") :
            ToolUtils.GetString(UnresolvedCount > 0 ? "FavoriteM3u8NoMatches" : "FavoriteM3u8NoNew");
        DuplicateSummary = preview.DuplicateCount == 0 ? string.Empty :
            string.Format(ToolUtils.GetString("FavoriteM3u8Duplicates"), preview.DuplicateCount);
        Issues = preview.Items.Where(static item => item.Status is FavoriteM3u8ItemStatus.Unmatched or
                FavoriteM3u8ItemStatus.Ambiguous or FavoriteM3u8ItemStatus.UnverifiedRemote)
            .Select(static item => new FavoriteM3u8Issue(item.Title, item.Path, ToolUtils.GetString(item.Status switch
            {
                FavoriteM3u8ItemStatus.Ambiguous => "FavoriteM3u8Ambiguous",
                FavoriteM3u8ItemStatus.UnverifiedRemote => "FavoriteM3u8UnverifiedRemote",
                _ => "FavoriteM3u8Unmatched"
            }))).ToArray();
        string? selectedSource = MappingSource;
        SourceDirectories = CandidateDirectories(preview, _mappings.Keys);
        MappingSource = SourceDirectories.Contains(selectedSource, StringComparer.OrdinalIgnoreCase)
            ? selectedSource : SourceDirectories.FirstOrDefault();

        OnPropertyChanged(nameof(SourcePath));
        OnPropertyChanged(nameof(NewCount));
        OnPropertyChanged(nameof(AlreadyCount));
        OnPropertyChanged(nameof(UnresolvedCount));
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(HasMappingOptions));
    }

    internal async Task MapDirectoryAsync(Func<CancellationToken, Task<string?>> pickFolder, CancellationToken token)
    {
        if (!CanMap || token.IsCancellationRequested || MappingSource is not { } origin || _previewAgain is null) return;
        IsMapping = true;
        MappingError = string.Empty;
        try
        {
            string? target = await pickFolder(token);
            if (target is null) return;
            var mappings = new Dictionary<string, string>(_mappings, StringComparer.OrdinalIgnoreCase) { [origin] = target };
            var updated = await _previewAgain(mappings.Select(static entry => new FavoriteM3u8PathMapping(entry.Key, entry.Value)).ToArray(), token);
            token.ThrowIfCancellationRequested();
            _mappings = mappings;
            UpdateImport(updated);
            MappingSummary = string.Format(ToolUtils.GetString("FavoriteM3u8MappingApplied"), origin, target);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not preview the selected favorite M3U8 directory mapping");
            if (!token.IsCancellationRequested) MappingError = ToolUtils.GetString("FavoriteM3u8MappingFailed");
        }
        finally { IsMapping = false; }
    }

    private static string[] CandidateDirectories(FavoriteM3u8ImportPreview preview, IEnumerable<string> mappedDirectories)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in preview.Items)
        {
            if (item.Status != FavoriteM3u8ItemStatus.Unmatched || item.Path.Contains("://", StringComparison.Ordinal) ||
                !Path.IsPathFullyQualified(item.Path)) continue;
            for (string? directory = Path.GetDirectoryName(item.Path); directory is not null; directory = Path.GetDirectoryName(directory))
                if (!directories.Add(directory)) break;
        }
        directories.UnionWith(mappedDirectories);
        return directories.ToArray();
    }
}
