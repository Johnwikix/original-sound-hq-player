using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace WinUIMusicPlayer
{
    // The fixture hosts the production property window without loading the main application's theme settings.
    public class CoverFixtureMainWindow : Window
    {
        public event EventHandler? themeChanged { add { } remove { } }
        public event EventHandler? styleChanged { add { } remove { } }
        public event EventHandler? customStyleChanged { add { } remove { } }
        public event EventHandler<bool>? backdropInputState { add { } remove { } }
    }
}

namespace WinUIMusicPlayer.Model
{
    public static class AppData
    {
        public static Type? CurrentPage { get; set; }
    }
}

namespace WinUIMusicPlayer.Helper
{
    public sealed class ThemeStyleHelper
    {
        public ThemeStyleHelper(Window window, AppWindow appWindow) { }
        public void SetAppStyle() { }
        public void SetAppTheme() { }
        public void UpdateBackdropActiveState(bool active) { }
        public void ChangeCustomAcrylicStyle() { }
    }
}

namespace WinUIMusicPlayer.Utils
{
    public static class ApplicationFont
    {
        public static bool GetIsEnabled(DependencyObject target) => false;
        public static void SetIsEnabled(DependencyObject target, bool enabled) { }
    }
}
