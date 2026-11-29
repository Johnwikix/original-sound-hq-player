using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services;

public interface ILlmTranslationService
{
    Task<string?> TranslateAsync(Music music, LyricsDocument document, CancellationToken token = default);
    Task<string?> TranslateManuallyAsync(Music music, LyricsDocument document, CancellationToken token = default)
        => TranslateAsync(music, document, token);
}

/// <summary>Source resolution and display projection. The caller owns cancellation and UI publication.</summary>
public sealed class LyricsRefreshService(MusicDatabaseService database, LyricsParser parser,
    LyricsOnlineSearch online, WebDavLibraryService webDav, ILlmTranslationService? llm,
    LyricsRomanizer romanizer, ILogger<LyricsRefreshService> logger)
{
    private const double LineEndOffsetMs = 300;
    private const string AutomaticOnline = LyricsSnapshot.AutomaticOnlineKind;
    private const string FeiNiu = LyricsSnapshot.FeiNiuKind;
    private const string RemoteSidecar = "RemoteSidecar";

    // 保留回归工具和外部宿主的旧构造入口；没有翻译服务时仅执行原有歌词解析链。
    public LyricsRefreshService(MusicDatabaseService database, LyricsParser parser, LyricsOnlineSearch online,
        WebDavLibraryService webDav, ILogger<LyricsRefreshService> logger)
        : this(database, parser, online, webDav, null, new LyricsRomanizer(), logger) { }

    public async Task<List<LyricLine>> SetLyrics(Music music, CancellationToken token, Action<List<LyricLine>>? publishCached = null)
    {
        string formatOrder = AppSettings.LocalLyricsFormatOrder;
        string sourceOrder = AppSettings.LyricsSourceOrder;
        LyricsSnapshot? stored = music.Id > 0 ? await database.Lyrics.GetAsync(music.Id, token).ConfigureAwait(false) : null;
        LyricsCacheEntry? cached = null;
        bool readOneShotCache = false;
        LyricsDocument? storedDocument = stored?.Document;
        string? storedKind = stored?.SourceKind;
        bool? hasStoredLyrics = null;
        WebDavSource? remoteSource = null;
        bool remoteSourceResolved = false;
        LyricsDocument? document = null;
        LyricsSource selectedSource = LyricsSource.Database;
        string? automaticKind = null;
        int automaticSourceRevision = 0;
        long automaticRevision = 0;
        bool saveRemoteSidecar = false;
        for (int priority = 0; priority < LyricsSourcePriority.Count && document is null; priority++)
        {
            token.ThrowIfCancellationRequested();
            selectedSource = LyricsSourcePriority.GetSource(sourceOrder, priority);
            if (music.Id <= 0 && !readOneShotCache && selectedSource is LyricsSource.Database or LyricsSource.Online)
            {
                cached = OneShotLyricsCache.Load(music.LocalTrackKey);
                readOneShotCache = true;
                storedDocument = cached?.Document;
                storedKind = cached?.SourceKind;
            }

            switch (selectedSource)
            {
                case LyricsSource.File when !music.IsRemote:
                    document = await ReadLocalAsync(LyricsFilePolicy.SidecarBase(music), formatOrder, token).ConfigureAwait(false);
                    if (document is null && music.Id <= 0 && !string.IsNullOrWhiteSpace(music.EmbeddedLyrics))
                        document = TryImport(music.EmbeddedLyrics, null, token);
                    break;
                case LyricsSource.File:
                    if ((await GetRemoteSourceAsync().ConfigureAwait(false)) is not { Kind: RemoteSourceKind.WebDav } davSource) break;
                    if (davSource.Enabled && publishCached is not null && GetDatabaseDocument() is { } databaseDocument)
                        publishCached(Project(databaseDocument, music.Duration.TotalMilliseconds, token));
                    var sidecar = await webDav.ReadLyricsDocumentAsync(music, RemoteSourceKind.WebDav, formatOrder, token).ConfigureAwait(false);
                    if (!sidecar.SourceAvailable) break;
                    document = sidecar.Document;
                    saveRemoteSidecar = document is not null && stored is not null && storedKind != "User" &&
                        (!HasStoredLyrics() || storedKind == RemoteSidecar && stored.SourceKey == music.Path);
                    break;
                case LyricsSource.FeiNiu when music.IsRemote:
                    if ((await GetRemoteSourceAsync().ConfigureAwait(false)) is { Kind: RemoteSourceKind.FeiNiu })
                        document = await ResolveFeiNiuAsync().ConfigureAwait(false);
                    break;
                case LyricsSource.Database:
                    document = GetDatabaseDocument();
                    break;
                case LyricsSource.Online:
                    document = await ResolveOnlineAsync().ConfigureAwait(false);
                    break;
            }
        }

        token.ThrowIfCancellationRequested();
        if (saveRemoteSidecar && document != storedDocument)
        {
            bool saved = await database.Lyrics.SaveAsync(music.Id, document!, stored!.Revision, RemoteSidecar,
                music.Path, token, stored.OwnerId).ConfigureAwait(false);
            stored = await database.Lyrics.GetAsync(music.Id, token).ConfigureAwait(false);
            if (!saved) document = stored.Document;
        }

        if (llm is not null && document is not null && string.IsNullOrWhiteSpace(document.TranslationLrc) && parser.HasLyrics(document, token))
        {
            // 歌词原文先发布，网络请求在 ApplicationTasks 后台执行，不阻塞播放和首屏歌词。
            publishCached?.Invoke(Project(document, music.Duration.TotalMilliseconds, token));
            string? translation = await llm.TranslateAsync(music, document, token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(translation))
            {
                var translated = document with { TranslationLrc = translation };
                bool accepted = true;
                if (automaticKind is not null)
                {
                    if (automaticRevision > 0)
                        await database.Lyrics.SaveAutomaticAsync(music.Id, automaticKind, music.Path, automaticSourceRevision,
                            translated, automaticRevision, token).ConfigureAwait(false);
                }
                else if (stored is not null && !stored.IsAutomaticCache && document == stored.Document)
                {
                    // 补译只更新对应的原文，保留来源标记和排序语义。
                    bool saved = await database.Lyrics.SaveAsync(music.Id, translated, stored.Revision,
                        stored.SourceKind, stored.SourceKey, token, stored.OwnerId).ConfigureAwait(false);
                    if (!saved)
                    {
                        var current = await database.Lyrics.GetAsync(music.Id, token).ConfigureAwait(false);
                        translated = current.Document;
                        accepted = false;
                    }
                }
                if (accepted && !music.IsRemote && selectedSource == LyricsSource.File)
                {
                    try { await LyricsExporter.SaveTranslationFileAsync(LyricsFilePolicy.SidecarBase(music), translation, token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { logger.LogWarning(ex, "无法写入大模型翻译侧车文件: {Path}", music.Path); }
                }
                document = translated;
            }
        }
        string? generatedPronunciation = null;
        if (document is not null && string.IsNullOrWhiteSpace(document.PronunciationLrc)
            && AppSettings.IsLyricsPronunciationEnabled
            && parser.HasLyrics(document, token))
        {
            try
            {
                // The generated track exists only in this render snapshot. Never
                // put it into `document`, because that object is the persistence
                // boundary for the database, one-shot cache and sidecar exporter.
                generatedPronunciation = romanizer.GeneratePronunciationLrc(document,
                    music.Duration.TotalMilliseconds, parser, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "无法生成本地歌词发音: {Path}", music.Path);
            }
        }
        token.ThrowIfCancellationRequested();
        LyricsDocument displayDocument = document ?? LyricsDocument.Empty;
        if (!string.IsNullOrWhiteSpace(generatedPronunciation))
            displayDocument = displayDocument with { PronunciationLrc = generatedPronunciation };
        return Project(displayDocument, music.Duration.TotalMilliseconds, token);

        bool HasStoredLyrics() => hasStoredLyrics ??= storedDocument is not null && parser.HasLyrics(storedDocument, token);

        LyricsDocument? GetDatabaseDocument() => stored?.IsAutomaticCache != true && storedKind != AutomaticOnline && HasStoredLyrics()
            ? storedDocument : null;

        async Task<WebDavSource?> GetRemoteSourceAsync()
        {
            if (!remoteSourceResolved)
            {
                remoteSource = await database.GetRemoteSourceAsync(music.SourceId).ConfigureAwait(false);
                remoteSourceResolved = true;
            }
            return remoteSource;
        }

        async Task<LyricsDocument?> ResolveOnlineAsync()
        {
            // An explicitly cleared user document continues to suppress automatic lookup.
            if (storedKind == "User" && !HasStoredLyrics()) return null;
            if (music.Id <= 0)
            {
                if (storedKind == AutomaticOnline && HasStoredLyrics()) return storedDocument;
                if (!AppSettings.IsAutoLyricsEnabled) return null;
                var found = await online.SearchAsync(music, false, token).ConfigureAwait(false);
                if (found is not null && !HasStoredLyrics() &&
                    !OneShotLyricsCache.TrySave(music.LocalTrackKey, found, cached?.Revision ?? 0, AutomaticOnline))
                    return OneShotLyricsCache.Load(music.LocalTrackKey)?.Document ?? found;
                return found;
            }

            var previous = await database.Lyrics.GetAutomaticAsync(music.Id, AutomaticOnline).ConfigureAwait(false);
            if (previous?.TrackPath == music.Path && previous.ReadDocument() is { } saved)
            {
                automaticKind = AutomaticOnline;
                automaticRevision = previous.Revision;
                return saved;
            }
            if (previous is null && storedKind == AutomaticOnline && HasStoredLyrics())
            {
                await SaveAutomaticAsync(AutomaticOnline, null, 0, storedDocument!).ConfigureAwait(false);
                return storedDocument;
            }
            if (!AppSettings.IsAutoLyricsEnabled) return null;

            var match = await online.SearchAsync(music, false, token).ConfigureAwait(false);
            if (match is not null) await SaveAutomaticAsync(AutomaticOnline, previous, 0, match).ConfigureAwait(false);
            return match;
        }

        async Task<LyricsDocument?> ResolveFeiNiuAsync()
        {
            var previous = await database.Lyrics.GetAutomaticAsync(music.Id, FeiNiu).ConfigureAwait(false);
            var result = await webDav.ReadLyricsDocumentAsync(music, RemoteSourceKind.FeiNiu, formatOrder, token).ConfigureAwait(false);
            if (!result.SourceAvailable) return null;

            bool matches = previous?.TrackPath == music.Path && previous.SourceRevision == result.SourceRevision;
            bool hasLegacy = previous is null && stored?.IsFeiNiuCache == true &&
                stored.SourceKey == music.Path && HasStoredLyrics();
            var cachedDocument = matches ? previous!.ReadDocument() : hasLegacy ? storedDocument : null;
            var current = result.Document;
            if (result.RequestFailed)
            {
                current ??= cachedDocument;
                if (current is not null) automaticKind = FeiNiu;
                if (matches && current == cachedDocument)
                {
                    automaticSourceRevision = result.SourceRevision;
                    automaticRevision = previous!.Revision;
                }
            }
            else if (current is null)
            {
                // A successful miss invalidates the cached original, including any legacy copy.
                await InvalidateFeiNiuAsync(previous, result.SourceRevision).ConfigureAwait(false);
                return null;
            }

            if (current is not null && cachedDocument is not null && current.Original == cachedDocument.Original &&
                string.IsNullOrWhiteSpace(current.TranslationLrc))
                current = current with { TranslationLrc = cachedDocument.TranslationLrc };
            if (!result.RequestFailed && current is not null)
                await SaveAutomaticAsync(FeiNiu, previous, result.SourceRevision, current).ConfigureAwait(false);
            return current;
        }

        async Task InvalidateFeiNiuAsync(AutomaticLyricsRecord? previous, int sourceRevision)
        {
            while (previous is not { Lyrics.Length: 0 } || previous.TrackPath != music.Path || previous.SourceRevision != sourceRevision)
            {
                if (await database.Lyrics.SaveAutomaticAsync(music.Id, FeiNiu, music.Path, sourceRevision,
                    LyricsDocument.Empty, previous?.Revision ?? 0, token).ConfigureAwait(false)) return;

                var current = await database.Lyrics.GetAutomaticAsync(music.Id, FeiNiu).ConfigureAwait(false);
                // An in-flight translation can advance the revision without changing the removed original.
                if (current is null || current.TrackPath != music.Path || current.SourceRevision != sourceRevision ||
                    previous is not null && (current.Lyrics != previous.Lyrics || current.LyricsFormat != previous.LyricsFormat)) return;
                previous = current;
            }
        }

        async Task SaveAutomaticAsync(string kind, AutomaticLyricsRecord? previous, int sourceRevision, LyricsDocument value)
        {
            automaticKind = kind;
            automaticSourceRevision = sourceRevision;
            automaticRevision = 0;
            if (previous?.TrackPath == music.Path && previous.SourceRevision == sourceRevision && previous.ReadDocument() == value)
            {
                automaticRevision = previous.Revision;
                return;
            }
            long expected = previous?.Revision ?? 0;
            if (await database.Lyrics.SaveAutomaticAsync(music.Id, kind, music.Path, sourceRevision, value, expected, token).ConfigureAwait(false))
                automaticRevision = expected + 1;
        }
    }

    private async Task<LyricsDocument?> ReadLocalAsync(string musicPath, string order, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(musicPath)) return null;
        string? folder = Path.GetDirectoryName(musicPath);
        if (folder is null) return null;
        string stem = Path.GetFileNameWithoutExtension(musicPath);
        foreach (string ext in LyricsFilePolicy.Extensions(order))
        {
            token.ThrowIfCancellationRequested();
            string file = Path.ChangeExtension(musicPath, ext);
            if (!File.Exists(file)) continue;
            try
            {
                string content = await LyricsFilePolicy.ReadAsync(file, token).ConfigureAwait(false);
                var document = TryImport(content, null, token);
                if (document is null) continue;
                foreach (string name in LyricsFilePolicy.TranslationNames(stem, ext, order))
                {
                    string translationFile = Path.Combine(folder, name);
                    if (!File.Exists(translationFile)) continue;
                    try
                    {
                        string translation = await LyricsFilePolicy.ReadAsync(translationFile, token).ConfigureAwait(false);
                        string normalized = parser.NormalizeTranslation(translation, token);
                        if (string.IsNullOrWhiteSpace(normalized)) continue;
                        document = document with { TranslationLrc = normalized };
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Xml.XmlException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException)
                    { logger.LogWarning(ex, "Could not read translation: {Path}", translationFile); }
                }
                foreach (string name in LyricsFilePolicy.PronunciationNames(stem, ext, order))
                {
                    string pronunciationFile = Path.Combine(folder, name);
                    if (!File.Exists(pronunciationFile)) continue;
                    try
                    {
                        string pronunciation = await LyricsFilePolicy.ReadAsync(pronunciationFile, token).ConfigureAwait(false);
                        string normalized = parser.NormalizeTranslation(pronunciation, token);
                        if (string.IsNullOrWhiteSpace(normalized)) continue;
                        document = document with { PronunciationLrc = normalized };
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Xml.XmlException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException)
                    { logger.LogWarning(ex, "Could not read pronunciation: {Path}", pronunciationFile); }
                }
                return document;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Xml.XmlException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException)
            { logger.LogWarning(ex, "Could not read lyrics: {Path}", file); }
        }
        return null;
    }

    private LyricsDocument? TryImport(string original, string? translation, CancellationToken token)
    {
        try
        {
            var document = parser.Import(original, translation, token, AppData.SystemLanguage);
            return parser.HasLyrics(document, token) ? document : null;
        }
        catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            logger.LogWarning(ex, "Invalid lyrics input or embedded translation");
            var raw = new LyricsDocument(new(original, LyricsFormat.Unknown), null);
            return parser.HasLyrics(raw, token) ? parser.Import(original, token: token, extractEmbeddedTranslation: false) : null;
        }
    }

    private List<LyricLine> Project(LyricsDocument document, double duration, CancellationToken token)
    {
        // 格式以内容为准，旧缓存可能记录过错误的格式。
        bool preserveExplicitTiming = parser.Detect(document.Original.Content) == LyricsFormat.Ttml;
        var parsed = parser.Parse(document, duration, token);
        // Explicit tags take precedence; untagged lines are routed by their script.
        // Han-only lyrics default to Mandarin because script alone cannot prove Yue.
        LyricsLanguage? documentLanguage = LyricsLanguagePolicy.Detect(document);
        bool allowPronunciation = documentLanguage is { } language
            && LyricsLanguagePolicy.IsEnabled(language);
        var result = new List<LyricLine>(parsed.Length);
        int nextDistinct = 0;
        for (int index = 0; index < parsed.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var source = parsed[index];
            bool allowLinePronunciation = allowPronunciation;
            if (documentLanguage is { } songLanguage
                && LyricsRomanizer.DetectLineLanguage(source.Text, songLanguage) is { } lineLanguage)
            {
                allowLinePronunciation = LyricsLanguagePolicy.IsEnabled(lineLanguage);
            }
            if (nextDistinct <= index)
            {
                nextDistinct = index + 1;
                while (nextDistinct < parsed.Length && parsed[nextDistinct].StartMs <= source.StartMs)
                    nextDistinct++;
            }
            // 旧格式的展示行尾一直由下一次入句决定；TTML 保留显式行尾及重叠。
            // 这些兼容处理只作用于发布快照，不改写解析缓存或持久化原文。
            double highlightEnd = nextDistinct < parsed.Length ? parsed[nextDistinct].StartMs
                : duration > 0 ? duration + 2000
                : preserveExplicitTiming ? source.EndMs : Math.Max(10500, source.StartMs + 2000);
            var line = new LyricLine
            {
                StartMs = source.StartMs,
                HasRealWordTiming = source.Words.Length > 0,
                EndMs = preserveExplicitTiming ? source.EndMs : highlightEnd,
                HighlightEndMs = preserveExplicitTiming ? Math.Max(source.EndMs, highlightEnd) : highlightEnd,
                TransLateText = source.Translation,
                PronunciationText = allowLinePronunciation ? source.Pronunciation : string.Empty
            };
            if (source.Words.Length > 0)
            {
                foreach (var word in source.Words)
                {
                    double wordDuration = Math.Max(0, word.EndMs - word.StartMs);
                    if (preserveExplicitTiming)
                        line.Words.Add(new LyricWord { Word = word.Text, StartMs = word.StartMs, DurationMs = wordDuration });
                    else
                    {
                        // 旧分词边界也是字浮／重音效果的音节边界，不能只保持整行文本相同。
                        var words = SplitEverything(word.Text);
                        for (int i = 0; i < words.Count; i++)
                            line.Words.Add(new LyricWord { Word = words[i], StartMs = word.StartMs + wordDuration * i / words.Count,
                                DurationMs = wordDuration / words.Count });
                    }
                }
                if (!preserveExplicitTiming)
                    ApplyLegacyWordTiming(line);
            }
            else
            {
                var words = SplitEverything(source.Text);
                double span = Math.Max(0, line.EndMs - source.StartMs - LineEndOffsetMs);
                for (int i = 0; i < words.Count; i++)
                    line.Words.Add(new LyricWord { Word = words[i], StartMs = source.StartMs + span * i / words.Count, DurationMs = span / words.Count });
            }
            result.Add(line);
        }
        return result;
    }

    private static void ApplyLegacyWordTiming(LyricLine line)
    {
        if (line.Words.Count == 0) return;
        var lastWord = line.Words[^1];
        double originalSpan = lastWord.StartMs + lastWord.DurationMs - line.StartMs;
        if (originalSpan > 0)
        {
            // 与旧 FixEndMs 相同：压缩整行的偏移和时长，为末字动画回落留出 300ms。
            double scale = Math.Max(0, originalSpan - LineEndOffsetMs) / originalSpan;
            foreach (var word in line.Words)
            {
                word.StartMs = line.StartMs + (word.StartMs - line.StartMs) * scale;
                word.DurationMs *= scale;
            }
        }
        else
        {
            double perWord = Math.Max(0, line.EndMs - line.StartMs - LineEndOffsetMs) / line.Words.Count;
            for (int i = 0; i < line.Words.Count; i++)
            {
                line.Words[i].StartMs = line.StartMs + perWord * i;
                line.Words[i].DurationMs = perWord;
            }
        }
    }

    public static List<string> SplitEverything(string input)
    {
        if (string.IsNullOrEmpty(input)) return [];
        var result = new List<string>();
        var span = input.AsSpan();
        int i = 0;
        int end = span.Length;

        while (i < end)
        {
            char c = span[i];
            if (IsCjkLetter(c)) { result.Add(span.Slice(i++, 1).ToString()); continue; }
            if (char.IsLetterOrDigit(c))
            {
                int start = i;
                i++;
                while (i < end && char.IsLetterOrDigit(span[i]) && !IsCjkLetter(span[i])) i++;
                result.Add(span.Slice(start, i - start).ToString());
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                int start = i;
                i++;
                while (i < end && char.IsWhiteSpace(span[i])) i++;
                result.Add(span.Slice(start, i - start).ToString());
                continue;
            }
            result.Add(span.Slice(i++, 1).ToString());
        }
        return result;
    }

    private static bool IsCjkLetter(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||   // CJK Unified Ideographs
        (c >= '\u3040' && c <= '\u30FF') ||   // Hiragana + Katakana
        (c >= '\uAC00' && c <= '\uD7AF');     // Hangul Syllables

}
