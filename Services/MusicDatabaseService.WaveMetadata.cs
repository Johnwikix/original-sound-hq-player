using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    private readonly ConcurrentDictionary<int, byte> _waveMetadataReads = new();

    internal void RefreshLegacyWaveMetadata(Music music)
    {
        if (music.Id <= 0 || music.IsRemote || music.IsCueTrack || music.IsCueContainer || music.IsDetached ||
            !WaveSourceFormat.IsWave(music.Extension) || !IsGenericWaveCodec(music.CodecId)) return;

        string path = music.Path;
        int id = music.Id;
        long revision = music.MetadataRevision;
        string codec = music.CodecId ?? "";
        _ = _applicationTasks.RunAsync(async token =>
        {
            if (!_waveMetadataReads.TryAdd(id, 0)) return;
            try
            {
                var wave = await Task.Run(() => ReadWaveFormat(path), token).ConfigureAwait(false);
                if (wave is null) return;
                token.ThrowIfCancellationRequested();

                var format = wave.Value;
                int changed = await _dbConnection.ExecuteAsync("""
                    UPDATE Music SET BitDepth=?, CodecId=?, EncodingKind=?, SampleRate=?, Channel=?
                    WHERE Id=? AND Path=? COLLATE NOCASE AND MetadataRevision=? AND COALESCE(CodecId,'')=?
                      AND IsDetached=0 AND COALESCE(CueTrackNo,0)=0 AND COALESCE(IsCueContainer,0)=0
                      AND NOT EXISTS (SELECT 1 FROM PendingMetadataWrite WHERE Path=? COLLATE NOCASE)
                    """, format.BitDepth, format.CodecId, format.EncodingKind, format.SampleRate, format.Channels,
                        id, path, revision, codec, path).ConfigureAwait(false);
                if (changed == 0 || token.IsCancellationRequested) return;

                await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
                {
                    if (token.IsCancellationRequested || !AppViewModel.CanPublishState) return;
                    Publish(music);
                    if (AppViewModel.FindById(id) is { } row && !ReferenceEquals(row, music)) Publish(row);

                    void Publish(Music row)
                    {
                        if (row.MetadataRevision == revision && row.Path.Equals(path, StringComparison.OrdinalIgnoreCase)
                            && (row.CodecId ?? "") == codec)
                            ToolUtils.ApplyWaveFormat(row, format);
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "无法补读 WAV 技术信息: {Path}", path);
            }
            finally { _waveMetadataReads.TryRemove(id, out _); }
        });
    }

    private static WaveSourceFormat? ReadWaveFormat(string path)
    {
        try
        {
            if (AudioFileWriteGate.IsBeingWritten(path)) return null;
            var stamp = CueFileRevision.Read(path);
            var wave = WaveSourceFormat.ReadFile(path);
            return wave is not null && !AudioFileWriteGate.IsBeingWritten(path) && CueFileRevision.Read(path) == stamp ? wave : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsGenericWaveCodec(string? codec)
        => string.IsNullOrEmpty(codec) || codec.Equals("wav", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("wave", StringComparison.OrdinalIgnoreCase);
}
