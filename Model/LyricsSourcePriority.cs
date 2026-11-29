using System;

namespace WinUIMusicPlayer.Model;

public enum LyricsSource { File, Database, Online, FeiNiu }

public static class LyricsSourcePriority
{
    public const string DefaultOrder = "file,database,online,feiniu";
    public const string LegacyDatabaseFirstOrder = "database,file,online,feiniu";
    public const int Count = 4;
    private static readonly string[] Names = ["file", "database", "online", "feiniu"];

    public static string NormalizeOrder(string? order, bool legacyDatabaseFirst = false)
    {
        string fallback = legacyDatabaseFirst ? LegacyDatabaseFirstOrder : DefaultOrder;
        if (string.IsNullOrWhiteSpace(order)) return fallback;

        var result = new string[Count];
        int count = 0;
        int seen = 0;
        foreach (string name in order.Split(',', StringSplitOptions.TrimEntries)) Add(name);
        foreach (string name in fallback.Split(',')) Add(name);
        return string.Join(',', result);

        void Add(string name)
        {
            int index = Array.FindIndex(Names, candidate => candidate.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || (seen & (1 << index)) != 0) return;
            seen |= 1 << index;
            result[count++] = Names[index];
        }
    }

    public static LyricsSource GetSource(string order, int priority)
    {
        ReadOnlySpan<char> value = order;
        foreach (Range range in value.Split(','))
        {
            if (priority-- != 0) continue;
            for (int index = 0; index < Names.Length; index++)
                if (value[range].SequenceEqual(Names[index])) return (LyricsSource)index;
            break;
        }
        throw new ArgumentOutOfRangeException(nameof(priority));
    }

    public static string WithSource(string order, int priority, LyricsSource source)
    {
        if (GetSource(order, priority) == source) return order;
        string[] entries = order.Split(',');
        int occupied = Array.IndexOf(entries, Names[(int)source]);
        (entries[priority], entries[occupied]) = (entries[occupied], entries[priority]);
        return string.Join(',', entries);
    }
}
