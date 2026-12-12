using AnimatedWin2dControls.Impressionist;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Graphics.Imaging;
using Windows.Foundation;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;

string fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures");
Directory.CreateDirectory(fixtures);
string large = Path.Combine(fixtures, "large_raw.bin");
string portrait = Path.Combine(fixtures, "portrait_raw.bin");
string small = Path.Combine(fixtures, "small_raw.bin");
await WritePng(large, 3072, 3072);
await WriteBmp(portrait, 800, 2400);
await WriteBmp(small, 320, 200);

string previousDisplay = Path.Combine(fixtures, "large_raw_display1536_v1.png");
await WritePng(previousDisplay, 1536, 1024);
File.SetLastWriteTimeUtc(large, DateTime.UtcNow.AddMinutes(-2));
File.SetLastWriteTimeUtc(previousDisplay, DateTime.UtcNow.AddMinutes(-1));
string shared = await PlaybackCoverImage.GetOrCreateAsync(large, default);
Check(Path.GetFileName(shared) == "large_raw_display1280_v2.png", "An old display cache was reused instead of being regenerated from the raw image.");
await ExpectSize(shared, 1280, 1280);
string portraitShared = await PlaybackCoverImage.GetOrCreateAsync(portrait, default);
await ExpectSize(portraitShared, 427, 1280);
Check(await PlaybackCoverImage.GetOrCreateAsync(small, default) == small, "小图应复用原文件");
await ExpectSize(small, 320, 200);
Console.WriteLine("PASS: 正方形/非正方形最长边 1280px，小图不放大");

string jpeg = Path.Combine(fixtures, "oriented_raw.bin");
using (var jpegSourceFile = File.OpenRead(portrait))
using (var jpegSource = jpegSourceFile.AsRandomAccessStream())
using (var jpegOutputFile = File.Create(jpeg))
using (var jpegOutput = jpegOutputFile.AsRandomAccessStream())
{
    var decoder = await BitmapDecoder.CreateAsync(jpegSource);
    using var bitmap = await decoder.GetSoftwareBitmapAsync();
    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, jpegOutput);
    encoder.SetSoftwareBitmap(bitmap);
    await encoder.BitmapProperties.SetPropertiesAsync(new[]
    {
        new KeyValuePair<string, BitmapTypedValue>("System.Photo.Orientation",
            new BitmapTypedValue((ushort)6, PropertyType.UInt16))
    });
    await encoder.FlushAsync();
}
await ExpectSize(jpeg, 2400, 800);
await ExpectSize(await PlaybackCoverImage.GetOrCreateAsync(jpeg, default), 1280, 427);

string png = Path.Combine(fixtures, "transparent_raw.bin");
using (var pngOutputFile = File.Create(png))
using (var pngOutput = pngOutputFile.AsRandomAccessStream())
{
    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, pngOutput);
    byte[] pixels = new byte[2048 * 1024 * 4];
    for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 200; pixels[i + 3] = 128; }
    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, 2048, 1024, 96, 96, pixels);
    await encoder.FlushAsync();
}
string pngShared = await PlaybackCoverImage.GetOrCreateAsync(png, default);
await ExpectSize(pngShared, 1280, 640);
using (var pngFile = File.OpenRead(pngShared))
using (var pngStream = pngFile.AsRandomAccessStream())
{
    var decoder = await BitmapDecoder.CreateAsync(pngStream);
    var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
        new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
    byte[] data = pixels.DetachPixelData();
    Check(data[3] == 128 && Math.Abs(data[0] - 200) <= 1, "缩放丢失 PNG 透明度或颜色");
}
Console.WriteLine("PASS: JPEG EXIF 旋转与 PNG 透明度");

await CheckDirectoryCoverAsync(fixtures, jpeg, png);
await CheckLocalCoverCacheAsync(fixtures, jpeg);
await CheckMatchedCoverRecoveryAsync(fixtures, small);
File.Delete(shared);
var merged = await Task.WhenAll(PlaybackCoverImage.GetOrCreateAsync(large, default),
    PlaybackCoverImage.GetOrCreateAsync(large, default));
Check(merged[0] == merged[1], "首次生成应共享同一文件");
long stamp = File.GetLastWriteTimeUtc(shared).Ticks;
Check(await PlaybackCoverImage.GetOrCreateAsync(large, default) == shared &&
    File.GetLastWriteTimeUtc(shared).Ticks == stamp, "热缓存不能重新编码");
Console.WriteLine("PASS: 并发首次生成及热缓存复用");

using (var mapped = ReadOnlyMappedStream.Open(shared))
using (var first = mapped.CloneStream())
using (var second = mapped.CloneStream())
{
    mapped.Dispose();
    first.Seek(10);
    Check(second.Position == 0, "克隆共享了读取位置");
    var decoder = await BitmapDecoder.CreateAsync(second);
    Check(decoder.PixelWidth == 1280, "所有者释放使克隆失效");
    using var input = first.GetInputStreamAt(0);
    using var bytes = input.AsStreamForRead();
    byte[] signature = new byte[8];
    await bytes.ReadExactlyAsync(signature);
    Check(signature.AsSpan().SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "带位置的输入流未读取正确内容");
}
Console.WriteLine("PASS: 映射流克隆独立位置及所有者提前释放");

string cancelled = Path.Combine(fixtures, "cancelled_raw.bin");
File.Copy(large, cancelled, true);
string cancelledCache = PlaybackCoverImage.GetCachePath(cancelled);
File.Delete(cancelledCache);
using (var cancellation = new CancellationTokenSource())
{
    cancellation.CancelAfter(1);
    try
    {
        await PlaybackCoverImage.GetOrCreateAsync(cancelled, cancellation.Token);
        throw new Exception("取消未传播");
    }
    catch (OperationCanceledException) { }
}
Check(!File.Exists(cancelledCache) && !Directory.EnumerateFiles(fixtures, "*.part").Any(),
    "取消后不能留下缓存或临时文件");
