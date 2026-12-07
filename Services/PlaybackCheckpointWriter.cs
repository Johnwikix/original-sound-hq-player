using System;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>One writer and one pending snapshot. UI callers replace the pending snapshot without waiting for disk.</summary>
internal sealed class PlaybackCheckpointWriter(Action<SavePlayState> write, Action<Exception> reportFailure)
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);
    private readonly object _gate = new();
    private (SavePlayState Snapshot, bool IsRetry)? _pending;
    private Task? _worker;
    private bool _finishing;

    public void Request(SavePlayState snapshot)
    {
        lock (_gate)
        {
            if (_finishing) return;
            _pending = (snapshot, false);
            _worker ??= Task.Run(WriteAsync);
        }
    }

    public Task FinishAsync(SavePlayState? finalSnapshot)
    {
        lock (_gate)
        {
            if (!_finishing)
            {
                _finishing = true;
                if (finalSnapshot is not null) _pending = (finalSnapshot, false);
                if (_pending is not null) _worker ??= Task.Run(WriteAsync);
            }
            return _worker ?? Task.CompletedTask;
        }
    }

    private async Task WriteAsync()
    {
        while (true)
        {
            SavePlayState snapshot;
            bool isRetry;
            lock (_gate)
            {
                if (_pending is not { } next)
                {
                    _worker = null;
                    return;
                }
                (snapshot, isRetry) = next;
                _pending = null;
            }

            try
            {
                write(snapshot);
            }
            catch (Exception ex)
            {
                reportFailure(ex);
                lock (_gate)
                {
                    // A retry must never replace a newer requested snapshot.
                    if (!isRetry && _pending is null) _pending = (snapshot, true);
                    if (_pending is null)
                    {
                        _worker = null;
                        return;
                    }
                }
                await Task.Delay(RetryDelay).ConfigureAwait(false);
            }
        }
    }
}
