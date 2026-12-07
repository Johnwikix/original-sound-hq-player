using System.Collections.Generic;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.Model;

public enum FavoriteM3u8ItemStatus { New, AlreadyFavorite, Duplicate, Unmatched, Ambiguous, UnverifiedRemote }

public sealed record FavoriteM3u8Item(string Title, string Path, FavoriteM3u8ItemStatus Status);
public sealed record FavoriteM3u8PathMapping(string SourceDirectory, string TargetDirectory);
public enum FavoriteM3u8RejectionReason { Unmatched, Ambiguous, UnverifiedRemote, VersionChanged, FavoriteChanged }
public sealed record FavoriteM3u8Rejection(string Title, string Path, FavoriteM3u8RejectionReason Reason);
public sealed record FavoriteM3u8ImportResult(int Added, int AlreadyFavorite, IReadOnlyList<FavoriteM3u8Rejection> Rejected)
{
    public int Changed => Rejected.Count;
}
public sealed record FavoriteM3u8ExportResult(int Written, int Skipped);

public sealed class FavoriteM3u8ImportPreview
{
    internal FavoriteM3u8ImportPreview(string sourcePath, List<FavoriteM3u8Item> items,
        List<FavoriteM3u8Transfer.Candidate> candidates)
    {
        SourcePath = sourcePath;
        Items = items.AsReadOnly();
        Candidates = candidates.AsReadOnly();
        var counts = new int[(int)FavoriteM3u8ItemStatus.UnverifiedRemote + 1];
        foreach (var item in items) counts[(int)item.Status]++;
        NewCount = counts[(int)FavoriteM3u8ItemStatus.New];
        AlreadyFavoriteCount = counts[(int)FavoriteM3u8ItemStatus.AlreadyFavorite];
        DuplicateCount = counts[(int)FavoriteM3u8ItemStatus.Duplicate];
        UnmatchedCount = counts[(int)FavoriteM3u8ItemStatus.Unmatched];
        AmbiguousCount = counts[(int)FavoriteM3u8ItemStatus.Ambiguous];
        UnverifiedRemoteCount = counts[(int)FavoriteM3u8ItemStatus.UnverifiedRemote];
    }

    public string SourcePath { get; }
    public IReadOnlyList<FavoriteM3u8Item> Items { get; }
    public int NewCount { get; }
    public int AlreadyFavoriteCount { get; }
    public int DuplicateCount { get; }
    public int UnmatchedCount { get; }
    public int AmbiguousCount { get; }
    public int UnverifiedRemoteCount { get; }
    internal IReadOnlyList<FavoriteM3u8Transfer.Candidate> Candidates { get; }
}

public sealed class FavoriteM3u8ExportPreview
{
    internal FavoriteM3u8ExportPreview(int writable, List<FavoriteM3u8Item> skipped, string content)
    {
        Writable = writable;
        SkippedItems = skipped.AsReadOnly();
        Content = content;
    }

    public int Count => Writable + SkippedItems.Count;
    public int Writable { get; }
    public IReadOnlyList<FavoriteM3u8Item> SkippedItems { get; }
    internal string Content { get; }
}
