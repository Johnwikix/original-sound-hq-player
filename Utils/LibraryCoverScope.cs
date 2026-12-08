using Microsoft.UI.Xaml.Controls;
using System;
using System.Runtime.CompilerServices;

namespace WinUIMusicPlayer.Utils;

// A cached library page can remain loaded through a rapid switch. Deactivating the tab
// immediately cancels its requests, independently of the order of Loaded and Unloaded.
internal sealed class LibraryCoverScope
{
    private static readonly ConditionalWeakTable<Page, LibraryCoverScope> Scopes = new();

    internal static LibraryCoverScope? Find(Page page) => Scopes.TryGetValue(page, out var scope) ? scope : null;

    internal static void SetActive(Page page, bool active)
    {
        var scope = Scopes.GetValue(page, static _ => new LibraryCoverScope());
        if (scope.IsActive == active) return;
        scope.IsActive = active;
        scope.Changed?.Invoke();
    }

    internal bool IsActive { get; private set; }
    internal event Action? Changed;
}
