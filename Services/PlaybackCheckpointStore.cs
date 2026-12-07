using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>A full queue snapshot and an incremental state record bound to that queue's identity.</summary>
internal sealed class PlaybackCheckpointStore(string path)
{
    public const int SchemaVersion = 2;
    private readonly string _statePath = path + ".state";
    private readonly string _legacyPositionPath = path + ".position";
    private Guid _writtenQueueId;

    public SavePlayState? Read(Action<string, Exception>? readFailure = null)
    {
        var queue = ReadFile(path, readFailure);
        if (queue is not { SchemaVersion: SchemaVersion, QueueCheckpointId: var queueId } || queueId == Guid.Empty)
            return queue;

        _writtenQueueId = queueId;
        var state = ReadMatchingState(_statePath) ?? ReadMatchingState(_legacyPositionPath);
        if (state is null) return queue;

        state.CopyQueueFrom(queue);
        return state;

        SavePlayState? ReadMatchingState(string filePath)
        {
            var candidate = ReadFile(filePath, readFailure);
            return candidate?.SchemaVersion == SchemaVersion && candidate.QueueCheckpointId == queueId ? candidate : null;
        }
    }

    public void Write(SavePlayState snapshot)
    {
        if (snapshot.QueueCheckpointId == Guid.Empty || snapshot.QueueCheckpointId != _writtenQueueId)
        {
            WriteFile(path, snapshot);
            _writtenQueueId = snapshot.QueueCheckpointId;
            return;
        }

        WriteFile(_statePath, snapshot.WithoutQueue());
    }

    internal static void PruneMissingEntries(SavePlayState state, Func<int, bool> isInLibrary)
    {
        if (state.QueueMusicIds is not { } musicIds || state.QueueEntryIds is not { } entryIds ||
            entryIds.Length != musicIds.Length) return;

        var retained = new List<int>(musicIds.Length);
        var retainedEntryIds = new HashSet<long>();
        for (int i = 0; i < musicIds.Length; i++)
        {
            if (!isInLibrary(musicIds[i])) continue;
            retained.Add(i);
            retainedEntryIds.Add(entryIds[i]);
        }
        // The queue on disk still contains the removed entries. It cannot accept deltas for the projected queue.
        state.QueueCheckpointId = Guid.Empty;
        state.QueueMusicIds = Retain(musicIds);
        state.QueueEntryIds = Retain(entryIds);
        state.QueueRequestedVersionIds = Retain(state.QueueRequestedVersionIds);
        state.QueueSourceScopes = Retain(state.QueueSourceScopes);
        state.QueuePlaylistEntryIds = Retain(state.QueuePlaylistEntryIds);
        state.QueueOrderIds = state.QueueOrderIds?.Where(retainedEntryIds.Contains).ToArray();
        if (state.CurrentQueueEntryId != 0 && !retainedEntryIds.Contains(state.CurrentQueueEntryId))
            state.CurrentQueueEntryId = 0;

        T[]? Retain<T>(T[]? values)
        {
            if (values?.Length != musicIds.Length) return null;
            var result = new T[retained.Count];
            for (int i = 0; i < result.Length; i++) result[i] = values[retained[i]];
            return result;
        }
    }

    private static SavePlayState? ReadFile(string filePath, Action<string, Exception>? reportFailure)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            using var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize(input, PlayStateJsonContext.Default.SavePlayState);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            reportFailure?.Invoke(filePath, ex);
            return null;
        }
    }

    private static void WriteFile(string filePath, SavePlayState snapshot)
    {
        string pending = filePath + ".tmp";
        try
        {
            using (var output = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, snapshot, PlayStateJsonContext.Default.SavePlayState);
                output.Flush(flushToDisk: true);
            }

            // Same-directory replacement leaves either the old or the complete new checkpoint after termination.
            File.Move(pending, filePath, overwrite: true);
        }
        finally
        {
            try { File.Delete(pending); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
