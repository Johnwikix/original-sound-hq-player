using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinUIMusicPlayer.ViewModel.Pages;

// The visual fixture instantiates the production control without creating a Last.fm session.
public sealed class LastFmSettingsViewModel : ObservableObject
{
    private bool _enabled;
    private bool _includeOlderHistory;
    private string _apiKey = string.Empty;
    private string _sharedSecret = string.Empty;

    public bool CanInteract => true;
    public bool CanToggle => true;
    public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value); }
    public bool IncludeOlderHistory { get => _includeOlderHistory; set => SetProperty(ref _includeOlderHistory, value); }
    public string ApiKey { get => _apiKey; set => SetProperty(ref _apiKey, value); }
    public string SharedSecret { get => _sharedSecret; set => SetProperty(ref _sharedSecret, value); }
    public string SecretHint => string.Empty;
    public string AccountText => "Last.fm fixture account";
    public string QueueText => "0 pending submissions";
    public string FavoriteQueueText => "0 pending favorites";
    public string StatusText => "Last.fm fixture is ready";
    public InfoBarSeverity Severity => InfoBarSeverity.Informational;
    public Visibility HistoryResultVisibility => Visibility.Collapsed;
    public Visibility FavoriteResultVisibility => Visibility.Collapsed;
    public string HistoryResultText => string.Empty;
    public string FavoriteResultText => string.Empty;

    private static readonly RelayCommand NoOperation = new(() => { });

    public IRelayCommand SaveCredentialsCommand => NoOperation;
    public IRelayCommand AuthorizeCommand => NoOperation;
    public IRelayCommand CompleteAuthorizationCommand => NoOperation;
    public IRelayCommand DisconnectCommand => NoOperation;
    public IRelayCommand RetryCommand => NoOperation;
    public IRelayCommand ImportHistoryCommand => NoOperation;
    public IRelayCommand CancelHistoryImportCommand => NoOperation;
    public IRelayCommand ImportFavoritesCommand => NoOperation;
    public IRelayCommand CancelFavoriteImportCommand => NoOperation;
}
