using Microsoft.Extensions.Logging;
using System;
using BassPlayerIpc.Shared;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using WinUIMusicPlayer.AudioAnalysis;
using WinUIMusicPlayer.Model.Recommendations;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel;
namespace WinUIMusicPlayer.Services.AudioAnalysis;
/// <summary>拥有有界任务队列、扫描取消与worker；不使用播放进程或网络下载。</summary>
public sealed class AudioAnalysisService(MusicDatabaseService database, RemoteAudioCache cache,
    AppViewModel library, ILogger<AudioAnalysisService> logger, AppLifecycle lifecycle,
    ILogger<AudioAnalysisFailureLog>? failureLogger = null) : WinUIMusicPlayer.Services.Recommendations.IAudioRecommendationSource, IAudioAnalysisSettingsSource
{
    private sealed record RetryRequest(long FailureCutoff);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromHours(24);
    private readonly AudioAnalysisFailureLog _failures = new(failureLogger);
    private Task _failureLoop = Task.CompletedTask;
    private RetryRequest? _retry;
    private bool _sweepRequested;
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(lifecycle.StoppingToken);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _settings = new(1, 1);
    private readonly SemaphoreSlim _index = new(1, 1);
    private CancellationTokenSource? _scan;
    private Task _loop = Task.CompletedTask;
    private Task? _stopTask;
    private volatile bool _started;
    private volatile bool _enabled = true;
    private AnalysisProgress _progress = new();
    /// <summary>获取最新分析进度。</summary>
    public AnalysisProgress Progress => Volatile.Read(ref _progress);
    /// <summary>通知低频进度，订阅方负责切到UI线程。</summary>
    public event Action? Changed;
    /// <summary>通知推荐信号已提交或功能关闭。</summary>
    public event Action? ResultsChanged;
    /// <summary>显式启动；构造不扫描或创建进程。</summary>
    public async Task StartAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _settings.WaitAsync(_stop.Token);
        try
        {
            if (_started || _stop.IsCancellationRequested) return;
            await database.WhenInitialized.WaitAsync(_stop.Token);
            _enabled = await database.Analysis.ReadEnabledAsync();
            lock (_gate)
            {
                if (_stop.IsCancellationRequested) return;
                _started = true;
                library.SongsSourceChanged += RequestSweep;
                cache.ContentsChanged += RequestSweep;
                Publish(new(_enabled, Phase: _enabled ? "Idle" : "Disabled"));
                _failureLoop = Task.Run(_failures.DrainAsync);
                _loop = Task.Run(LoopAsync);
                RequestSweep();
            }
        }
        finally { _settings.Release(); }
    }
    /// <summary>串行持久化开关；关闭取消扫描并由循环等待进程退出。</summary>
    public async Task SetEnabledAsync(bool enabled)
    {
        await _settings.WaitAsync();
        try
        {
            if (_stop.IsCancellationRequested) return;
            await database.Analysis.SaveEnabledAsync(enabled);
            lock (_gate)
            {
                _enabled = enabled;
                if (!enabled)
                {
                    _retry = null;
                    _scan?.Cancel();
                }
            }
            Publish(Progress with { Enabled = enabled, Phase = enabled ? "Idle" : "Disabled" });
            ResultsChanged?.Invoke();
            RequestSweep();
        }
        finally { _settings.Release(); }
    }
    /// <summary>Accept at most one manual pass; the analysis loop remains the only worker owner.</summary>
    public Task<bool> RetryFailedAsync()
    {
        lock (_gate)
        {
            if (!_started || !_enabled || _stop.IsCancellationRequested || _retry is not null || Progress.Failed == 0)
                return Task.FromResult(false);

            // A failure created by an attempt already in flight must not be retried by this request.
            _retry = new(DateTime.UtcNow.Add(FailureBackoff).Ticks);
            Publish(Progress);
            Signal();
            return Task.FromResult(true);
        }
    }

    private void RequestSweep()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            _sweepRequested = true;
            Signal();
        }
    }

    private void Signal()
    {
        if (_stop.IsCancellationRequested) return;
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private void Publish(AnalysisProgress progress)
    {
        lock (_gate)
            Volatile.Write(ref _progress, progress with { Enabled = _enabled, RetryPending = _retry is not null });
        Changed?.Invoke();
    }

    private async Task LoopAsync()
    {
        await using var worker = new AnalysisWorkerClient();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                bool timedOut = false;
                if (_enabled) timedOut = !await _wake.WaitAsync(TimeSpan.FromMinutes(5), _stop.Token).ConfigureAwait(false);
                else await _wake.WaitAsync(_stop.Token).ConfigureAwait(false);

                RetryRequest? retry;
                using var scan = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                lock (_gate)
                {
                    if (!_enabled || scan.IsCancellationRequested) continue;
                    retry = _retry;
                    if (retry is null)
                    {
                        if (!_sweepRequested && !timedOut) continue;
                        _sweepRequested = false;
                    }
                    else if (_sweepRequested || timedOut)
                    {
                        _sweepRequested = true;
                        Signal();
                    }
                    _scan = scan;
                }
                try { await SweepAsync(worker, retry, scan.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    if (!scan.IsCancellationRequested && ex is not AnalysisWorkerException)
                        _failures.Record(null, "analysis-scheduler", ex.GetType().Name);
                    if (!scan.IsCancellationRequested)
                    {
                        logger.LogWarning("Audio analysis interrupted: {Type}", ex.GetType().Name);
                        Publish(Progress with { Running = false, Phase = "Error", CurrentTitle = "", Pending = 0 });
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        _scan = null;
                        if (retry is not null && ReferenceEquals(retry, _retry)) _retry = null;
                    }
                    if (!_enabled)
                        Publish(Progress with { Running = false, Pending = 0, Phase = "Disabled", CurrentTitle = "" });
                    else if (retry is not null)
                        Publish(Progress);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            lock (_gate) _retry = null;
            Publish(Progress with { Running = false, Pending = 0, CurrentTitle = "", Phase = _enabled ? "Idle" : "Disabled" });
        }
    }

    private async Task SweepAsync(AnalysisWorkerClient worker, RetryRequest? retry, CancellationToken token)
    {
        var repository = database.Analysis;
        await repository.PrepareCacheAsync().ConfigureAwait(false);
        int revision = repository.CacheRevision;
        var queue = Channel.CreateBounded<AnalysisSource>(new BoundedChannelOptions(16) { SingleWriter = true, SingleReader = true });
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(token);
        int discovered = retry is null ? 0 : Progress.Discovered;
        int completed = retry is null ? 0 : Progress.Completed;
        int failed = retry is null ? 0 : Progress.Failed;
        string phase = retry is null ? "Scanning" : "Retrying";
        bool changed = false;
        Publish(new(_enabled, false, completed, discovered, 0, failed, Phase: phase));

        async Task ProduceAsync()
        {
            try
            {
                int after = 0;
                while (true)
                {
                    batch.Token.ThrowIfCancellationRequested();
                    var page = retry is { } request
                        ? await repository.ReadFailedSourcesAsync(after, request.FailureCutoff).ConfigureAwait(false)
                        : await repository.ReadSourcesAsync(after).ConfigureAwait(false);
                    if (page.Count == 0) break;
                    foreach (var source in page)
                    {
                        after = source.Id;
                        await queue.Writer.WriteAsync(source, batch.Token).ConfigureAwait(false);
                    }
                }
                queue.Writer.TryComplete();
            }
            catch (Exception ex) { queue.Writer.TryComplete(ex); throw; }
        }

        Task producer = ProduceAsync();
        try
        {
            await foreach (var source in queue.Reader.ReadAllAsync(batch.Token).ConfigureAwait(false))
            {
                if (repository.CacheRevision != revision) continue;
                await using var lease = source.SourceId == 0 ? null : cache.AcquireCompleteRead(source.Path,
                    new WebDavEntry(source.Href, "", false, source.Length, source.ETag, DateTimeOffset.TryParse(source.Modified, out var date) ? date : null));
                string path = source.SourceId == 0 ? source.Path : lease?.CompletePath ?? "";
                if (OpenLocalFile(source, path, requireReadable: retry is not null) is not { } info) continue;
                string fingerprint = Fingerprint(source, info);
                bool currentVersion = source.StatusVersion == 2 && source.StatusFingerprint == fingerprint;
                if (retry is null)
                {
                    discovered++;
                    if (currentVersion && (source.StatusDataLength == 1536 || source.StatusRetryTicks > DateTime.UtcNow.Ticks))
                    {
                        if (source.StatusDataLength == 1536) completed++; else failed++;
                        if (discovered % 64 == 0) Publish(new(_enabled, false, completed, discovered, queue.Reader.Count, failed, Phase: phase));
                        continue;
                    }
                }
                // Retry selection already matched the failed row to this source. A repaired whole local file
                // can have a new modification time or length, so analyze it under the new file fingerprint.
                else if (!currentVersion && (source.SourceId != 0 || source.CueTrackNo > 0))
                    continue;

                Publish(new(_enabled, true, completed, discovered, queue.Reader.Count, failed, source.Title,
                    retry is null ? "Running" : phase));
                var record = new AnalysisRecord { MusicId = source.Id, SourceKey = source.SourceKey, Fingerprint = fingerprint };
                try
                {
                    float[] features = await worker.AnalyzeAsync(new AudioInput(path, source.SampleRange), batch.Token).ConfigureAwait(false);
                    record.Data = MemoryMarshal.AsBytes(features.AsSpan()).ToArray();
                }
                catch (AnalysisWorkerException ex)
                {
                    batch.Token.ThrowIfCancellationRequested();
                    _failures.Record(source, ex.Stage, ex.Message);
                    if (!ex.IsTrackFailure) throw;
                    record.RetryAfterTicks = DateTime.UtcNow.Add(FailureBackoff).Ticks;
                }
                catch (ArgumentException ex)
                {
                    batch.Token.ThrowIfCancellationRequested();
                    _failures.Record(source, "input-validation", ex.Message);
                    record.RetryAfterTicks = DateTime.UtcNow.Add(FailureBackoff).Ticks;
                }

                bool saved;
                await _index.WaitAsync(batch.Token).ConfigureAwait(false);
                try
                {
                    batch.Token.ThrowIfCancellationRequested();
                    // The input may have changed while decoding or waiting to commit.
                    info.Refresh();
                    if (!source.MatchesFile(info) || (source.SourceId != 0 && lease?.IsCurrent != true)
                        || fingerprint != Fingerprint(source, info)) continue;

                    saved = await repository.SaveIfCurrentAsync(record, revision, retry is null ? null : source).ConfigureAwait(false);
                }
                finally { _index.Release(); }
                if (!saved) continue;
                if (record.Data.Length == 1536)
                {
                    completed++;
                    if (retry is not null && failed > 0) failed--;
                    changed = true;
                }
                else if (retry is null) failed++;
                Publish(new(_enabled, false, completed, discovered, queue.Reader.Count, failed, Phase: phase));
            }
            await producer.ConfigureAwait(false);
            if (retry is null) await repository.PruneAsync().ConfigureAwait(false);
            Publish(new(_enabled, false, completed, discovered, 0, failed, Phase: "Idle"));
        }
        finally
        {
            batch.Cancel();
            try { await producer.ConfigureAwait(false); }
            catch (OperationCanceledException) when (batch.IsCancellationRequested) { }
            finally { await worker.DisposeAsync().ConfigureAwait(false); }
            if (changed) ResultsChanged?.Invoke();
        }
    }

    private static FileInfo? OpenLocalFile(AnalysisSource source, string path, bool requireReadable)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\") || path.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            if (new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network) return null;
            var file = new FileInfo(path);
            if (!source.MatchesFile(file)) return null;
            if (requireReadable)
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static string Fingerprint(AnalysisSource source, FileInfo file)
    {
        // 远程完整缓存的mtime由LRU播放触碰更新，不能把它当成音频版本。
        return source.SourceId == 0
            ? string.Concat(source.SourceKey, "\u001f", file.Length, "\u001f", file.LastWriteTimeUtc.Ticks)
            : source.SourceKey;
    }
    /// <summary>流式曲库校准及偏好评分，最多保留一页原始向量。</summary>
    public async Task<Dictionary<int, float>> GetScoresAsync(IReadOnlyList<RecommendationTrack> tracks, IReadOnlyList<HomeListening> history, CancellationToken token)
    {
        if (!_started || !_enabled || _stop.IsCancellationRequested) return [];
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        token = linked.Token;
        await _index.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await database.Analysis.PrepareCacheAsync().ConfigureAwait(false);
            int revision = database.Analysis.CacheRevision;
            string? root = database.Analysis.CacheRootPath;
            var result = await AudioPreferenceScorer.ScoreAsync(database.Analysis, tracks, history, token, () => _enabled).ConfigureAwait(false);
            return _enabled && revision == database.Analysis.CacheRevision
                && string.Equals(root, database.Analysis.CacheRootPath, StringComparison.OrdinalIgnoreCase) ? result : [];
        }
        finally { _index.Release(); }
    }
    /// <summary>停止入口、取消、等待扫描及进程释放后才允许数据库收尾。</summary>
    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_stopTask is not null) return _stopTask;
            library.SongsSourceChanged -= RequestSweep;
            cache.ContentsChanged -= RequestSweep;
            _stop.Cancel();
            return _stopTask = FinishAsync();
        }
    }
    private async Task FinishAsync()
    {
        try { await _loop.ConfigureAwait(false); }
        finally
        {
            _failures.Complete();
            await _failureLoop.ConfigureAwait(false);
        }
        await _settings.WaitAsync().ConfigureAwait(false);
        _settings.Release();
        await _index.WaitAsync().ConfigureAwait(false);
        _index.Release();
        Changed = null;
        ResultsChanged = null;
        _stop.Dispose();
        _wake.Dispose();
        _settings.Dispose();
        _index.Dispose();
    }
}
