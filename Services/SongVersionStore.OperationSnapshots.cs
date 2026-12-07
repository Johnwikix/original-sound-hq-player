using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

public sealed partial class SongVersionStore
{
    private const byte OperationSnapshotFormat = 1;
    private static readonly Encoding SnapshotEncoding = new UTF8Encoding(false, true);

    // Two length-prefixed UTF-8 values in one gzip stream let compression reuse text
    // between snapshots and between shared and per-version lyrics.
    private static byte[] CompressOperationJson(string before, string after)
    {
        using var payload = new MemoryStream();
        payload.WriteByte(OperationSnapshotFormat);
        using (var gzip = new GZipStream(payload, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new BinaryWriter(gzip, SnapshotEncoding, leaveOpen: true))
        {
            writer.Write(before);
            writer.Write(after);
        }
        return payload.ToArray();
    }

    private static (string Before, string After) ReadOperationJson(SongVersionOperationRecord operation)
    {
        if (operation.SnapshotData is not { } data)
            return (operation.BeforeJson ?? throw Conflict(), operation.AfterJson ?? throw Conflict());

        using var payload = new MemoryStream(data, writable: false);
        if (payload.ReadByte() != OperationSnapshotFormat) throw new InvalidDataException("Unsupported song operation snapshot format.");
        using var gzip = new GZipStream(payload, CompressionMode.Decompress);
        using var reader = new BinaryReader(gzip, SnapshotEncoding, leaveOpen: true);
        string before = reader.ReadString();
        string after = reader.ReadString();
        if (gzip.ReadByte() != -1) throw new InvalidDataException("Unexpected data after song operation snapshots.");
        return (before, after);
    }

    private static SongVersionSnapshot DeserializeOperationSnapshot(string json) =>
        JsonSerializer.Deserialize(json, SongVersionJsonContext.Default.SongVersionSnapshot) ?? throw Conflict();

    internal static void MigrateOperationSnapshots(SQLiteConnection db, HashSet<int> orphanedEntries)
    {
        int afterId = 0;
        while (true)
        {
            var ids = orphanedEntries.Count == 0
                ? db.QueryScalars<int>("""
                    SELECT Id FROM SongVersionOperation WHERE Id>? AND SnapshotData IS NULL AND BeforeJson IS NOT NULL AND AfterJson IS NOT NULL
                    ORDER BY Id LIMIT 64
                    """, afterId)
                : db.QueryScalars<int>("SELECT Id FROM SongVersionOperation WHERE Id>? ORDER BY Id LIMIT 64", afterId);
            if (ids.Count == 0) return;
            foreach (int id in ids)
            {
                var operation = db.Get<SongVersionOperationRecord>(id);
                if (orphanedEntries.Count != 0) ProtectHistoricalEntries(operation, orphanedEntries);
                if (operation.SnapshotData is null && operation.BeforeJson is { } before && operation.AfterJson is { } after)
                    db.Execute("UPDATE SongVersionOperation SET SnapshotData=?,BeforeJson=NULL,AfterJson=NULL WHERE Id=?",
                        CompressOperationJson(before, after), id);
            }
            afterId = ids[^1];
        }
    }

    private static void ProtectHistoricalEntries(SongVersionOperationRecord operation, HashSet<int> orphanedEntries)
    {
        try
        {
            var (before, after) = ReadOperationJson(operation);
            ProtectHistoricalEntries(before, orphanedEntries);
            ProtectHistoricalEntries(after, orphanedEntries);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidDataException or IOException or FormatException or DecoderFallbackException)
        {
            // If an old operation is unreadable, keep every remaining entry whose history cannot be verified.
            orphanedEntries.Clear();
        }
    }

    private static void ProtectHistoricalEntries(string json, HashSet<int> orphanedEntries)
    {
        using var snapshot = JsonDocument.Parse(json);
        if (snapshot.RootElement.TryGetProperty(nameof(SongVersionSnapshot.Playlists), out var playlists))
            foreach (var entry in playlists.EnumerateArray())
                if (entry.TryGetProperty(nameof(PlayListMusic.Id), out var id)) orphanedEntries.Remove(id.GetInt32());
    }
}
