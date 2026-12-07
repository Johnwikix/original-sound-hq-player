using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>A drag can report a move or temporarily remove and reinsert the same playlist.</summary>
internal sealed class PlaylistCollectionChanges(Action refreshSummaries, Action refreshMenus)
{
    private Dictionary<PlayList, int>? _membershipChanges;
    private bool _reordering, _changed, _reset;

    internal void BeginReorder() => _reordering = true;

    internal void Changed(NotifyCollectionChangedEventArgs args)
    {
        if (!_reordering)
        {
            if (args.Action != NotifyCollectionChangedAction.Move) refreshSummaries();
            refreshMenus();
            return;
        }

        _changed = true;
        if (args.Action == NotifyCollectionChangedAction.Reset) _reset = true;
        if (_reset || args.Action == NotifyCollectionChangedAction.Move) return;
        TrackMembership(args.OldItems, -1);
        TrackMembership(args.NewItems, 1);
    }

    internal void EndReorder()
    {
        if (!_reordering) return;
        bool summariesChanged = _reset || _membershipChanges is { Count: > 0 };
        bool menusChanged = _changed;
        _reordering = _changed = _reset = false;
        _membershipChanges?.Clear();
        if (summariesChanged) refreshSummaries();
        if (menusChanged) refreshMenus();
    }

    private void TrackMembership(IList? items, int delta)
    {
        if (items is null) return;
        var changes = _membershipChanges ??= new(ReferenceEqualityComparer.Instance);
        foreach (PlayList item in items)
        {
            int net = changes.GetValueOrDefault(item) + delta;
            if (net == 0) changes.Remove(item);
            else changes[item] = net;
        }
    }
}
