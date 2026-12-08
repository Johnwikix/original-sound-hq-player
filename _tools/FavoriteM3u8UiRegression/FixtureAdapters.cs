using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.ApplicationModel.Resources;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Model
{
    internal static class AppSettings
    {
        public static ElementTheme ElementTheme => ElementTheme.Default;
    }
}

namespace WinUIMusicPlayer.Utils
{
    public static class BindUtils
    {
        public static Visibility BoolToVisibilityConverter(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        public static bool BoolToBoolReConverter(bool value) => !value;
        public static string DspMasterStatusTextConverter(bool value) => value ? "On" : "Off";
        public static string CheckBoxGlyphConverter(bool value) => value ? "\uE73E" : "\uE739";
    }

    internal static class ToolUtils
    {
        private static readonly ResourceLoader Loader = new();
        public static string GetString(string key) => Loader.GetString(key);
    }
}

namespace WinUIMusicPlayer.ViewModel
{
    public sealed class AppViewModel
    {
        public bool CanPublishState => true;
        public int SpectralEnhancement => 0;
        public ObservableCollection<BassOutputDevice> BassOutputDevices { get; } = new();
        public BassOutputDevice SelectedDevice
        {
            get => field;
            set
            {
                if (value.IsAvailable && BassOutputDevices.Contains(value)) field = value;
            }
        } = null!;
        public Func<Task>? RefreshOutputDevices { get; set; }
        public Task RefreshOutputDevicesAsync() => RefreshOutputDevices?.Invoke() ?? Task.CompletedTask;
        public FixtureProgress Progress { get; } = new();
    }

    public sealed class FixtureProgress
    {
        public void Begin(string key, string text) { }
        public void Complete(string key) { }
    }
}

namespace WinUIMusicPlayer.Services
{
    internal static class FavoriteM3u8Transfer
    {
        internal sealed record Candidate;
    }

    public sealed class MusicDatabaseService
    {
        public int FavoriteCount { get; set; }
        public int ApplyCalls { get; private set; }
        public int SaveCalls { get; private set; }
        public bool FailSave { get; set; }
        public int LastMappingCount { get; private set; }
        public int FavoriteCountReads { get; private set; }

        public async Task<int> GetFavoriteM3u8CountAsync(CancellationToken token = default)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            FavoriteCountReads++;
            return FavoriteCount;
        }

        public Task<FavoriteM3u8ImportPreview> PreviewFavoritesM3u8Async(string path,
            IReadOnlyList<FavoriteM3u8PathMapping>? mappings = null, CancellationToken token = default)
        {
            LastMappingCount = mappings?.Count ?? 0;
            FavoriteM3u8ItemStatus MatchMoved(string drive) =>
                mappings?.Any(pair => pair.SourceDirectory.StartsWith(drive, StringComparison.OrdinalIgnoreCase)) == true
                    ? FavoriteM3u8ItemStatus.New : FavoriteM3u8ItemStatus.Unmatched;
            return Task.FromResult(new FavoriteM3u8ImportPreview(path,
            [
                new("Same song", @"C:\music\known.flac", FavoriteM3u8ItemStatus.AlreadyFavorite),
                new("New song", @"C:\music\new.flac", FavoriteM3u8ItemStatus.New),
                new("Moved track", @"D:\old\artist\moved.flac", MatchMoved("D:")),
                new("Another moved track", @"F:\archive\moved.flac", MatchMoved("F:")),
                new("Unverified track", "https://fixture.invalid/unverified", FavoriteM3u8ItemStatus.UnverifiedRemote)
            ], []));
        }

        public Task<FavoriteM3u8ImportResult> ApplyFavoritesM3u8Async(FavoriteM3u8ImportPreview preview, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            ApplyCalls++;
            FavoriteCount += preview.NewCount - 1;
            return Task.FromResult(new FavoriteM3u8ImportResult(preview.NewCount - 1, preview.AlreadyFavoriteCount,
                (FavoriteM3u8Rejection[])[new("New song", @"C:\music\new.flac", FavoriteM3u8RejectionReason.VersionChanged)]));
        }

        public Task<FavoriteM3u8ExportPreview> PreviewFavoritesM3u8ExportAsync(CancellationToken token = default) =>
            Task.FromResult(new FavoriteM3u8ExportPreview(FavoriteCount - 1,
                [new("No locator", "", FavoriteM3u8ItemStatus.Unmatched)], ""));

        public Task<FavoriteM3u8ExportResult> ExportFavoritesM3u8Async(string path, FavoriteM3u8ExportPreview preview, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (FailSave) throw new IOException("Fixture could not write the file.");
            SaveCalls++;
            return Task.FromResult(new FavoriteM3u8ExportResult(preview.Writable, preview.SkippedItems.Count));
        }
    }
}

namespace WinUIMusicPlayer.Services
{
    public sealed class NotificationService
    {
        public int CompletedExports { get; private set; }

        public async Task<FavoriteM3u8ExportResult> CompleteFavoriteExportAsync(string path, Func<Task<FavoriteM3u8ExportResult>> save)
        {
            var result = await save();
            if (result.Written > 0) CompletedExports++;
            return result;
        }
    }

    public sealed class EditorSessions
    {
        public IDisposable Attach(Func<Task> stop) => new Session();

        private sealed class Session : IDisposable
        {
            public void Dispose() { }
        }
    }

    public sealed class LibraryNavigationService
    {
        public Task ShowEqualizerAsync() => Task.CompletedTask;
    }
}

namespace WinUIMusicPlayer.ViewModel.Controls
{
    using CommunityToolkit.Mvvm.ComponentModel;
    using CommunityToolkit.Mvvm.Input;

    public sealed class DspSettingsViewModel(WinUIMusicPlayer.ViewModel.AppViewModel app) : ObservableObject
    {
        public WinUIMusicPlayer.ViewModel.AppViewModel AppViewModel => app;
        public bool CanEditCorrection => false;
        public bool ClubPresetEditable => true;
        public bool EffectsActive => true;
        public bool GraphicEqPresetEditable => true;
        public bool HasCustomPlaybackRate => false;
        public bool MasterEnabled => true;
        public bool PlaybackRateEditable => true;
        public int PlaybackRateIndex => 0;
        public string PlaybackRateText => "1x";
        public bool QuickPresetEditable => true;
        public int QuickPresetIndex { get; set; }
        public bool StereoImagePresetEditable => true;
        public IRelayCommand ToggleMasterCommand { get; } = new RelayCommand(static () => { });
        public static string GetPlaybackRateOptionText(int index) => index.ToString();
        public Task OnViewLoadedAsync(bool trackCorrectionDevices) => Task.CompletedTask;
        public Task OnViewUnloadedAsync() => Task.CompletedTask;
        public Task StartTrackingCorrectionDevicesAsync() => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public void SelectPlaybackRate(int index) { }
        public void SelectUpsampling(int index) { }
    }
}

namespace WinUIMusicPlayer.View.SubView
{
    using WinUIMusicPlayer.ViewModel.Controls;

    internal static class ConvolutionCurveDialog
    {
        internal static Task ShowEditorAsync(DspSettingsViewModel viewModel, FrameworkElement owner) =>
            Task.CompletedTask;
    }
}
