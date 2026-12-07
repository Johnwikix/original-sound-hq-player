using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.LastFm;

internal sealed partial class TestWindow
{
    private async Task CheckFavoriteOrderDropAsync()
    {
        await PrepareFavorites();
        var viewModel = _favoritePage!.ViewModel;
        var db = App.Services.GetRequiredService<MusicDatabaseService>();
        string report = Path.Combine(Program.Output, "favorite-order.txt");
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<IReadOnlyList<LastFmFavoriteOrder>>();
        db.TestFavoriteOrder = rows =>
        {
            sent.Add(rows);
            return sent.Count == 1 ? pending.Task : Task.CompletedTask;
        };
        try
        {
            foreach (int count in new[] { 40, 4_096 })
            {
                await _app.FavoriteSongs.ReplaceAllAsync(Enumerable.Range(1, count)
                    .Select(id => new Music { Id = id, Title = $"Favorite {id}", Order = (count - id) * 3, IsFavorite = true }).ToArray());
                await Task.Delay(120);
                var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Rendered(object? _, object args) => rendered.TrySetResult();
                CompositionTarget.Rendering += Rendered;
                try
                {
                    long start = Stopwatch.GetTimestamp();
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    _app.FavoriteSongs.Move(1, 2);
                    Task drop = viewModel.DragItems();
                    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    long used = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    await rendered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    File.AppendAllText(report, $"Favorites {count} visible items: collection move + production drop VM {ms:F2} ms, " +
                        $"first render {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms, {used:N0} allocated B, {sent[^1].Count} order rows.\n");
                    Check(sent[^1].Count == 2, "an ordinary favorite drop submits only changed order slots");
                    if (count == 40)
                    {
                        _app.FavoriteSongs.Move(2, 1);
                        await viewModel.DragItems();
                        Check(sent[^1].Count == 40 && sent[^1][1] == new LastFmFavoriteOrder(2, 114),
                            "a rapid follow-up sends the complete latest rank order while the prior write is pending");
                        pending.SetResult();
                    }
                    await drop;
                }
                finally { CompositionTarget.Rendering -= Rendered; }
            }
            db.TestFavoriteOrder = _ => Task.FromException(new IOException("isolated save failure"));
            _app.FavoriteSongs.Move(2, 1);
            try { await viewModel.DragItems(); }
            catch (IOException) { }
            db.TestFavoriteOrder = rows => { sent.Add(rows); return Task.CompletedTask; };
            _app.FavoriteSongs.Move(1, 3);
            await viewModel.DragItems();
            Check(sent[^1].Count == 4_096 && sent[^1][3].MusicId == 2,
                "the next favorite drop repairs the whole latest order after an unsuccessful write");
            string sort = _app.SelectedSortOption.Tag;
            _app.SelectedSortOption.Tag = "Artist";
            int writes = sent.Count;
            await viewModel.DragItems();
            Check(sent.Count == writes, "the non-default sort is not persisted by dragging");
            _app.SelectedSortOption.Tag = sort;
            File.AppendAllText(report, "PASS ordinary, rapid reordering, previous-write failure, and alternate-sort guard.\n");
        }
        finally
        {
            pending.TrySetResult();
            db.TestFavoriteOrder = null;
        }
    }
}
