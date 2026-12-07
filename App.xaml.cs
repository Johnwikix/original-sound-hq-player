using H.NotifyIcon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Globalization;
using Serilog;
using Serilog.Events;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.NavigationService;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Controls;
using WinUIMusicPlayer.ViewModel.Pages;
using WinUIMusicPlayer.WebService;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WinUIMusicPlayer
{
    internal static class ApplicationHost
    {
        internal static readonly string LogDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OriginalSoundPlayer", "Logs");

        private static bool IsAnalysisFailure(LogEvent entry) =>
            entry.Properties.TryGetValue("SourceContext", out var context) &&
            context is ScalarValue { Value: string category } &&
            category == typeof(Services.AudioAnalysis.AudioAnalysisFailureLog).FullName;

        internal static Serilog.Core.Logger CreateFileLogger(string logDirectory)
        {
            Directory.CreateDirectory(logDirectory);
            return new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.Logger(config => config.Filter.ByExcluding(IsAnalysisFailure).WriteTo.File(
                    Path.Combine(logDirectory, "WinUIMusicPlayer-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 30,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}"))
                .WriteTo.Logger(config => config.Filter.ByIncludingOnly(IsAnalysisFailure).WriteTo.File(
                    Path.Combine(logDirectory, "AudioAnalysisFailures-.log"),
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: 2 * 1024 * 1024,
                    rollOnFileSizeLimit: true,
                    retainedFileCountLimit: 14,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}"))
                .CreateLogger();
        }

        internal static IHost Build(AudioProcessService audio) => Host.CreateDefaultBuilder()
            .ConfigureLogging((context, logging) =>
            {
                logging.ClearProviders();
                Serilog.Log.Logger = CreateFileLogger(LogDirectory);
                logging.AddSerilog(Serilog.Log.Logger);
                // 设置日志级别
                logging.SetMinimumLevel(LogLevel.Information);
                logging.AddFilter("Microsoft", LogLevel.Warning);
                logging.AddFilter("System", LogLevel.Warning);
                logging.AddFilter("WinUIMusicPlayer", LogLevel.Information);
            })
             .ConfigureServices((context, services) =>
             {
                 services.AddHostedService<AppInitializerService>();
                 services.AddSingleton<AppLifecycle>();
                 services.AddSingleton<WinUIMusicPlayer.State.AppState>();
                 services.AddSingleton(sp => sp.GetRequiredService<WinUIMusicPlayer.State.AppState>().Library);
                 services.AddSingleton<LibraryQueries>();
                 services.AddSingleton<LibraryProjectionService>();
                 services.AddSingleton<PlaybackProgressService>();
                 services.AddSingleton<PlaybackCoordinator>();
                 services.AddSingleton<WinUIMusicPlayer.Services.LastFm.LastFmApiClient>();
                 services.AddSingleton<WinUIMusicPlayer.Services.LastFm.ILastFmCredentialVault, WinUIMusicPlayer.Services.LastFm.WindowsLastFmCredentialVault>();
                 services.AddSingleton<WinUIMusicPlayer.Services.LastFm.ILastFmStore, WinUIMusicPlayer.Services.LastFm.LastFmStore>();
                 services.AddSingleton(sp => new WinUIMusicPlayer.Services.LastFm.LastFmFavoriteStore(
                     sp.GetRequiredService<MusicDatabaseService>().GetDbConnection,
                     new System.Collections.Generic.HashSet<string>(AppData.UnknownArtists) { ToolUtils.GetString("UnknownArtist") },
                     static (db, change) => RemoteSyncStore.RecordFavoriteEdit(db, change.MusicId, change.Loved),
                     static (db, changes) => RemoteSyncStore.RecordFavoriteAdds(db, changes.Select(static change => change.MusicId).ToArray())));
                 services.AddSingleton<WinUIMusicPlayer.Services.LastFm.LastFmService>();
                 services.AddSingleton<WinUIMusicPlayer.Services.LastFm.LastFmPlaybackBridge>();
                 services.AddSingleton<WinUIMusicPlayer.Services.LastFm.ILastFmHistorySource>(sp =>
                     new WinUIMusicPlayer.Services.LastFm.SqliteLastFmHistorySource(
                         sp.GetRequiredService<MusicDatabaseService>().GetDbConnection,
                         new System.Collections.Generic.HashSet<string>(AppData.UnknownArtists) { ToolUtils.GetString("UnknownArtist") },
                         new System.Collections.Generic.HashSet<string>(AppData.UnknownAlbums) { ToolUtils.GetString("UnknownAlbum") }));
                 services.AddSingleton<LastFmSettingsViewModel>();
                 services.AddSingleton<WinUIMusicPlayer.Services.WebDav.WebDavTransport>();
                 services.AddSingleton<WinUIMusicPlayer.Services.WebDav.RemoteAudioCache>();
                 services.AddSingleton<WebDavLibraryService>();
                 services.AddSingleton<WinUIMusicPlayer.Services.RemoteSources.IRemoteSyncApi, WinUIMusicPlayer.Services.RemoteSources.RemoteSyncApi>();
                 services.AddSingleton(sp => new RemoteSyncService(sp.GetRequiredService<MusicDatabaseService>(),
                     sp.GetRequiredService<WebDavLibraryService>(), sp.GetRequiredService<WinUIMusicPlayer.Services.RemoteSources.IRemoteSyncApi>(),
                     sp.GetRequiredService<ILogger<RemoteSyncService>>()));
                 services.AddSingleton<WinUIMusicPlayer.Services.RemoteSync.RemotePlaybackBridge>();
                 services.AddSingleton<RemoteSyncViewModel>();
                 services.AddSingleton<WebDavSourcesViewModel>();
                 services.AddSingleton<RemotePlaybackService>();
                 services.AddSingleton<ApplicationTasks>();
                 services.AddSingleton<UsbExportCoordinator>();
                 services.AddSingleton<SettingsCoordinator>();
                 services.AddSingleton<ApplicationFontService>();
                 services.AddSingleton<HotKeyService>();
                 services.AddSingleton<ShellService>();
                 services.AddSingleton<LibraryTrackActions>();
                 services.AddSingleton<LyricsLoader>();
                 services.AddSingleton<CoverPresentationService>();
                 services.AddSingleton<SettingsActions>();
                 services.AddSingleton<LibraryBrowseCoordinator>();
                 services.AddSingleton<EditorSessions>();
                 services.AddSingleton<OutputDeviceService>();
                 services.AddSingleton<LyricsPresentationService>();
                 services.AddSingleton<SettingsSnapshotFactory>();
                 services.AddSingleton<StartupCoordinator>();
                 services.AddSingleton<ShutdownCoordinator>();
                 services.AddSingleton(audio);
                 services.AddSingleton<PlaybackStatePersistence>();
                 services.AddSingleton<PlaybackCheckpointCoordinator>();
                 services.AddSingleton<PlaybackCommands>();
                 services.AddSingleton<OneShotPlaybackService>();
                 services.AddSingleton<TrayViewModel>();
                 services.AddSingleton<LibraryWatcherService>();
                 services.AddSingleton<AudioSettingsSynchronizer>();
                 services.AddSingleton<AudioConversionViewModel>();
                 services.AddHostedService<MetadataWriteService>();
                 services.AddTransient<INavigationService, NavigationService>();
                 services.AddSingleton(sp => new LibraryNavigationService(
                     () => sp.GetRequiredService<MainPage>(), sp.GetRequiredService<ILogger<LibraryNavigationService>>()));
                 services.AddSingleton<INavigationServiceFactory, NavigationServiceFactory>();
                 services.AddSingleton<MainWindow>();
                 services.AddSingleton<MainPage>();
                 services.AddSingleton<PlayingDetailPage>(sp =>
                 {
                     var page = new PlayingDetailPage(sp.GetRequiredService<PlayingDetailViewModel>());
                     sp.GetRequiredService<ShutdownCoordinator>().RegisterCleanup(page.Dispose);
                     return page;
                 });
                 services.AddSingleton<MainViewModel>();
                 services.AddSingleton<AppViewModel>();
                 services.AddSingleton<MusicBrowseViewModel>();
                 services.AddSingleton<DesktopLyricsViewModel>();
                 services.AddSingleton<AddFolderViewModel>();
                 services.AddSingleton<IMusicDetailsEditorFactory, MusicDetailsEditorFactory>();
                 services.AddSingleton<ISpectrogramService, SpectrogramService>();
                 services.AddSingleton<WinUIMusicPlayer.Services.AudioAnalysis.AudioAnalysisService>();
                 services.AddSingleton<WinUIMusicPlayer.Services.LastFm.LastFmRecommendationService>();
                 services.AddSingleton<WinUIMusicPlayer.Services.AudioAnalysis.IAudioAnalysisSettingsSource>(sp => sp.GetRequiredService<WinUIMusicPlayer.Services.AudioAnalysis.AudioAnalysisService>());
                 services.AddSingleton<WinUIMusicPlayer.ViewModel.Pages.AnalysisSettingsViewModel>();
                 services.AddSingleton<WinUIMusicPlayer.Services.Recommendations.IAudioRecommendationSource>(sp => sp.GetRequiredService<WinUIMusicPlayer.Services.AudioAnalysis.AudioAnalysisService>());
                 services.AddSingleton<WinUIMusicPlayer.Services.Recommendations.ICommunityRecommendationSource>(sp => sp.GetRequiredService<WinUIMusicPlayer.Services.LastFm.LastFmRecommendationService>());
                 services.AddSingleton<HomeViewModel>();
                 services.AddSingleton<WinUIMusicPlayer.Services.Recommendations.HomeRecommendationService>();
                 services.AddSingleton<FolderAccessService>();
                 services.AddSingleton<SettingsViewModel>();
                 services.AddSingleton<PlaybackTransitionsViewModel>();
                 services.AddSingleton<LlmTranslationService>();
                 services.AddSingleton<ILlmTranslationService>(sp => sp.GetRequiredService<LlmTranslationService>());
                 services.AddTransient<DspSettingsViewModel>();
                 services.AddSingleton<CurvePresetService>();
                 services.AddTransient<ConvolutionCurveViewModel>();
                 services.AddSingleton<AlbumViewModel>();
                 services.AddSingleton<FavouritePlayListViewModel>();
                 services.AddSingleton<FavoriteM3u8TransferViewModel>();
                 services.AddSingleton<ArtistViewModel>();
                 services.AddSingleton<FolderViewModel>();
                 services.AddSingleton<PlayListViewModel>();
                 services.AddSingleton<SongListViewModel>();
                 services.AddSingleton<PlayingDetailViewModel>();
                 services.AddSingleton<StatsViewModel>();
                 services.AddSingleton<ListeningReportQuery>();
                 services.AddSingleton(sp =>
                 {
                     var theme = sp.GetRequiredService<WinUIMusicPlayer.State.AppState>().Preferences.Appearance;
                     return new ListeningReportViewModel(sp.GetRequiredService<ListeningReportQuery>(),
                         sp.GetRequiredService<ILogger<ListeningReportViewModel>>(), sp.GetRequiredService<ShutdownCoordinator>(),
                         () => (theme.BackgroundShader, theme.PaletteAlgorithm),
                         static (name, token) => ListeningReportImages.PickPathAsync(App.MainWindow.AppWindow.Id, name, token));
                 });
                 services.AddSingleton<PlaylistDetailViewModel>();
                 services.AddSingleton<SystemMediaControlsService>();
                 services.AddSingleton<AudioConverterService>();
                 services.AddSingleton<UsbDeviceService>();
                 services.AddSingleton<NotificationService>(sp =>
                 {
                     var service = new NotificationService(sp.GetRequiredService<ILogger<NotificationService>>());
                     sp.GetRequiredService<ShutdownCoordinator>().RegisterCleanup(service.Dispose);
                     return service;
                 });
                 services.AddSingleton<WinUIMusicPlayer.Services.Lyrics.LyricsParser>();
                 services.AddSingleton<WinUIMusicPlayer.Services.Lyrics.LyricsRomanizer>(_ => new());
                 services.AddSingleton<WinUIMusicPlayer.Services.Lyrics.LyricsOnlineSearch>();
                 services.AddSingleton<LyricsRefreshService>();
                 services.AddSingleton<IpcService>();
                 services.AddSingleton<LicenseService>();
                 services.AddSingleton<BassPlayerCommandService>();
                 services.AddSingleton<PlaybackStatsService>();
                 services.AddSingleton<MusicDatabaseService>();
                 services.AddSingleton<LrcService>(sp =>
                 {
                     var service = new LrcService(sp.GetRequiredService<ILogger<LrcService>>());
                     sp.GetRequiredService<ShutdownCoordinator>().RegisterCleanup(service.Dispose);
                     return service;
                 });
             }).Build();
    }

    public partial class App : Application
    {
        public static MainWindow MainWindow { get; set; }
        public static IServiceProvider Services { get; private set; }
        private static ILogger<App> _logger;
        private readonly SingleInstanceEndpoint _activation;
        private readonly Task<IHost> _hostInitialization;
        private readonly Action<Exception> _exitInitializationFailure;

        public static ILogger<T> GetLogger<T>()
        {
            return Services.GetRequiredService<ILogger<T>>();
        }

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        internal App(SingleInstanceEndpoint activation, Task<IHost> hostInitialization, Action<Exception> exitInitializationFailure)
        {
            _activation = activation;
            _hostInitialization = hostInitialization;
            _exitInitializationFailure = exitInitializationFailure;
            WinUIMusicPlayer.Utils.AudioMetadataTags.ConfigureTitleReading();
            GCSettings.LatencyMode = GCLatencyMode.Interactive;
            // 崩溃诊断要先于任何可能失败的初始化：配置 createdump 本地转储兜底，供崩溃时由运行时拉起。
            CrashReportingService.Initialize(ApplicationHost.LogDirectory);
            // 语言偏好必须先于 XAML 字典和 ResourceLoader 初始化。
            string language = ApplicationLanguagePreference.Resolve(ApplicationLanguagePreference.ReadIndex());
            if (!string.Equals(ApplicationLanguages.PrimaryLanguageOverride, language, StringComparison.OrdinalIgnoreCase))
                ApplicationLanguages.PrimaryLanguageOverride = language;
            var uiCulture = CultureInfo.GetCultureInfo(language);
            CultureInfo.DefaultThreadCurrentUICulture = uiCulture;
            CultureInfo.CurrentUICulture = uiCulture;
            AppData.SystemLanguage = uiCulture.TwoLetterISOLanguageName;
            this.InitializeComponent();
        }

        private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            var exception = e.Exception;
            if (exception is LayoutCycleException) UiLayoutDiagnostics.Capture(exception);
            var errorMessage = new StringBuilder();
            errorMessage.AppendLine($"未处理异常发生：");
            errorMessage.AppendLine($"异常类型：{exception.GetType().FullName}");
            errorMessage.AppendLine($"异常消息：{exception.Message}");
            errorMessage.AppendLine($"堆栈跟踪：{exception.StackTrace}");
            _logger.LogCritical(e.Exception, "应用程序未处理异常: {Message}", errorMessage);
            // 进程不崩溃：用 WER 报告 API 主动上报（NonCritical，静默入队、不弹 UI），
            // 报告附带异常类型/消息/栈顶参数、完整异常详情、当前日志与进程转储。
            CrashReportingService.ReportHandledException(e.Exception);
            e.Handled = true;
        }

        private void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception exception)
            {
                _logger.LogCritical(exception, "应用程序域未处理异常: {Message}", exception.Message);
            }
            else
            {
                _logger.LogCritical("应用程序域未处理异常: {ExceptionObject}", e.ExceptionObject);
            }
            // 后台线程未处理异常进程必然终止：附加日志并刷盘，随后交给 WER 生成崩溃报告。
            CrashReportingService.OnFatalException();
        }

        private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            _logger.LogError(e.Exception, "任务调度器未观察到的异常: {Message}", e.Exception.Message);
            e.SetObserved();
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected async override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            IHost host;
            try
            {
                host = await _hostInitialization;
                Services = host.Services;
                _logger = Services.GetRequiredService<ILogger<App>>();
                UiLayoutDiagnostics.Initialize(ApplicationHost.LogDirectory, () => MainWindow?.Content,
                    message => _logger.LogWarning("{Diagnostic}", message));
                UnhandledException += App_UnhandledException;
                AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
                //AppDomain.CurrentDomain.FirstChanceException += CurrentDomain_FirstChanceException;
                TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
                _logger.LogInformation("应用程序初始化开始");
            }
            catch (Exception ex)
            {
                _exitInitializationFailure(ex);
                return;
            }

            try
            {
                var shutdown = Services.GetRequiredService<ShutdownCoordinator>();
                shutdown.RegisterStop(_activation.StopAsync);
                shutdown.RegisterCleanup(Services.GetRequiredService<AudioProcessService>().StopAsync);
                var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                Services.GetRequiredService<NotificationService>().Initialize(() => dispatcher.TryEnqueue(() => HandleActivation(null)));
                string? activatedFilePath = ActivationFileResolver.CapturePath();
                if (activatedFilePath is not null)
                {
                    Services.GetRequiredService<OneShotPlaybackService>().Begin(activatedFilePath);
                }
                _activation.Attach(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread(), HandleActivation,
                    ex => _logger.LogWarning(ex, "单实例激活请求处理失败"));
                await host.StartAsync();
                if (Services.GetRequiredService<AppLifecycle>().Phase == AppPhase.Stopping) return;
                Services.GetRequiredService<ShutdownCoordinator>().HostStarted(() => host.StopAsync());
                Services.GetRequiredService<StartupCoordinator>().EnableInteraction();

            }
            catch (OperationCanceledException) when (Services.GetRequiredService<AppLifecycle>().Phase == AppPhase.Stopping) { }
            catch (Exception ex)
            {
                Services.GetRequiredService<AppLifecycle>().TransitionTo(AppPhase.Failed);
                _logger?.LogCritical(ex, "应用程序启动失败: {Message}", ex.Message);
                ShowStartupErrorBox(ex);
                ExitDuringStartup(1);
            }
        }

        private void HandleActivation(string? path)
        {
            if (Services.GetRequiredService<AppLifecycle>().Phase == AppPhase.Stopping) return;
            if (path is not null && MusicFileTypes.CanOpen(Path.GetExtension(path)))
                Services.GetRequiredService<OneShotPlaybackService>().PlayNow(path);
            Services.GetRequiredService<ShellService>().ShowMainWindow();
        }

        internal static void ExitDuringStartup(int exitCode = 0) => _ = ExitApplicationAsync(exitCode);

        private static void ShowStartupErrorBox(Exception ex)
        {
            string text = $"应用程序启动失败，即将退出。\r\n\r\n" +
                          $"异常：{ex.Message}\r\n\r\n" +
                          $"详细信息已记录到日志：{ApplicationHost.LogDirectory}";
            Win32MessageBox(IntPtr.Zero, text, "启动失败", 0x10 | 0x0);
        }

        [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
        private static extern int Win32MessageBox(IntPtr hWnd, string text, string caption, uint type);

        public static Task Current_Exit() => ExitApplicationAsync(0);

        private static async Task ExitApplicationAsync(int exitCode)
        {
            if (!await Services.GetRequiredService<ShutdownCoordinator>().ShutdownAsync()) return;
            try { Log.CloseAndFlush(); } catch { }
            Environment.Exit(exitCode);
        }
    }
}