await PlaybackCoverImage.GetOrCreateAsync(cancelled, default);
Console.WriteLine("PASS: 取消不发布半成品，并允许重试");

string invalid = Path.Combine(fixtures, "invalid_raw.bin");
await File.WriteAllTextAsync(invalid, "invalid image");
try
{
    await PlaybackCoverImage.GetOrCreateAsync(invalid, default);
    throw new Exception("损坏图片未失败");
}
catch (Exception ex) when (ex.Message != "损坏图片未失败") { }
Check(!File.Exists(PlaybackCoverImage.GetCachePath(invalid)), "损坏图片不能进入缓存");

string replaced = Path.Combine(fixtures, "replaced_raw.bin");
File.Copy(large, replaced, true);
string replacedCache = await PlaybackCoverImage.GetOrCreateAsync(replaced, default);
File.Copy(portrait, replaced, true);
File.SetLastWriteTimeUtc(replacedCache, DateTime.UtcNow.AddMinutes(-1));
await ExpectSize(await PlaybackCoverImage.GetOrCreateAsync(replaced, default), 427, 1280);
Console.WriteLine("PASS: 损坏输入及源文件更新");

await CheckDiskCacheAsync(fixtures);
await CheckExpiredDisplayCachesAsync(fixtures, previousDisplay, shared, large, small);
if (args.Contains("--cache-only")) return;

using var media = new SystemMediaControlsService(NullLogger<SystemMediaControlsService>.Instance);
media.Initialize(new PlaybackCommands());
Check(media.SystemMediaControls is not null, "真实 SMTC 初始化失败");
await media.UpdateMediaInfoFromFile("高分辨率", "artist", "album", shared);
using (var transmitted = await media.SystemMediaControls.DisplayUpdater.Thumbnail.OpenReadAsync())
{
    var decoder = await BitmapDecoder.CreateAsync(transmitted);
    Check(decoder.PixelWidth == 1280 && decoder.PixelHeight == 1280, "SMTC 尺寸不符");
    using var expectedFile = File.OpenRead(shared);
    using var expected = expectedFile.AsRandomAccessStream();
    Check(transmitted.Size == expected.Size, "SMTC 未使用共享文件");
    // 比较整份编码数据，防止只检查尺寸而漏掉传错封面。
    using var actualBytes = transmitted.AsStreamForRead();
    var actualBuffer = new byte[8192];
    var expectedBuffer = new byte[8192];
    transmitted.Seek(0);
    int read;
    while ((read = await expectedFile.ReadAsync(expectedBuffer)) > 0)
    {
        await actualBytes.ReadExactlyAsync(actualBuffer.AsMemory(0, read));
        Check(expectedBuffer.AsSpan(0, read).SequenceEqual(actualBuffer.AsSpan(0, read)), "SMTC 内容不符");
    }
}
Console.WriteLine("PASS: 真实 SMTC 传出内容与共享 1280px 文件完全相同");

File.Delete(shared);
using (var retained = await media.SystemMediaControls.DisplayUpdater.Thumbnail.OpenReadAsync())
{
    var decoder = await BitmapDecoder.CreateAsync(retained);
    Check(decoder.PixelWidth == 1280, "清空缓存使当前 SMTC 封面失效");
}
await media.UpdateMediaInfoFromFile("release removed cache", "artist", "album", portraitShared);
shared = await PlaybackCoverImage.GetOrCreateAsync(large, default);
Console.WriteLine("PASS: 当前 SMTC 封面不阻止缓存删除，删除后在途读取仍可完成");

var requests = new List<Task>();
for (int i = 0; i < 40; ++i)
    requests.Add(media.UpdateMediaInfoFromFile("old-" + i, "artist", "album", shared));
requests.Add(media.UpdateMediaInfoFromFile("latest", "artist", "album", portraitShared));
await Task.WhenAll(requests);
Check(media.SystemMediaControls.DisplayUpdater.MusicProperties.Title == "latest", "旧更新覆盖当前歌曲");
using (var thumbnail = await media.SystemMediaControls.DisplayUpdater.Thumbnail.OpenReadAsync())
{
    var decoder = await BitmapDecoder.CreateAsync(thumbnail);
    Check(decoder.PixelWidth == 427 && decoder.PixelHeight == 1280, "切歌后传错封面");
}
await media.UpdateMediaInfoFromFile("missing cover", "artist", "album", invalid + ".missing");
Check(media.SystemMediaControls.DisplayUpdater.MusicProperties.Title == "missing cover", "缺失封面阻止元数据更新");
Console.WriteLine("PASS: 连续切歌只提交最新封面，缺失文件仍更新文字");

byte[] fallbackBytes = await File.ReadAllBytesAsync(small);
await media.UpdateMediaInfoFromFile("file preferred", "artist", "album", portraitShared, fallbackBytes);
await ExpectThumbnailSize(media, 427, 1280);
// 让已选定的原图在真正打开时不可用，覆盖检查与使用之间的失败。
using (var locked = new FileStream(small, FileMode.Open, FileAccess.Read, FileShare.None))
{
    await media.UpdateMediaInfoFromFile("bytes after open failure", "artist", "album", small, fallbackBytes);
    await ExpectThumbnailSize(media, 320, 200);
}
await media.UpdateMediaInfoFromFile("no file", "artist", "album", null, fallbackBytes);
await ExpectThumbnailSize(media, 320, 200);
requests.Clear();
for (int i = 0; i < 40; ++i)
    requests.Add(media.UpdateMediaInfoFromFile("cancel-fallback-" + i, "artist", "album", invalid + ".missing", fallbackBytes));
requests.Add(media.UpdateMediaInfoFromFile("latest file", "artist", "album", portraitShared));
await Task.WhenAll(requests);
Check(media.SystemMediaControls.DisplayUpdater.MusicProperties.Title == "latest file", "取消的字节兜底覆盖当前歌曲");
await ExpectThumbnailSize(media, 427, 1280);
Console.WriteLine("PASS: 原图优先、打开失败转字节、无文件字节兜底及兜底取消");

