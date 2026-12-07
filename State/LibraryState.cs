using System;
using System.Collections.Generic;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.State;

/// <summary>音乐库的规范集合与版本；后台结果在 UI 线程提交后递增版本。</summary>
public sealed class LibraryState
{
    public List<Music> Songs { get; private set; } = [];
    internal long SnapshotGeneration { get; private set; }
    internal void MarkSnapshotReplacement() => SnapshotGeneration++;
    public long Version { get; private set; }
    public void Replace(List<Music> songs)
    {
        Songs = songs;
        MarkSnapshotReplacement();
        NotifyChanged();
    }
    public void NotifyChanged() => Version++;

    internal static void RestoreTrackOrder(List<Music> tracks)
    {
        for (int i = 1; i < tracks.Count; i++)
        {
            if (CompareTracks(tracks[i - 1], tracks[i]) <= 0) continue;
            tracks.Sort(CompareTracks);
            return;
        }
    }

    private static int CompareTracks(Music left, Music right)
    {
        int titleOrder = CompareTitles(left.Title, right.Title);
        return titleOrder != 0 ? titleOrder : left.Id.CompareTo(right.Id);
    }

    private static int CompareTitles(string? left, string? right)
    {
        if (left is null || right is null) return string.CompareOrdinal(left, right);
        int sharedPrefix = left.AsSpan().CommonPrefixLength(right.AsSpan());
        if (sharedPrefix == Math.Min(left.Length, right.Length)) return left.Length.CompareTo(right.Length);
        int leftChar = left[sharedPrefix];
        int rightChar = right[sharedPrefix];
        // SQLite BINARY compares UTF-8, where supplementary characters follow every BMP character.
        if (char.IsHighSurrogate((char)leftChar)) leftChar += 0x10000;
        if (char.IsHighSurrogate((char)rightChar)) rightChar += 0x10000;
        return leftChar.CompareTo(rightChar);
    }

    internal static void ApplyChangedRows<T>(List<T> list, List<int> changedIds, List<T> rows,
        Func<T, int> getId, Func<T, T, T>? preserve = null) where T : class
    {
        var changed = new Dictionary<int, T?>(changedIds.Count);
        foreach (int id in changedIds) changed[id] = null;
        foreach (var row in rows) changed[getId(row)] = row;

        int kept = 0;
        for (int i = 0; i < list.Count; i++)
        {
            var current = list[i];
            if (!changed.Remove(getId(current), out var replacement)) list[kept++] = current;
            else if (replacement is not null) list[kept++] = preserve?.Invoke(current, replacement) ?? replacement;
        }
        list.RemoveRange(kept, list.Count - kept);
        foreach (var row in changed.Values)
            if (row is not null) list.Add(row);
    }
}
