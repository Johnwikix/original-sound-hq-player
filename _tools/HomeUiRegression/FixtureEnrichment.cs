using WinUIMusicPlayer.Model.Recommendations;
using WinUIMusicPlayer.Services.Recommendations;
/// <summary>UI harness uses explicit empty, completed sources; worker/SQLite are tested separately.</summary>
internal sealed class FixtureEnrichment : IAudioRecommendationSource, ICommunityRecommendationSource
{
    private int _scoreRequests;
    public event Action? ResultsChanged { add { } remove { } }
    public event Action? Changed { add { } remove { } }
    public CommunitySignals Snapshot => CommunitySignals.Empty;
    public IReadOnlyList<RecommendationTrack> LastTracks { get; private set; } = [];
    public IReadOnlyList<HomeListening> LastHistory { get; private set; } = [];
    public Dictionary<int, float> Scores { get; set; } = [];
    public int ScoreRequests => Volatile.Read(ref _scoreRequests);
    public Task ScoreGate { get; set; } = Task.CompletedTask;
    public async Task<Dictionary<int, float>> GetScoresAsync(IReadOnlyList<RecommendationTrack> tracks, IReadOnlyList<HomeListening> history, CancellationToken token)
    {
        LastTracks = tracks;
        LastHistory = history;
        Task gate = ScoreGate;
        Interlocked.Increment(ref _scoreRequests);
        await gate.WaitAsync(token);
        return Scores;
    }
}