// 两组使用同一分辨率/编码文件和真实 SMTC；不包含测试图生成与首次编码。
await media.UpdateMediaInfoFromFile("warm", "artist", "album", shared);
await Measure("同尺寸字节数组提交", async () =>
{
    byte[] bytes = await File.ReadAllBytesAsync(shared);
    await media.UpdateMediaInfo("array", "artist", "album", bytes);
});
await Measure("共享热缓存文件流提交", async () =>
{
    string path = await PlaybackCoverImage.GetOrCreateAsync(large, default);
    await media.UpdateMediaInfoFromFile("stream", "artist", "album", path);
});

requests.Clear();
for (int i = 0; i < 40; ++i)
    requests.Add(media.UpdateMediaInfoFromFile("shutdown-" + i, "artist", "album",
        i % 2 == 0 ? shared : invalid + ".missing", fallbackBytes));
await media.StopAsync();
Check(requests.All(task => task.IsCompleted), "退出未等待全部旧更新");
await Task.WhenAll(requests);
media.Dispose();
foreach (string path in new[] { shared, portraitShared })
{
    using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
}
Console.WriteLine("PASS: 退出排空全部更新并释放封面文件句柄");

static async Task ExpectThumbnailSize(SystemMediaControlsService media, uint width, uint height)
{
    using var thumbnail = await media.SystemMediaControls.DisplayUpdater.Thumbnail.OpenReadAsync();
    var decoder = await BitmapDecoder.CreateAsync(thumbnail);
    Check(decoder.OrientedPixelWidth == width && decoder.OrientedPixelHeight == height,
        "SMTC 兜底封面内容不符");
}

static async Task ExpectSize(string path, uint width, uint height)
{
    using var file = File.OpenRead(path);
    using var stream = file.AsRandomAccessStream();
    var decoder = await BitmapDecoder.CreateAsync(stream);
    Check(decoder.OrientedPixelWidth == width && decoder.OrientedPixelHeight == height,
        $"图片尺寸 {decoder.OrientedPixelWidth}×{decoder.OrientedPixelHeight}，期望 {width}×{height}");
}

static async Task WritePng(string path, int width, int height)
{
    using var file = File.Create(path);
    using var output = file.AsRandomAccessStream();
    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
    var pixels = new byte[width * height * 4];
    for (int index = 0; index < pixels.Length; index += 4)
    {
        pixels[index] = (byte)(index / 128);
        pixels[index + 1] = (byte)(index / (width * 4));
        pixels[index + 3] = 255;
    }
    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, pixels);
    await encoder.FlushAsync();
}

