using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;

internal sealed partial class RegressionApplication
{
    private async Task CheckFolderFileDetailsAsync(Window window, MusicDatabaseService data, AppViewModel app, FixtureEditorFactory factory)
    {
        var database = data.GetDbConnection();
        var preferred = new Music
        {
            Title = "One song", Author = "Artist", Album = "Album", Path = @"A\track.flac", Extension = "flac",
            Genre = "Jazz", Year = 2001, AdditionalMetadataRead = true
        };
        var other = new Music
        {
            Title = preferred.Title, Author = preferred.Author, Album = preferred.Album, Path = @"B\track.mp3", Extension = "mp3",
            Genre = "Rock", Year = 2002, AdditionalMetadataRead = true
        };
        await database.InsertAsync(preferred);
        await database.InsertAsync(other);
        await data.InitializeVersionsAsync();
        await data.Versions.ApplyAutomaticLinksAsync(data.Lyrics);
        await data.Versions.SetPreferredAsync(preferred.Id, preferred.Id);

        var frame = new Frame();
        using var presenter = new MusicDetailsPresenter(frame);
        var navigation = new LibraryNavigationService { Close = () => presenter.Back() };
        using var services = new ServiceCollection().AddSingleton(app).AddSingleton(data)
            .AddSingleton<IMusicDetailsEditorFactory>(factory).AddSingleton(factory.Sessions)
            .AddSingleton(navigation).BuildServiceProvider();
        var previousServices = App.Services;
        App.Services = services;
        var spectrum = new FixtureSpectrogramService();
        factory.SpectrumSource = spectrum;
        window.Content = new Page { Content = frame };
        PolishNative.ShowWithoutActivation(window);
        app.IsPlaybackEngineReady = true;

        async Task<(MusicDetailsViewModel Model, MusicDetailControl Control)> OpenAsync(MusicDetailsRequest request)
        {
            Check(presenter.Show(request), "details presenter accepts the selected row");
            var panel = presenter.CurrentDetails!;
            var model = panel.ViewModel!;
            var control = (MusicDetailControl)panel.FindName("DetailView");
            await Wait(() => control.IsLoaded && !model.Editor.IsBusy);
            return (model, control);
        }
        static void Invoke(Button button)
            => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

        try
        {
            await app.RefreshSongsSourceAsync();
            preferred = app.FindById(preferred.Id)!;
            other = app.FindById(other.Id)!;
            Check(preferred.SongId > 0 && other.SongId == preferred.SongId && other.SongPreferredMusicId == preferred.Id,
                "fixture links two concrete files and prefers the first in the library");
            UniversalOriginPage.Songs = [preferred, other];
            frame.Navigate(typeof(UniversalOriginPage));
            await Wait(() => frame.Content is UniversalOriginPage { IsLoaded: true });

            var request = new MusicDetailsRequest(other, typeof(UniversalOriginPage), ExactVersion: false, IsFileDetails: true);
            var (selected, control) = await OpenAsync(request);
            var tabs = (Pivot)control.FindName("WorkspaceTabs");
            Check(tabs.Items.Count == 4 && !tabs.Items.OfType<PivotItem>().Any(item => item.Name == "VersionsTab")
                && ReferenceEquals(tabs.SelectedItem, control.FindName("SongInfoTab")),
                "file details removes the native Versions tab and selects Song Info");
            Check(selected.Music.Id == other.Id && selected.Versions.Count == 0
                && !selected.SetPreferredCommand.CanExecute(null) && !selected.LinkVersionCommand.CanExecute(null),
                "file details stays on the selected non-preferred file without version actions");

            var genre = (TextBox)control.FindName("GenreInput");
            Check(genre.Text == "Rock" && selected.Editor.Metadata.Draft.Year == 2002,
                "the default tag editor shows the selected file's metadata");
            genre.Text = "Edited file tag";
            Check(selected.Editor.Metadata.Draft.Genre == "Edited file tag",
                "the compiled edit binding updates the selected file's draft");

            MusicCommands.LastDetailsPlay = null;
            var play = (Button)control.FindName("PlayButton");
            await Wait(() => play.IsEnabled && play.CommandParameter is MusicDetailsRequest);
            Invoke(play);
            await Wait(() => MusicCommands.LastDetailsPlay is not null);
            Check(MusicCommands.LastDetailsPlay is { ExactVersion: true, IsFileDetails: true } played
                && played.Music.Id == other.Id && played.Music.Path == other.Path && played.PlaybackPage == request.PlaybackPage,
                "the native play button forwards the selected file and its source as an exact playback request");

            var queue = (Button)control.FindName("QueueButton");
            await Wait(() => queue.IsEnabled && queue.CommandParameter is Music);
            Invoke(queue);
            await Wait(() => app.LastQueuedMusic is not null);
            Check(app.LastQueuedMusic is { ExactFiles: true } queued && queued.Music.Id == other.Id && queued.SourceScope == other.SourceId,
                "the native queue button uses the exact file and its source scope");

            var fileInfo = (ScrollViewer)control.FindName("FileScroll");
            tabs.SelectedItem = tabs.Items.OfType<PivotItem>().Single(item => ReferenceEquals(item.Content, fileInfo));
            await Wait(() => Descendants<TextBlock>(fileInfo).Any(text => text.Text == other.Path));
            Check(Descendants<TextBlock>(fileInfo).All(text => text.Text != preferred.Path),
                "file information contains the selected path");

            tabs.SelectedItem = control.FindName("SpectrumTab");
            await Wait(() => spectrum.LastInput is not null && selected.Spectrogram.Data is not null);
            Check(spectrum.LastInput is { } input && input.MusicId == other.Id && input.Path == other.Path,
                "activating the native spectrum tab analyzes the selected file");

            await app.RefreshSongsSourceAsync();
            var reopened = await OpenAsync(request with { Music = app.FindById(other.Id)! });
            Check(ReferenceEquals(reopened.Model, selected) && selected.Music.Id == other.Id && genre.Text == "Edited file tag",
                "reopening the same file after a library refresh retains the concrete session and draft");

            var save = (Button)control.FindName("SaveDatabaseButton");
            await Wait(() => save.IsEnabled && ReferenceEquals(save.Command, selected.Editor.SaveDatabaseCommand));
            Invoke(save);
            await selected.Editor.SaveDatabaseCommand.ExecutionTask!;
            await Wait(() => !presenter.IsOpen);
            await selected.StopAsync();
            var stored = await data.Versions.GetVersionsAsync(other.Id);
            Check(stored.Single(music => music.Id == other.Id).Genre == "Edited file tag"
                && stored.Single(music => music.Id == preferred.Id).Genre == "Jazz",
                "saving through the compiled button updates only the selected file's tags");

            await app.RefreshSongsSourceAsync();
            var first = await OpenAsync(request with { Music = app.FindById(preferred.Id)! });
            var second = await OpenAsync(request with { Music = app.FindById(other.Id)! });
            Check(!ReferenceEquals(first.Model, second.Model) && second.Model.Music.Id == other.Id,
                "opening a different file from the same song replaces the detail session");
            Check(((TextBox)second.Control.FindName("GenreInput")).Text == "Edited file tag",
                "the replacement editor shows the newly selected file's saved tags");
            await first.Model.StopAsync();

            var library = await OpenAsync(new MusicDetailsRequest(second.Model.Music, typeof(UniversalOriginPage)));
            await Wait(() => library.Model.Versions.Count == 2);
            var libraryTabs = (Pivot)library.Control.FindName("WorkspaceTabs");
            Check(!ReferenceEquals(library.Model, second.Model) && ReferenceEquals(libraryTabs.SelectedItem, library.Control.FindName("VersionsTab")),
                "opening the same song from the library restores version management");
            await second.Model.StopAsync();
        }
        finally
        {
            presenter.Dismiss();
            factory.SpectrumSource = null;
            await factory.Sessions.StopAsync();
            await factory.Tasks.DrainCommittedAsync();
            App.Services = previousServices;
            frame.Content = null;
        }
    }
}
