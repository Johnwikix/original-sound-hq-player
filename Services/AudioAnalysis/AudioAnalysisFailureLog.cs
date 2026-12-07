using Microsoft.Extensions.Logging;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services.AudioAnalysis;

/// <summary>Routes analysis failure diagnostics to the player's dedicated rolling log.</summary>
public sealed class AudioAnalysisFailureLog
{
    private readonly record struct Entry(int? MusicId, int? SourceId, string? Path, string Stage, string Reason);
    private readonly ILogger<AudioAnalysisFailureLog>? _logger;
    private readonly Channel<Entry> _entries = Channel.CreateBounded<Entry>(new BoundedChannelOptions(256)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
    });

    internal AudioAnalysisFailureLog(ILogger<AudioAnalysisFailureLog>? logger) => _logger = logger;

    internal void Record(AnalysisSource? source, string stage, string reason)
    {
        if (_logger is null) return;
        string? path = source is { SourceId: 0 } ? source.Path : null;
        _entries.Writer.TryWrite(new(source?.Id, source?.SourceId, path, stage, AnalysisWorkerClient.SafeReason(reason)));
    }

    internal async Task DrainAsync()
    {
        if (_logger is null) return;
        await foreach (var entry in _entries.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                _logger.LogWarning("Music analysis failure [Stage={Stage}] MusicId={MusicId} SourceId={SourceId} File={File} Reason={Reason}",
                    entry.Stage, entry.MusicId, entry.SourceId, entry.Path, entry.Reason);
            }
            catch
            {
                // A log sink failure must neither fault the analysis loop nor prevent later attempts.
            }
        }
    }

    internal void Complete() => _entries.Writer.TryComplete();
}