static async Task CheckDiskCacheAsync(string fixtures)
{
    var (width, height) = CoverImageLimits.LimitSize(80, 25000, 150, 1280);
    Check(width == 4 && height == 1280, "The requested width left the portrait output unbounded.");
    Check(!CoverImageLimits.IsSourceSizeSupported(100_000, 100_000), "The decoder accepted excessive source pixels.");
    using (var input = new MemoryStream([0, 1, 2, 3, 4]))
    {
        try
        {
            await CoverEncodedData.ReadStreamAsync(input, 2, 4, default);
            throw new Exception("An inaccurate declared length bypassed the actual stream limit.");
        }
        catch (InvalidDataException) { }
    }

    string root = Path.Combine(fixtures, "clear-" + Guid.NewGuid().ToString("N"));
    string thumbnails = Path.Combine(root, "Cache", "Thumbnails");
    Directory.CreateDirectory(thumbnails);
    string valid = Path.Combine(thumbnails, "fixture_777.bmp");
    var thumb = new CoverThumbnail.Pixels(2, 2, new byte[16]);
    await CoverThumbnail.WriteAsync(valid, thumb, static (temporary, destination) => File.Move(temporary, destination, true), default);
    Check(await CoverThumbnail.TryReadAsync(valid, 150, default) is { Width: 2, Height: 2 },
        "The shared BMP reader rejected a valid cache commit.");

    var bmp = await File.ReadAllBytesAsync(valid);
    foreach (int offset in new[] { 2, 10, 14, 22, 26, 28, 30, 34 })
    {
        byte[] malformed = (byte[])bmp.Clone();
        malformed[offset] ^= 0x10;
        if (offset == 22) BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(22), int.MinValue);
        string path = Path.Combine(thumbnails, $"malformed_{offset}.bmp");
        await File.WriteAllBytesAsync(path, malformed);
        Check(await CoverThumbnail.TryReadAsync(path, 150, default) is null && File.Exists(path),
            $"Invalid BMP field at {offset} was accepted or the reader removed the file.");
        File.Delete(path);
    }

    string raw = Path.Combine(root, "Cache", "fixture_raw.bin");
    int stale = PlaybackCoverCache.Generation;
    using (PlaybackCoverCache.BeginClear())
    {
        await PlaybackCoverCache.StoreAsync(raw, bmp, default, stale);
        Check(!File.Exists(raw), "An in-flight writer restored the cache while it was clearing.");
    }
    await PlaybackCoverCache.StoreAsync(raw, bmp, default, stale);
    Check(!File.Exists(raw), "An old generation published after clear.");
    await PlaybackCoverCache.StoreAsync(raw, bmp, default);
    await PlaybackCoverCache.StoreAsync(raw, new byte[bmp.Length], default);
    Check((await File.ReadAllBytesAsync(raw)).All(static value => value == 0),
        "A same-length replacement left the previous image cached.");

    string protectedDirectory = Path.Combine(root, "VersionCovers");
    Directory.CreateDirectory(protectedDirectory);
    string version = Path.Combine(protectedDirectory, "1-original.bin");
    await File.WriteAllBytesAsync(version, bmp);
    string remote = WebDavCachePaths.Covers(root);
    Directory.CreateDirectory(remote);
    string oldRemote = WebDavCachePaths.Cover(root, "old-remote");
    string oldDisplay = PlaybackCoverImage.GetCachePath(oldRemote);
    string marker = Path.Combine(remote, "fixture_user.txt");
    string recentRaw = Path.Combine(root, "Cache", "recent_raw.bin");
    string legacyMatch = Path.Combine(root, "track_album_artist.bin");
    const long MiB = 1024L * 1024;
    WriteSizedFile(raw, 513 * MiB);
    WriteSizedFile(oldRemote, 257 * MiB);
    WriteSizedFile(oldDisplay, 8 * MiB);
    File.SetLastWriteTimeUtc(oldRemote, DateTime.UtcNow.AddDays(-2));
    File.SetLastWriteTimeUtc(raw, DateTime.UtcNow.AddDays(-1));
    File.WriteAllText(marker, "leave this file alone");
    File.WriteAllBytes(legacyMatch, bmp);

    var audio = new RemoteAudioCache();
    audio.Configure(false, root, null);
    var maintenance = new DiskCacheMaintenance(audio,
        error => throw new InvalidOperationException("Automatic disk maintenance failed.", error));
    var song = new WebDavEntry("/song", "song", false, 64, "\"strong\"", null);
    try
    {
        maintenance.Start();
        await PlaybackCoverCache.StoreAsync(recentRaw, bmp, default);
        await maintenance.WhenIdle;
        Check(File.Exists(raw) && File.Exists(oldRemote) && File.Exists(oldDisplay) &&
            await CoverThumbnail.TryReadAsync(valid, 777, default) is { Width: 2 } && audio.Acquire("song", song) is null,
            "Disabled limits must preserve both large cover caches and a readable thumbnail.");
        audio.Configure(true, root, null);
        await using (var writer = audio.Acquire("song", song))
            Check(writer is not null && writer.TryWrite(0, new byte[64]), "Audio caching must work without a disk limit.");
        await maintenance.WhenIdle;
        Check(audio.HasCompleteFile("song", song) && File.Exists(raw) && File.Exists(oldRemote),
            "Enabling playback caching silently enabled automatic eviction.");

        // All individual caches fit. Only the aggregate exceeds this limit.
        audio.Configure(false, root, 771 * MiB);
        await maintenance.WhenIdle;
        Check(!File.Exists(oldDisplay) && File.Exists(raw) && File.Exists(oldRemote) && File.Exists(valid),
            "Shared capacity did not retire the display copy first, or still enforced an old per-category cap.");
        Check(audio.HasCompleteFile("song", song) && audio.Acquire("new", song) is null,
            "Turning off downloads must preserve complete audio.");
        using var reader = new FileStream(oldRemote, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        audio.Configure(true, root, 600 * MiB);
        await maintenance.WhenIdle;
        Check(!File.Exists(oldRemote) && reader.ReadByte() == 0 && File.Exists(raw) && File.Exists(recentRaw),
            "Lowering the combined limit did not preserve the active cover reader.");

        using (PlaybackCoverCache.BeginClear()) CoverDiskMaintenance.Clear(root);
        Check(File.Exists(legacyMatch) && !CoverDiskMaintenance.CanReadLegacyMatches(root) && !File.Exists(recentRaw) &&
            !File.Exists(raw) && !File.Exists(valid) && File.Exists(version) && File.Exists(marker),
            "Manual clearing left managed covers or removed unrelated files.");

        string analysis = Directory.CreateDirectory(Path.Combine(root, "Analysis")).FullName;
        string features = Path.Combine(analysis, "Features.db");
        string loudness = Path.Combine(Directory.CreateDirectory(Path.Combine(analysis, "Loudness")).FullName, new string('A', 64) + ".bin");
        WriteSizedFile(features, 96);
        WriteSizedFile(loudness, 28);
        File.SetLastWriteTimeUtc(loudness, DateTime.UtcNow.AddDays(-2));
        int notifications = 0;
        await using (var lease = audio.AcquireCompleteRead("song", song))
        {
            Check(lease is not null, "Missing audio lease.");
            audio.Configure(true, root, 128);
            audio.ContentsChanged += () => Interlocked.Increment(ref notifications);
            await maintenance.WhenIdle;
            Check(!File.Exists(loudness) && File.Exists(features) && lease!.IsCurrent && audio.HasCompleteFile("song", song),
                "Analysis bytes were omitted or an active lease or database was deleted.");
            Check(audio.Acquire("too-large", song with { Length = 129 }) is null, "Oversized download admitted.");
        }
        await maintenance.WhenIdle;
        Check(!audio.HasCompleteFile("song", song) && notifications == 1 && File.Exists(features),
            "Last lease did not retry shared eviction or notify audio availability exactly once.");

        // A reservation competes with covers before commit. The partial and its reservation
        // must not be charged twice, and policy edits alone must not trigger analysis sweeps.
        audio.Configure(true, root, 239);
        await PlaybackCoverCache.StoreAsync(recentRaw, bmp, default);
        await using (var writer = audio.Acquire("reserved", song))
        {
            Check(writer is not null && writer.TryWrite(0, new byte[64]), "Could not reserve audio.");
            await maintenance.WhenIdle;
            Check(File.Exists(recentRaw), "A partial download was charged twice.");
            audio.Configure(true, root, 200);
            await maintenance.WhenIdle;
            Check(!File.Exists(recentRaw) && writer!.CanWrite && notifications == 1,
                "Audio reservation was omitted or a settings change signaled new library content.");
            writer!.Abandon();
        }
        await maintenance.WhenIdle;
        Check(audio.ReservedBytes == 0, "Canceled audio reservation leaked.");
        await PlaybackCoverCache.StoreAsync(recentRaw, bmp, default);
        audio.Configure(true, root, null);
        await maintenance.WhenIdle;
        Check(File.Exists(recentRaw), "A queued trim ignored a disabled limit.");
        audio.Configure(false, root, 1);
        audio.Configure(false, Path.Combine(root, "other"), 1);
        await maintenance.WhenIdle;
        Check(File.Exists(recentRaw), "A queued trim touched the previous cache location.");
    }
    finally
    {
        await maintenance.StopAsync();
    }
    Console.WriteLine("PASS: BMP validation, manual clearing, shared disk limit, independent switches, leases, analysis and cache relocation");
}

