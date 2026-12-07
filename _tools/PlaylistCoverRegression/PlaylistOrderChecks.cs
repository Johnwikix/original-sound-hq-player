using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.View;

namespace WinUIMusicPlayer;

internal static class PlaylistOrderChecks
{
    public static async Task RunAsync(PlayListPage page, string output)
    {
        var playlists = page.ViewModel.AppViewModel.AllPlayList;
        var library = new LibraryState();
        var music = Enumerable.Range(1, 10_000).Select(i => new Music { Id = i }).ToList();
        library.Replace(music);
        var queries = new LibraryQueries(library);
        playlists.Clear();
        for (int i = 1; i <= 48; i++) playlists.Add(new() { Id = i, SortOrder = i, Name = "Playlist " + i });
        var mappings = Enumerable.Range(1, 160_000).Select(i => new PlayListMusic
        {
            PlayListId = 1 + i % playlists.Count, MusicId = 1 + i % music.Count, Order = i
        }).ToList();
        PlaylistSummaryProjection.Refresh(playlists, mappings, queries);
        await FrameAsync();
        await RunDatasetAsync(384);
        await RunDatasetAsync(mappings.Count);

        async Task RunDatasetAsync(int size)
        {
            var activeMappings = mappings.GetRange(0, size);
            PlaylistSummaryProjection.Refresh(playlists, activeMappings, queries);
            var originalCover = playlists[0].CoverMusic;
            int coverChanges = 0;
            var moving = playlists[0];
            void CoverChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(PlayList.CoverMusic)) coverChanges++;
            }

            moving.PropertyChanged += CoverChanged;
            try
            {
                // Replay the native collection edits against the same rendered GridView and summary code.
                var before = await MeasureAsync(fixedHandler: false, from: 0, to: 6);
                var after = await MeasureAsync(fixedHandler: true, from: 6, to: 0);
                File.AppendAllText(output, $"Playlist drop {size:N0} mappings " +
                    $"baseline {before.summaries} scans/{before.menus} menus, {before.sync:F2} ms synchronous, {before.frame:F2} ms first render, {before.allocated:N0} B. " +
                    $"fixed {after.summaries} scans/{after.menus} menus, {after.sync:F2} ms synchronous, {after.frame:F2} ms first render, {after.allocated:N0} B.\n");
                if (before.summaries != 2 || before.menus != 2 || after.summaries != 0 || after.menus != 1 ||
                    !ReferenceEquals(playlists[0], moving) || !ReferenceEquals(moving.CoverMusic, originalCover) || coverChanges != 0)
                    throw new InvalidOperationException("Drop invalidated cover data or failed to publish the final playlist order.");

                int membershipRefreshes = 0;
                var tracker = new PlaylistCollectionChanges(() => membershipRefreshes++, () => { });
                void Track(object? _, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) => tracker.Changed(args);
                playlists.CollectionChanged += Track;
                tracker.BeginReorder();
                playlists.Add(new() { Id = 500, Name = "Added while reordering" });
                tracker.EndReorder();
                playlists.CollectionChanged -= Track;
                playlists.RemoveAt(playlists.Count - 1);
                if (membershipRefreshes != 1) throw new InvalidOperationException("An actual membership change was lost during a drag.");
            }
            finally { moving.PropertyChanged -= CoverChanged; }

            async Task<(int summaries, int menus, double sync, double frame, long allocated)> MeasureAsync(bool fixedHandler, int from, int to)
            {
                int summaries = 0, menus = 0;
                void Refresh()
                {
                    summaries++;
                    PlaylistSummaryProjection.Refresh(playlists, activeMappings, queries);
                }
                var tracker = new PlaylistCollectionChanges(Refresh, () => menus++);
                void Changed(object? _, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
                {
                    if (fixedHandler) tracker.Changed(args);
                    else { Refresh(); menus++; }
                }
                playlists.CollectionChanged += Changed;
                var frame = FrameAsync();
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                if (fixedHandler) tracker.BeginReorder();
                var row = playlists[from];
                playlists.RemoveAt(from);
                playlists.Insert(to, row);
                if (fixedHandler) tracker.EndReorder();
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                playlists.CollectionChanged -= Changed;
                await frame;
                return (summaries, menus, elapsed, Stopwatch.GetElapsedTime(start).TotalMilliseconds, bytes);
            }
        }
    }

    private static async Task FrameAsync()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Render(object? sender, object args) => source.TrySetResult();
        CompositionTarget.Rendering += Render;
        try { await source.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { CompositionTarget.Rendering -= Render; }
    }
}
