#if LIBRARY_COVER_CHECK
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.View.Controls
{
    public sealed class EmptyLibraryControl : ContentControl { }
    public sealed class TrackBadges : ContentControl
    {
        public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(nameof(Music), typeof(Music), typeof(TrackBadges), new PropertyMetadata(null));
        public Music Music { get => (Music)GetValue(MusicProperty); set => SetValue(MusicProperty, value); }
        public Thickness BadgePadding { get; set; }
    }
}

namespace WinUIMusicPlayer.Utils
{
    public static class BindUtils
    {
        public static string AlbumSongsConverter(string value) => "";
        public static bool BoolToBoolReConverter(bool value) => !value;
        public static double BoolToOpacityReConverter(bool value) => value ? 0 : 1;
        public static double BoolToOpacityConverter(bool value) => value ? 1 : 0;
        public static Visibility BoolToVisibilityReConverter(bool value) => BoolToVisibilityConverter(!value);
        public static double MusicRowOpacity(bool value) => value ? 1 : .45;
        public static string IsExistOnDeviceGlyphConverter(int value) => "";
        public static string FavouriteGlyphConverter(bool value) => value ? "\uEB51" : "\uEB52";
        public static Visibility BoolToVisibilityConverter(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        public static string TimeSpanToTextConverter(TimeSpan value) => value.ToString();
        public static string MusicSourceGlyph(bool remote, bool offline, bool cached) => "\uE8B7";
    }

    // The visibility fixture never reads a cache or a file. CoverRequest still captures the real version.
    internal static class LocalCoverSource
    {
        internal static bool IsKnownCacheCurrent(string path, string stamp, long ticks) => false;
        internal static object GetAudioState(string path) => throw new NotSupportedException();
        internal static object GetDirectoryState(string directory, bool verifyContent, CancellationToken token) =>
            throw new NotSupportedException();
        internal static bool IsCacheCurrent(object audio, object directory, string stamp, long ticks, string cache) =>
            throw new NotSupportedException();
    }

    internal static class CoverLoadQueue
    {
        internal readonly record struct RequestEvent(long Timestamp, int Id, int Size, string Action);
        internal static readonly List<RequestEvent> Events = [];
        internal static bool Hold { get; set; }
        internal static readonly List<CancellationToken> HeldTokens = [];
        internal readonly record struct CoverArtwork(ImageSource? Source, Windows.UI.Color EdgeColor, CoverRequest? Version);
        internal static event Action? CoverSizeChanged { add { } remove { } }
        internal static int CoverSize => 24;
        internal static int GetPhysicalSize(double width, double height, double scale, int minimum) =>
            Math.Max(minimum, (int)Math.Ceiling(Math.Max(width, height) * scale));

        internal static async Task<CoverArtwork> EnqueueVisibleAsync(CoverRequest version, DispatcherQueue queue,
            CancellationToken token, int size, bool prioritize, bool readColor, bool foreground = false)
        {
            Events.Add(new(Stopwatch.GetTimestamp(), version.Id, size, "request"));
            if (Hold) HeldTokens.Add(token);
            try
            {
                await Task.Delay(Hold ? Timeout.Infinite : 95, token);
                var source = new WriteableBitmap(size, size);
                using var pixels = source.PixelBuffer.AsStream();
                var data = new byte[size * size * 4];
                Array.Fill(data, (byte)216);
                for (int i = 3; i < data.Length; i += 4) data[i] = 255;
                pixels.Write(data);
                source.Invalidate();
                Events.Add(new(Stopwatch.GetTimestamp(), version.Id, size, "complete"));
                return new CoverArtwork(source, Colors.Red, version);
            }
            catch (OperationCanceledException)
            {
                Events.Add(new(Stopwatch.GetTimestamp(), version.Id, size, "cancel"));
                throw;
            }
        }
    }
}

namespace WinUIMusicPlayer.Services
{
    internal static class MusicGroupCommands
    {
        internal static IList<MenuModel> CreateMenu(Music group, bool isArtist) => [];
    }
}
#endif