static async Task CheckExpiredDisplayCachesAsync(string fixtures, string previousDisplay, string currentDisplay,
    string largeRawFixture, string smallRawFixture)
{
    string root = Path.Combine(fixtures, "displays-" + Guid.NewGuid().ToString("N"));
    string cache = Directory.CreateDirectory(Path.Combine(root, "Cache")).FullName;
    string displays = Directory.CreateDirectory(Path.Combine(cache, "Display")).FullName;
    string remote = Directory.CreateDirectory(WebDavCachePaths.Covers(root)).FullName;
    string legacyOnly = Path.Combine(remote, "legacy-only_raw_display1536_v1.png");
    string legacyOnlyRaw = WebDavCachePaths.Cover(root, "legacy-only");
    string legacyOnlyCurrent = PlaybackCoverImage.GetCachePath(legacyOnlyRaw);
    string unconvertedRaw = Path.Combine(cache, "unconverted_raw.bin");
    string unconvertedOld = Path.Combine(cache, "unconverted_raw_display1536_v1.png");
    string unconvertedCurrent = PlaybackCoverImage.GetCachePath(unconvertedRaw);
    string corruptRaw = Path.Combine(cache, "corrupt_raw.bin");
    string corruptOld = Path.Combine(cache, "corrupt_raw_display1536_v1.png");
    string corruptCurrent = PlaybackCoverImage.GetCachePath(corruptRaw);
    string localRaw = Path.Combine(cache, "local_raw.bin");
    string remoteRaw = Path.Combine(remote, "remote_raw.bin");
    string versionKey = "1-" + new string('A', 64);
    string versionRaw = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "VersionCovers")).FullName, versionKey + ".bin");
    string versionLogicalPath = Path.Combine(displays, versionKey + ".bin");
    string localCurrent = PlaybackCoverImage.GetCachePath(localRaw);
    string versionCurrent = PlaybackCoverImage.GetCachePath(versionLogicalPath);
    string remoteCurrent = PlaybackCoverImage.GetCachePath(remoteRaw);
    string unrelated = Path.Combine(displays, "user copy_display1536_v1.png");
    string outsideCache = Directory.CreateDirectory(Path.Combine(root, "External")).FullName;
    string externalOld = Path.Combine(outsideCache, "local_raw_display1536_v1.png");
    string externalRaw = Path.Combine(outsideCache, "local_raw.bin");
    string thumbnails = Directory.CreateDirectory(Path.Combine(cache, "Thumbnails")).FullName;
    string thumbnail = Path.Combine(thumbnails, "local_150.bmp");
    string maxThumbnail = Path.Combine(thumbnails, "local_1280.bmp");
    string oversizedThumbnail = Path.Combine(thumbnails, "offline-only_1536.bmp");
    string migratedThumbnail = Path.Combine(thumbnails, "offline-only_1280.bmp");
    string[] expired =
    [
        Path.Combine(cache, "local_raw_display1536_v1.png"),
        Path.Combine(displays, versionKey + "_display1536_v1.png"),
        Path.Combine(remote, "remote_raw_display1536_v1.png")
    ];
    foreach (string destination in expired.Append(legacyOnly).Append(unrelated).Append(externalOld))
        File.Copy(previousDisplay, destination);
    foreach (string destination in new[] { localCurrent, versionCurrent, remoteCurrent })
        File.Copy(currentDisplay, destination);
    foreach (string destination in new[] { localRaw, versionRaw, remoteRaw, externalRaw, thumbnail, maxThumbnail })
        File.Copy(smallRawFixture, destination);
    const int thumbnailWidth = 1536;
    const int thumbnailHeight = 768;
    byte[] pixels = new byte[thumbnailWidth * thumbnailHeight * 4];
    for (int i = 0; i < pixels.Length; i += 4)
    {
        pixels[i] = 48;
        pixels[i + 1] = 64;
        pixels[i + 2] = 96;
        pixels[i + 3] = 128;
    }
    await CoverThumbnail.WriteAsync(oversizedThumbnail, new(thumbnailWidth, thumbnailHeight, pixels),
        static (temporary, destination) => File.Move(temporary, destination), default);
    byte[] incompleteBmp = new byte[54];
    using (var stream = File.OpenRead(oversizedThumbnail))
        await stream.ReadExactlyAsync(incompleteBmp);
    await File.WriteAllBytesAsync(migratedThumbnail, incompleteBmp);
    File.Copy(largeRawFixture, unconvertedRaw);
    File.Copy(previousDisplay, unconvertedOld);
    File.Copy(previousDisplay, corruptOld);
    await File.WriteAllTextAsync(corruptRaw, "This is not an image.");
    DateTime corruptTime = File.GetLastWriteTimeUtc(corruptOld).AddMinutes(-1);
    File.SetLastWriteTimeUtc(corruptRaw, corruptTime);
    File.Copy(currentDisplay, corruptCurrent);
    File.SetLastWriteTimeUtc(corruptCurrent, corruptTime.AddMinutes(-1));
    byte[] incompletePng = new byte[24];
    using (var stream = File.OpenRead(currentDisplay))
        await stream.ReadExactlyAsync(incompletePng);
    await File.WriteAllBytesAsync(unconvertedCurrent, incompletePng);

    using var oldReader = ReadOnlyMappedStream.Open(expired[0]);
    var audio = new RemoteAudioCache();
    audio.Configure(false, root, null);
    var maintenance = new DiskCacheMaintenance(audio,
        error => throw new InvalidOperationException("Display cache maintenance failed.", error));
    try
    {
        maintenance.Start();
        foreach (string path in expired)
            await WaitForEviction(path);
        Check(File.Exists(legacyOnly) && !File.Exists(legacyOnlyCurrent),
            "An obsolete name was deleted while its display file was the only cover copy.");
        Check(File.Exists(unconvertedOld) && File.Exists(corruptOld),
            "An unverified replacement caused the last known-good display to be deleted.");
        string[] retainedPaths =
        [
            localCurrent, versionCurrent, remoteCurrent, localRaw, versionRaw, remoteRaw,
            unrelated, externalOld, externalRaw, thumbnail, maxThumbnail, oversizedThumbnail, migratedThumbnail
        ];
        foreach (string path in retainedPaths)
            Check(File.Exists(path), $"Display cleanup removed {Path.GetFileName(path)}.");
        using (var retained = oldReader.CloneStream())
        {
            var decoder = await BitmapDecoder.CreateAsync(retained);
            Check(decoder.PixelWidth == 1536 && decoder.PixelHeight == 1024,
                "Removing an obsolete path invalidated its open reader.");
        }

        Check(await PlaybackCoverImage.GetOrCreateAsync(unconvertedRaw, default) == unconvertedCurrent,
            "An incomplete current image was reused even though the raw image was readable.");
        await ExpectSize(unconvertedCurrent, 1280, 1280);
        await WaitForEviction(unconvertedOld);
        Check(await PlaybackCoverImage.GetOrCreateAsync(corruptRaw, default) == corruptCurrent,
            "A corrupt source prevented recovery from its matching old display copy.");
        await ExpectSize(corruptCurrent, 1280, 853);
        await WaitForEviction(corruptOld);

        var generated = await Task.WhenAll(PlaybackCoverImage.GetOrCreateAsync(legacyOnlyRaw, default),
            PlaybackCoverImage.GetOrCreateAsync(legacyOnlyRaw, default));
        Check(generated.All(path => path == legacyOnlyCurrent) && !File.Exists(legacyOnlyRaw),
            "A display-only cover did not regenerate once at the current cache path.");
        await ExpectSize(legacyOnlyCurrent, 1280, 853);
        await WaitForEviction(legacyOnly);
        Check(await PlaybackCoverImage.GetOrCreateAsync(legacyOnlyRaw, default) == legacyOnlyCurrent,
            "The regenerated cache was not readable after the old display was removed.");

        Check(await CoverThumbnail.TryReadAsync(oversizedThumbnail, 1280, default) is null,
            "The normal cache reader accepted an oversized thumbnail.");
        var resized = await CoverThumbnail.TryReadLegacyResizedAsync(oversizedThumbnail, 1280, default)
            ?? throw new InvalidOperationException("The legacy thumbnail could not be resized.");
        Check(resized is { Width: 1280, Height: 640 } && resized.Bytes.AsSpan(0, 4).SequenceEqual(new byte[] { 48, 64, 96, 128 }),
            "Thumbnail migration did not preserve the aspect ratio or premultiplied pixels.");
        int generation = PlaybackCoverCache.Generation;
        using (PlaybackCoverCache.BeginClear())
            await CoverThumbnail.WriteAsync(migratedThumbnail, resized, (from, to) => PlaybackCoverCache.TryPublish(from, to, generation), default);
        Check(File.Exists(oversizedThumbnail) && new FileInfo(migratedThumbnail).Length == incompleteBmp.Length,
            "A rejected cache publication replaced the old or incomplete thumbnail.");
        generation = PlaybackCoverCache.Generation;
        DateTime previousWrite = File.GetLastWriteTimeUtc(oversizedThumbnail);
        await CoverThumbnail.WriteAsync(migratedThumbnail, resized, (from, to) =>
        {
            File.SetLastWriteTimeUtc(from, previousWrite);
            PlaybackCoverCache.TryPublish(from, to, generation);
        }, default);
        await WaitForEviction(oversizedThumbnail);
        Check(await CoverThumbnail.TryReadAsync(migratedThumbnail, 1280, default) is { Width: 1280, Height: 640 },
            "The migrated thumbnail was not readable after the old copy was retired.");
    }
    finally
    {
        await maintenance.StopAsync();
    }
    Console.WriteLine("PASS: 旧展示图和缩略图过期、仅存旧副本迁移、并发生成与现存封面保留");
}

