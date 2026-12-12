using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.View;

internal sealed partial class TestWindow
{
    private readonly List<WeakReference<Page>> _cachePages = [];
    private readonly ConditionalWeakTable<Page, CacheSentinel> _cacheSentinels = new();
    private int _cacheCreated;
    private int _detailsCreatedDuringBrowse;
    private static int _cacheFinalized;
    private sealed class CacheSentinel { ~CacheSentinel() => Interlocked.Increment(ref _cacheFinalized); }

    private void ObserveCachePage(Page page)
    {
        if (_cacheSentinels.TryGetValue(page, out _)) return;
        _cacheSentinels.Add(page, new CacheSentinel());
        _cachePages.Add(new(page));
        _cacheCreated++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task CycleLibrary()
    {
        _shell.NavigateToMusicBrowsePage();
        await Wait(() => _shell.CurrentLibraryPage?.IsLoaded == true && ActiveTab is Page);
        ObserveCachePage(_shell.CurrentLibraryPage!);
        ObserveCachePage((Page)ActiveTab);
        for (int i = 0; i < 4; i++)
        {
            foreach (string tag in new[] { "favourite", "album", "artist", "song" })
            {
                _shell.CurrentLibraryPage!.SelectBarItem(tag);
                await Task.Delay(120);
                ObserveCachePage((Page)ActiveTab);
                if (i == 0 && ActiveTab is AlbumPage or ArtistPage && ((ILibraryTab)ActiveTab).Views.Detail is not null)
                    _detailsCreatedDuringBrowse++;
                if (Environment.GetEnvironmentVariable("LIBRARY_SCROLL_MEMORY") == "1")
                {
                    var name = tag switch { "album" => "AlbumGridView", "artist" => "ArtistsGridView", _ => "MusicListView" };
                    var list = (ListViewBase)((Page)ActiveTab).FindName(name);
                    var scroll = Find<ScrollViewer>(list);
                    scroll.ChangeView(null, scroll.ScrollableHeight * (i + 1) / 5, null, true);
                    await Task.Delay(110);
                }
            }
        }
        _shell.ShellFrame.Navigate(typeof(FolderBrowsePage));
        await Task.Delay(250);
    }

    private async Task CheckNavigationCacheMemory()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        int rounds = Environment.GetEnvironmentVariable("LIBRARY_SCROLL_MEMORY") == "1" ? 12 : 5;
        File.WriteAllText(Path.Combine(Program.Output, "memory.jsonl"), "");
        for (int i = 0; i < rounds; i++)
        {
            await CycleLibrary();
            await Task.Delay(LibraryExpiryWait);
            Check(!_shell.ShellFrame.HasPendingPage, "inactive browser expires without forced collection");
            process.Refresh();
            var state = new { Round = i, Created = _cacheCreated, Alive = _cachePages.Count(p => p.TryGetTarget(out _)),
                Finalized = _cacheFinalized, Pages = _cachePages.Select(p => p.TryGetTarget(out var page) ? page.GetType().Name : null).Where(x => x is not null).ToArray(), Managed = GC.GetTotalMemory(false), Private = process.PrivateMemorySize64,
                WorkingSet = process.WorkingSet64, Gen2 = GC.CollectionCount(2), Handles = process.HandleCount,
                Allocated = GC.GetTotalAllocatedBytes(false), PauseMs = GC.GetTotalPauseDuration().TotalMilliseconds,
                BrowseDetails = _detailsCreatedDuringBrowse, ForegroundViolations = _foregroundViolations };
            File.AppendAllText(Path.Combine(Program.Output, "memory.jsonl"), JsonSerializer.Serialize(state) + Environment.NewLine);
        }
        Check(_cacheCreated == rounds * 5, "each expired browser and its four tabs are reconstructed");
        Check(_detailsCreatedDuringBrowse == 0, "grid-only navigation keeps all details deferred");
        Check(_foregroundViolations == 0, "cache probe stays outside the foreground");
    }
}
