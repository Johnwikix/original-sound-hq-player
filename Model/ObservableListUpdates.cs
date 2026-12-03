using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace WinUIMusicPlayer.Model;

internal static class ObservableListUpdates
{
    public static void Apply<T>(ObservableCollection<T> target, ReadOnlySpan<T> desired) where T : class =>
        TryApply(target, desired, int.MaxValue, useWinUiNotifications: false);

    public static bool TryApplyToSongList<T>(ObservableCollection<T> target, ReadOnlySpan<T> desired) where T : class
    {
        // A large sort can shift many items and invalidate realized containers on each notification.
        const int maxNotifications = 128;
        return TryApply(target, desired, maxNotifications, useWinUiNotifications: true);
    }

    // Inputs contain unique row instances. Keep common rows and emit individual notifications
    // so WinUI can retain its realized items, selection and scroll anchor.
    private static bool TryApply<T>(ObservableCollection<T> target, ReadOnlySpan<T> desired,
        int maxNotifications, bool useWinUiNotifications) where T : class
    {
        int start = 0;
        int shared = Math.Min(target.Count, desired.Length);
        while (start < shared && ReferenceEquals(target[start], desired[start])) start++;
        if (start == target.Count && start == desired.Length) return true;

        int oldEnd = target.Count;
        int newEnd = desired.Length;
        while (oldEnd > start && newEnd > start && ReferenceEquals(target[oldEnd - 1], desired[newEnd - 1]))
        {
            oldEnd--;
            newEnd--;
        }

        if (oldEnd - start == 1 && newEnd - start == 1)
        {
            target[start] = desired[start];
            return true;
        }

        if (start == oldEnd)
        {
            if (newEnd - start > maxNotifications) return false;
            for (int i = start; i < newEnd; i++) target.Insert(i, desired[i]);
            return true;
        }
        if (start == newEnd)
        {
            if (oldEnd - start > maxNotifications) return false;
            for (int i = oldEnd - 1; i >= start; i--) target.RemoveAt(i);
            return true;
        }

        var oldIndices = new Dictionary<T, int>(newEnd - start, ReferenceEqualityComparer.Instance);
        for (int i = start; i < newEnd; i++) oldIndices.Add(desired[i], -1);
        int retained = 0;
        for (int i = start; i < oldEnd; i++)
        {
            var item = target[i];
            if (!oldIndices.ContainsKey(item)) continue;
            oldIndices[item] = i;
            retained++;
        }
        if (useWinUiNotifications && (long)oldEnd + newEnd - 2L * start > maxNotifications)
        {
            long notifications = (long)oldEnd + newEnd - 2L * (start + retained);
            // An item moves forward if an earlier old index follows it in the requested order.
            int nextOldIndex = oldEnd;
            for (int i = newEnd - 1; i >= start && notifications <= maxNotifications; i--)
            {
                int oldIndex = oldIndices[desired[i]];
                if (oldIndex < 0) continue;
                if (oldIndex > nextOldIndex) notifications += 2;
                else nextOldIndex = oldIndex;
            }
            if (notifications > maxNotifications) return false;
        }

        for (int i = oldEnd - 1; i >= start; i--)
        {
            if (!oldIndices.ContainsKey(target[i])) target.RemoveAt(i);
        }

        for (int i = start; i < newEnd; i++)
        {
            var item = desired[i];
            if (oldIndices[item] < 0)
            {
                target.Insert(i, item);
                continue;
            }
            if (ReferenceEquals(target[i], item)) continue;
            // A surviving row can change relative order, e.g. when its sort key was edited in place.
            int previous = i + 1;
            while (!ReferenceEquals(target[previous], item)) previous++;
            if (useWinUiNotifications)
            {
                // WinUI's vector adapter can translate Move into Reset. Use its item-level notifications.
                target.RemoveAt(previous);
                target.Insert(i, item);
            }
            else target.Move(previous, i);
        }
        return true;
    }
}