static async Task CheckMatchedCoverRecoveryAsync(string fixtures, string image)
{
    byte[] bytes = await File.ReadAllBytesAsync(image);
    byte[] digest = new byte[8];
    BinaryPrimitives.WriteUInt64LittleEndian(digest, XxHash64.HashToUInt64(bytes));
    string hash = Convert.ToHexString(digest);
    string audioDirectory = Directory.CreateDirectory(Path.Combine(fixtures, "matched-cover-audio")).FullName;
    string audioPath = Path.Combine(audioDirectory, "without-cover.mp3");
    await File.WriteAllBytesAsync(audioPath, [0]);
    var music = new Music
    {
        Id = 1, Path = audioPath, Extension = "mp3", Title = "Song", Author = "Artist", Album = "Album",
        ImageHash = hash, CoverAudioWriteTicks = LocalCoverSource.GetAudioState(audioPath).WrittenUtc.Ticks,
        CoverSourceStamp = LocalCoverSource.GetDirectoryState(audioDirectory, true, default).Revision
    };
    var request = CoverRequest.Capture(music);
    AppSettings.IsAutoCoverEnabled = true;
    try
    {
        foreach (bool legacy in new[] { false, true })
        {
            string root = Directory.CreateDirectory(Path.Combine(fixtures, legacy ? "legacy-match" : "current-match")).FullName;
            AppSettings.MusicCoverCache = root;
            string identity = "4:Song5:Album6:Artist";
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            string matchedPath = legacy ? Path.Combine(root, "Song_Album_Artist.bin") : Path.Combine(root, "Cache", "Matched", key + ".bin");
            Directory.CreateDirectory(Path.GetDirectoryName(matchedPath)!);
            string raw = ToolUtils.GetRawCachePath(hash);
            if (File.Exists(raw)) File.Delete(raw);
            await File.WriteAllBytesAsync(matchedPath, bytes);

            var result = await ToolUtils.ReadCoverAsync(request, default);
            string kind = legacy ? "Legacy" : "Current";
            Check(result is { } cover && cover.Version == request && cover.Bytes.AsSpan().SequenceEqual(bytes),
                kind + " matching cache did not restore the assigned image.");
            Check(File.Exists(raw) && ToolUtils.FindRawCachePath(hash) == raw,
                kind + " matching cache did not restore the raw file used by playback views.");
            byte[] restored = await File.ReadAllBytesAsync(raw);
            Check(bytes.AsSpan().SequenceEqual(restored), kind + " matching cache changed the image bytes.");
            Check(request.IsCurrent(), kind + " matching cache changed the assigned cover identity or source metadata.");
        }
    }
    finally
    {
        AppSettings.MusicCoverCache = "";
        AppSettings.IsAutoCoverEnabled = false;
    }
    Console.WriteLine("PASS: 恢复当前和旧版匹配封面的播放原图缓存并保持来源");
}

