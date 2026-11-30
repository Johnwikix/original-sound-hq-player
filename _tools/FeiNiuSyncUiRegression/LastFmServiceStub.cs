namespace WinUIMusicPlayer.Services.LastFm;

public sealed record LastFmStatus(bool IsAuthenticated = false, bool Enabled = false);

public sealed class LastFmService
{
    private Action<LastFmStatus>? _changed;
    public LastFmStatus Status { get; private set; } = new();
    internal int SubscriberCount => _changed?.GetInvocationList().Length ?? 0;

    public event Action<LastFmStatus>? Changed
    {
        add => _changed += value;
        remove => _changed -= value;
    }

    internal void SetStatus(bool connected, bool scrobbling)
    {
        Status = new(connected, scrobbling);
        _changed?.Invoke(Status);
    }
}