static async Task CheckLocalCoverCacheAsync(string fixtures, string jpeg)
{
    string directory = Path.Combine(fixtures, "source-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    string path = Path.Combine(directory, "audio.flac");
    string sidecar = Path.Combine(directory, "cover.jpg");
    File.WriteAllBytes(path, [1]);
    File.Copy(jpeg, sidecar);
    var audio = LocalCoverSource.GetAudioState(path);
    var folder = LocalCoverSource.GetDirectoryState(directory, false, default);
    long ticks = audio.WrittenUtc.Ticks;
    Check(LocalCoverSource.IsKnownCacheCurrent(path, folder.Revision, ticks), "Previously validated local art missed memory.");

    File.SetLastWriteTimeUtc(path, audio.WrittenUtc.AddMinutes(1));
    LocalCoverSource.InvalidatePath(path);
    Check(!LocalCoverSource.IsKnownCacheCurrent(path, folder.Revision, ticks) &&
        !LocalCoverSource.IsCacheCurrent(LocalCoverSource.GetAudioState(path), folder, folder.Revision, ticks),
        "A watched audio change reused an old thumbnail revision.");
    ticks = LocalCoverSource.GetAudioState(path).WrittenUtc.Ticks;
    File.Delete(sidecar);
    LocalCoverSource.InvalidatePath(sidecar);
    Check(!LocalCoverSource.IsKnownCacheCurrent(path, folder.Revision, ticks) &&
        LocalCoverSource.GetDirectoryState(directory, false, default).Revision == "",
        "A watched folder change reused an old thumbnail revision.");

    string watched = Directory.CreateDirectory(Path.Combine(fixtures, "watched-album")).FullName;
    string watchedPath = Path.Combine(watched, "song.flac");
    string lockedCover = Path.Combine(watched, "cover.jpg");
    File.Copy(jpeg, lockedCover);
    File.WriteAllBytes(watchedPath, [1]);
    byte[] bytes = File.ReadAllBytes(jpeg);
    byte[] digest = new byte[8];
    BinaryPrimitives.WriteUInt64LittleEndian(digest, XxHash64.HashToUInt64(bytes));
    var song = new Music { Path = watchedPath, ImageHash = Convert.ToHexString(digest) };
    var request = CoverRequest.Capture(song);
    string oldRoot = AppSettings.MusicCoverCache;
    AppSettings.MusicCoverCache = Directory.CreateDirectory(Path.Combine(fixtures, "watched-cache")).FullName;
    LocalCoverSource.BeginWatch(watched, trustExisting: true);
    try
    {
        string raw = ToolUtils.GetRawCachePath(song.ImageHash);
        Directory.CreateDirectory(Path.GetDirectoryName(raw)!);
        File.WriteAllBytes(raw, bytes);
        using var locked = File.Open(lockedCover, FileMode.Open, FileAccess.Read, FileShare.None);
        Check(request.IsKnownLocalCacheCurrent() && request.IsLocalCacheCurrent(raw, default),
            "Unchanged watched cache required a source probe.");
        LocalCoverSource.GetAudioState(path);
        LocalCoverSource.GetDirectoryState(directory, false, default);
        File.Copy(jpeg, sidecar);
        await Task.Delay(TimeSpan.FromMilliseconds(10_050));
        Check(!LocalCoverSource.IsKnownCacheCurrent(path, "", ticks) &&
            LocalCoverSource.GetDirectoryState(directory, false, default) == folder,
            "An unmonitored directory did not refresh after the metadata lifetime.");
        Check(request.IsKnownLocalCacheCurrent() && request.IsLocalCacheCurrent(raw, default) &&
            await ToolUtils.ReadCoverAsync(request, default) is { } hit && hit.Bytes.AsSpan().SequenceEqual(bytes),
            "A watched thumbnail or raw cover probed a locked source after ten seconds.");
        LocalCoverSource.InvalidatePath(lockedCover);
        Check(!request.IsKnownLocalCacheCurrent(), "Sidecar invalidation retained watched pixels.");
        Console.WriteLine("PASS: watched pixels, thumbnail and raw cover bypass a locked source after 10 seconds");
    }
    finally
    {
        LocalCoverSource.EndWatch(watched);
        AppSettings.MusicCoverCache = oldRoot;
    }

    Directory.Delete(directory, recursive: true);
    LocalCoverSource.ClearCache();
    audio = LocalCoverSource.GetAudioState(path);
    var offline = LocalCoverSource.GetDirectoryState(directory, false, default);
    Check(!audio.Exists && !offline.Exists && LocalCoverSource.IsCacheCurrent(audio, offline, folder.Revision, ticks) &&
        LocalCoverSource.IsKnownCacheCurrent(path, folder.Revision, ticks),
        "An unplugged source invalidated its previously verified artwork.");
    Console.WriteLine("PASS: warm local metadata, watched changes, bounded unmonitored refresh, and offline reuse");
}

static void WriteSizedFile(string path, long length)
{
    using var file = File.Create(path);
    file.SetLength(length);
}

static async Task WaitForEviction(string path)
{
    for (int i = 0; i < 100 && File.Exists(path); ++i)
        await Task.Delay(50);
    Check(!File.Exists(path), $"Automatic cache maintenance did not evict {Path.GetFileName(path)}.");
}

static async Task WriteBmp(string path, int width, int height)
{
    await using var file = File.Create(path);
    byte[] header = new byte[54];
    header[0] = (byte)'B'; header[1] = (byte)'M';
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(2), 54 + width * height * 4);
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(10), 54);
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(14), 40);
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(18), width);
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(22), -height);
    BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(26), 1);
    BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(28), 32);
    await file.WriteAsync(header);
    byte[] row = new byte[width * 4];
    var random = new Random(42);
    for (int y = 0; y < height; ++y)
    {
        random.NextBytes(row);
        for (int x = 3; x < row.Length; x += 4) row[x] = 255;
        await file.WriteAsync(row);
    }
}

static async Task Measure(string name, Func<Task> operation)
{
    await operation();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
    long before = GC.GetTotalAllocatedBytes(true);
    var elapsed = Stopwatch.StartNew();
    const int iterations = 10;
    for (int i = 0; i < iterations; ++i) await operation();
    elapsed.Stop();
    long allocated = GC.GetTotalAllocatedBytes(true) - before;
    Console.WriteLine($"MEASURE: {name}: {allocated / iterations:N0} B/update; " +
        $"{elapsed.Elapsed.TotalMilliseconds / iterations:F1} ms/update; " +
        $"10 updates GC={GC.CollectionCount(0) - gen0}/{GC.CollectionCount(1) - gen1}/{GC.CollectionCount(2) - gen2}");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static async Task CheckDirectoryCoverAsync(string fixtures, string jpeg, string png)
{
    string dir = Path.Combine(fixtures, "cue-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var music = new WinUIMusicPlayer.Model.Music { Path = Path.Combine(dir, "image.flac") };
        string cover = Path.Combine(dir, "cover.jpg");
        File.Copy(jpeg, Path.Combine(dir, "back.jpg"));
        Check(WinUIMusicPlayer.Utils.LocalCoverSource.GetRevision(dir, true, default) == "", "Back cover excluded");
        File.Copy(jpeg, cover);
        File.Copy(png, Path.Combine(dir, "folder.png"));
        string stamp = WinUIMusicPlayer.Utils.LocalCoverSource.GetRevision(dir, true, default);
        int opens = 0;
        byte[] Embedded(WinUIMusicPlayer.Model.Music _) { Interlocked.Increment(ref opens); return []; }
        var reads = await Task.WhenAll(Enumerable.Range(0, 9).Select(_ =>
            WinUIMusicPlayer.Utils.LocalCoverSource.ReadAsync(music, stamp, Embedded, default)));
        Check(opens == 0 && reads.All(b => b.AsSpan().SequenceEqual(File.ReadAllBytes(jpeg))),
            "Missing CUE image bypasses embedded parsing and retains the directory cover");
        byte[] absent = await WinUIMusicPlayer.Utils.LocalCoverSource.ReadAsync(music, "", Embedded, default);
        Check(absent.Length == 0 && opens == 0, "No directory art reports empty to the caller so its fallback can run");
        // Restoration uses a fresh existence check even when the surrounding directory revision stays unchanged.
        File.WriteAllBytes(music.Path, [1]);
        // Windows treats a zero FILETIME on SetFileTime as a request to leave the timestamp unchanged.
        // Give the absent cache entry the restored file's metadata to exercise an equal-timestamp collision.
        const System.Reflection.BindingFlags slotFlags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var coverSlot = typeof(WinUIMusicPlayer.Utils.LocalCoverSource).GetMethod("SlotFor", slotFlags)!.Invoke(null, [music.Path])!;
        coverSlot.GetType().GetField("AudioTime", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(coverSlot, File.GetLastWriteTimeUtc(music.Path));
        var restoredReads = await Task.WhenAll(Enumerable.Range(0, 9).Select(_ =>
            WinUIMusicPlayer.Utils.LocalCoverSource.ReadAsync(music, stamp, Embedded, default)));
        byte[] restored = restoredReads[0];
        Check(opens == 1 && restored.AsSpan().SequenceEqual(File.ReadAllBytes(jpeg)) &&
            restoredReads.All(result => ReferenceEquals(restored, result)),
            "Nine consumers share the restored audio's embedded attempt and directory cover");
        var restoredAgain = await WinUIMusicPlayer.Utils.LocalCoverSource.ReadAsync(music, stamp, Embedded, default);
        Check(opens == 1 && ReferenceEquals(restored, restoredAgain), "Existing tracks share successful artwork");
        var time = File.GetLastWriteTimeUtc(cover);
        File.WriteAllBytes(cover, new byte[new FileInfo(cover).Length]);
        File.SetLastWriteTimeUtc(cover, time);
        string replaced = WinUIMusicPlayer.Utils.LocalCoverSource.GetRevision(dir, true, default);
        Check(replaced != stamp, "Equal-size replacement with preserved timestamp invalidates artwork");
        var fallback = await WinUIMusicPlayer.Utils.LocalCoverSource.ReadAsync(music, replaced, Embedded, default);
        Check(fallback.AsSpan().SequenceEqual(File.ReadAllBytes(png)), "Damaged front cover falls back to folder.png");
        Console.WriteLine("PASS: missing audio bypasses embedded parsing, restores artwork, and preserves directory fallback");
    }
    finally { Directory.Delete(dir, true); }
}
