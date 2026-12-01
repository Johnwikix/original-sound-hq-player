using ATL;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.International.Converters.PinYinConverter;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;
using Microsoft.Windows.ApplicationModel.Resources;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Reader;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.WebService;
using ZLinq;
using DependencyObject = Microsoft.UI.Xaml.DependencyObject;
using Path = System.IO.Path;

namespace WinUIMusicPlayer.Utils
{
    public partial class ToolUtils
    {
        private static ILogger<ToolUtils> _logger = App.GetLogger<ToolUtils>();

        public static readonly Dictionary<string, float> FrequencyMap = new Dictionary<string, float>
        {
            ["32Hz"] = 32f,
            ["64Hz"] = 64f,
            ["125Hz"] = 125f,
            ["250Hz"] = 250f,
            ["500Hz"] = 500f,
            ["1kHz"] = 1000f,
            ["2kHz"] = 2000f,
            ["4kHz"] = 4000f,
            ["8kHz"] = 8000f,
            ["16kHz"] = 16000f
        };

        public static readonly Dictionary<string, int> FrequencyIndexMap = new Dictionary<string, int>
        {
            ["32Hz"] = 0,
            ["64Hz"] = 1,
            ["125Hz"] = 2,
            ["250Hz"] = 3,
            ["500Hz"] = 4,
            ["1kHz"] = 5,
            ["2kHz"] = 6,
            ["4kHz"] = 7,
            ["8kHz"] = 8,
            ["16kHz"] = 9
        };

        public static readonly Dictionary<float, string> FloatToString = new Dictionary<float, string>
        {
            [32f] = "32Hz",
            [64f] = "64Hz",
            [125f] = "125Hz",
            [250f] = "250Hz",
            [500f] = "500Hz",
            [1000f] = "1kHz",
            [2000f] = "2kHz",
            [4000f] = "4kHz",
            [8000f] = "8kHz",
            [16000f] = "16kHz"
        };

        private static readonly HashSet<string> FastReadExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            "mp3", "flac", "m4a", "wav","ogg","opus","oga"
        };
        private static readonly Regex InvalidFileNameCharsRegex = new(
            "[" + Regex.Escape(new string(Path.GetInvalidFileNameChars()) + new string(Path.GetInvalidPathChars())) + "]",
            RegexOptions.Compiled);
        private static readonly ResourceLoader _resourceLoader = new();
        public static string GetString(string key)
        {
            try
            {
                return _resourceLoader.GetString(key);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"GetString 获取资源字符串失败: {ex.Message}");
                return key;
            }
        }

        /// <summary>有损格式的码率档位（kbps）。</summary>
        public static readonly int[] ConvertBitrates = [320, 256, 192, 160, 128, 96];

        /// <summary>
        /// 「转换为」右键菜单的格式子项：无损格式直接转换；有损格式带二级码率子菜单。
        /// <paramref name="tagFactory"/> 决定叶子 Tag：默认 "格式" / "格式:码率"（由
        /// MusicBrowseViewModel 解析）；USB 发送等调用方传入自己的包装（如 UsbSendTarget）。
        /// 新增格式时在 AudioConverterService.FormatExtensionMap 与 FFmpegAudioConverter.SelectEncoder 同步支持。
        /// 注意 resw 的 key 不能带 ".Text" 后缀——那是 x:Uid 专用编目，运行时 ResourceLoader 取不到。
        /// </summary>
        public static ObservableCollection<MenuModel> BuildConvertMenuChildren(
            System.Windows.Input.ICommand command, Func<string, int, object>? tagFactory = null)
        {
            object DefaultTag(string format, int bitrate) => bitrate == 320 ? format : $"{format}:{bitrate}";
            var makeTag = tagFactory ?? DefaultTag;

            ObservableCollection<MenuModel> LossyChildren(string format)
            {
                ObservableCollection<MenuModel> children = [];
                foreach (int bitrate in ConvertBitrates)
                {
                    children.Add(new() { Title = $"{bitrate} kbps", Tag = makeTag(format, bitrate), Command = command });
                }
                return children;
            }

            return
            [
                new() { Title = GetString("FlyoutConvertWav"), Tag = makeTag("wav", 320), Command = command },
                new() { Title = GetString("FlyoutConvertFlac"), Tag = makeTag("flac", 320), Command = command },
                new() { Title = GetString("FlyoutConvertAlac"), Tag = makeTag("alac", 320), Command = command },
                new() { Title = GetString("FlyoutConvertMp3"), Tag = makeTag("mp3", 320), Children = LossyChildren("mp3") },
                new() { Title = GetString("FlyoutConvertAac"), Tag = makeTag("aac", 320), Children = LossyChildren("aac") },
                new() { Title = GetString("FlyoutConvertOgg"), Tag = makeTag("ogg", 320), Children = LossyChildren("ogg") },
                new() { Title = GetString("FlyoutConvertOpus"), Tag = makeTag("opus", 320), Children = LossyChildren("opus") },
            ];
        }

        /// <summary>
        /// 同步「发送到 USB 设备」菜单项到指定菜单集合：无设备时移除，有设备时确保存在
        /// 并整体替换子树。七处列表页 ViewModel 的 UpDateUsbDeviceMenuflyout 统一走这里。
        /// </summary>
        public static void UpdateUsbSendMenu(ObservableCollection<MenuModel> options, System.Windows.Input.ICommand command)
        {
            var usbFlyout = options.AsValueEnumerable().FirstOrDefault(m => (string)m.Tag == "SendToUsbDevice");
            var devices = App.Services.GetRequiredService<UsbDeviceService>().Devices;
            if (devices.Count == 0)
            {
                if (usbFlyout is not null) options.Remove(usbFlyout);
                return;
            }
            if (usbFlyout is null)
            {
                usbFlyout = new MenuModel { Title = GetString("SendToUsbDevice"), Tag = "SendToUsbDevice", Children = [] };
                options.Add(usbFlyout);
            }
            usbFlyout.Children = BuildUsbSendMenuChildren(devices, command);
        }

        /// <summary>
        /// 根据当前右键选中的曲目刷新需要读取音频内容的菜单项。
        /// WebDAV 离线时将读取内容的操作置灰，播放入口保留以触发重新探活；
        /// "打开文件位置"对远程曲目始终置灰（仅本地文件可在资源管理器定位）。
        /// </summary>
        public static void UpdateMusicMenuAvailability(
            ObservableCollection<MenuModel> options, IEnumerable<Music>? selected, Music? fallback = null)
        {
            bool hasSelection = false;
            bool hasOffline = false;
            bool hasRemote = false;
            bool protectedFile = false;
            if (selected is not null)
            {
                foreach (var music in selected)
                {
                    if (music is null) continue;
                    hasSelection = true;
                    hasRemote |= music.IsRemote;
                    protectedFile |= !music.CanEditFile;
                    hasOffline |= music.IsRemote && music.IsRemoteOffline;
                }
            }
            if (!hasSelection && fallback is not null)
            {
                hasSelection = true;
                hasRemote = fallback.IsRemote;
                protectedFile = !fallback.CanEditFile;
                hasOffline = fallback.IsRemote && fallback.IsRemoteOffline;
            }

            SetMenuEnabled(options, "Play", hasSelection);
            SetMenuEnabled(options, "ConvertAudio", hasSelection && !hasOffline);
            SetMenuEnabled(options, "ReGetLyrics", hasSelection && !hasOffline);
            // "打开文件位置"只对本地曲目可用；远程曲目置灰，与行按钮的 CanEditFile 门控一致。
            SetMenuEnabled(options, "DeleteMenuItem", hasSelection && !protectedFile);
            SetMenuEnabled(options, "OpenInExplorer", hasSelection && !hasRemote);
            SetMenuEnabled(options, "SendToUsbDevice", hasSelection && !hasOffline);
        }

        private static void SetMenuEnabled(ObservableCollection<MenuModel> options, string tag, bool enabled)
        {
            foreach (var option in options)
            {
                if (Equals(option.Tag, tag))
                {
                    option.IsEnabled = enabled;
                    return;
                }
            }
        }

        /// <summary>
        /// 「发送到 USB 设备」菜单子项：每个设备一层子菜单，首项为原格式直传，
        /// 其后直接跟转换格式（有损格式再带码率层）——一层到位，避免设备/格式双重嵌套。
        /// </summary>
        public static ObservableCollection<MenuModel> BuildUsbSendMenuChildren(
            IReadOnlyList<UsbStorageDevice> devices, System.Windows.Input.ICommand command)
        {
            ObservableCollection<MenuModel> children = [];
            foreach (var usb in devices)
            {
                var deviceItem = new MenuModel
                {
                    Title = usb.IsPortable
                        ? $"{usb.Name} , {GetString("FreeSpace")}：{usb.FreeSpaceInGB}GB"
                        : $"{usb.Name} , {GetString("Path")}：{usb.Path} , {GetString("FreeSpace")}：{usb.FreeSpaceInGB}GB",
                    Children =
                    [
                        new()
                        {
                            Title = GetString("SendOriginalFormat"),
                            Tag = new UsbSendTarget { Device = usb },
                            Command = command,
                        },
                    ],
                };
                foreach (var formatItem in BuildConvertMenuChildren(command, (format, bitrate) => new UsbSendTarget
                {
                    Device = usb,
                    Format = format,
                    BitrateKbps = bitrate,
                }))
                {
                    deviceItem.Children.Add(formatItem);
                }
                children.Add(deviceItem);
            }
            return children;
        }

        public enum PlayMode
        {
            SingleLoop,
            ListLoop,
            RandomLoop,
            RepeatOff
        }

        public static T FindParent<T>(DependencyObject child) where T : DependencyObject
        {
            DependencyObject parent = VisualTreeHelper.GetParent(child);
            if (parent is null)
                return null;
            T parentAsT = parent as T;
            return parentAsT ?? FindParent<T>(parent);
        }

        public static void RefreshIcon(ObservableCollection<Music> musicList, string type = "album")
        {
            App.MainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                HashSet<string>? usbAlbums = null;
                HashSet<string>? usbAuthors = null;
                if (type == "album")
                {
                    usbAlbums = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var usbMusic in App.Services.GetRequiredService<UsbDeviceService>().MusicOnDevice)
                    {
                        if (usbMusic.Album is { } a) usbAlbums.Add(a);
                    }
                }
                else if (type == "artist")
                {
                    usbAuthors = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var usbMusic in App.Services.GetRequiredService<UsbDeviceService>().MusicOnDevice)
                    {
                        if (usbMusic.Author is { } a) usbAuthors.Add(a);
                    }
                }

                foreach (var item in musicList)
                {
                    if (type == "album")
                    {
                        item.IsExistOnDevice = (usbAlbums?.Contains(item.Album) ?? false) ? 1 : 0;
                    }
                    else if (type == "artist")
                    {
                        item.IsExistOnDevice = (usbAuthors?.Contains(item.Author) ?? false) ? 1 : 0;
                    }
                    else if (type == "folder")
                    {
                        var allSongList = App.Services.GetRequiredService<AppViewModel>().SongsSource.AsValueEnumerable().Where(m => m.LastLevelFolderPath == item.LastLevelFolderPath);
                        item.IsExistOnDevice = 0;
                        foreach (var songs in allSongList)
                        {
                            if (App.Services.GetRequiredService<UsbDeviceService>().MusicOnDevice.AsValueEnumerable().Any(usbMusic => usbMusic.Title == item.Title))
                            {
                                item.IsExistOnDevice = 1;
                                break;
                            }
                        }
                    }
                }
            });
        }

        public static void SaveMetaData(Music music, string filePath, byte[]? pic, string? lyricsText = null, bool preserveLyrics = false)
        {
            Settings.FileBufferSize = 1024 * 256;
            Track theTrack = new(filePath)
            {
                Title = music.Title,
                Album = music.Album,
                Artist = music.Author,
                TrackNumber = music.TrackNumber,
                DiscNumber = music.DiskNumber,
                Year = music.Year
            };
            if (music.AdditionalMetadataRead)
                AudioMetadataTags.Write(theTrack, AdditionalMusicMetadata.From(music));
            if (pic is not null)
            {
                theTrack.EmbeddedPictures.Clear();
                theTrack.EmbeddedPictures.Add(PictureInfo.fromBinaryData(pic));
            }
            if (!preserveLyrics)
            {
                var lyricsInfo = new LyricsInfo();
                lyricsInfo.Parse(lyricsText ?? "");
                theTrack.Lyrics = new List<LyricsInfo> { lyricsInfo };
            }
            if (!theTrack.Save())
                throw new IOException("Metadata save failed: " + filePath);
        }

        public static T FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
            => FindVisualChild<T>(parent, null);

        public static T? FindVisualChild<T>(DependencyObject parent, Func<T, bool>? match) where T : DependencyObject
        {
            if (parent is null) return null;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typedChild && (match is null || match(typedChild)))
                {
                    return typedChild;
                }
                else
                {
                    var foundChild = FindVisualChild<T>(child, match);
                    if (foundChild is not null)
                    {
                        return foundChild;
                    }
                }
            }
            return null;
        }


        public static async Task<BitmapImage?> ConvertByteArrayToBitmapImage(byte[] imageData, int maxSize = 0)
        {
            try
            {
                if (imageData is null || imageData.Length == 0)
                    return null;
                using var memStream = new MemoryStream(imageData, writable: false);
                using var stream = memStream.AsRandomAccessStream();
                var bitmapImage = maxSize == 0 ? new BitmapImage() : new BitmapImage { DecodePixelWidth = maxSize };
                await bitmapImage.SetSourceAsync(stream);
                return bitmapImage;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"ConvertByteArrayToBitmapImage 转换失败: {ex.Message}");
                return null;
            }
        }

        public static bool GetIsLightTheme()
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key != null)
            {
                var value = key.GetValue("AppsUseLightTheme");
                if (value is int { } v)
                {
                    return v > 0;
                }
            }

            return true; // 默认为浅色模式
        }

        public static async Task<byte[]> GetRawImage(
            Music music,
            bool isManual = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(music.CoverOverridePath) && File.Exists(music.CoverOverridePath))
                return await File.ReadAllBytesAsync(music.CoverOverridePath, cancellationToken);
            if (music.IsRemote)
                return await GetRemoteRawImageAsync(music, isManual, cancellationToken).ConfigureAwait(false);
            long expectedAudioTicks = music.CoverAudioWriteTicks;
            string expectedStamp = music.CoverSourceStamp ?? "";
            string expectedHash = music.ImageHash ?? "";
            string expectedOverride = music.CoverOverridePath ?? "";
            try
            {
                long audioTicks = File.GetLastWriteTimeUtc(music.Path).Ticks;
                string revision = LocalCoverSource.GetRevision(Path.GetDirectoryName(music.Path) ?? "", false, cancellationToken);
                if (revision == expectedStamp && expectedHash.Length > 0 && !string.IsNullOrEmpty(AppSettings.MusicCoverCache))
                {
                    string cached = GetRawCachePath(expectedHash);
                    if (File.Exists(cached) && LocalCoverSource.IsCacheCurrent(music, cached))
                        return await File.ReadAllBytesAsync(cached, cancellationToken);
                }

                byte[] picture = await LocalCoverSource.ReadAsync(music, revision, ReadEmbeddedPicture, cancellationToken);
                if (picture.Length == 0) picture = await GetPicByteFromNet(music, isManual, cancellationToken) ?? [];
                cancellationToken.ThrowIfCancellationRequested();
                string hash = "";
                if (picture.Length > 0)
                {
                    Span<byte> buffer = stackalloc byte[8];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buffer, XxHash64.HashToUInt64(picture));
                    hash = Convert.ToHexString(buffer);
                    if (!string.IsNullOrEmpty(AppSettings.MusicCoverCache))
                    {
                        try { await PlaybackCoverCache.StoreAsync(GetRawCachePath(hash), picture, cancellationToken); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { _logger.LogWarning(ex, "Cannot cache the cover for {Path}", music.Path); }
                    }
                }
                if (File.GetLastWriteTimeUtc(music.Path).Ticks != audioTicks) return [];
                if (revision != expectedStamp || hash != expectedHash || audioTicks != expectedAudioTicks)
                {
                    bool accepted = music.Id <= 0 || await App.Services.GetRequiredService<MusicDatabaseService>()
                        .UpdateCoverSourceAsync(music, expectedStamp, expectedOverride, revision, hash, expectedAudioTicks, audioTicks);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!accepted) return [];
                    bool current = await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
                    {
                        if ((music.CoverOverridePath ?? "") != expectedOverride) return false;
                        string stamp = music.CoverSourceStamp ?? "";
                        if (stamp != expectedStamp && stamp != revision) return false;
                        music.CoverAudioWriteTicks = audioTicks;
                        music.ImageHash = hash;
                        music.CoverSourceStamp = revision;
                        return true;
                    });
                    if (!current) return [];
                }
                return picture;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to resolve cover for {Path}", music.Path);
                return await GetPicByteFromNet(music, isManual, cancellationToken) ?? [];
            }
        }

        private static byte[] ReadEmbeddedPicture(Music music)
        {
            try
            {
                if (FastReadExtensions.Contains(music.Extension)) return AudioCoverReader.ReadCover(music.Path);
                var pictures = new Track(music.Path).EmbeddedPictures;
                return pictures is { Count: > 0 } ? pictures[0].PictureData : [];
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Cannot read embedded cover for {Path}", music.Path);
                return [];
            }
        }

        internal static string GetRawCachePath(string imageHash)
            => Path.Combine(AppSettings.MusicCoverCache, "Cache", $"{imageHash}_raw.bin");

        internal static string FindRawCachePath(string imageHash)
        {
            // Version overrides live with the library and must remain available after a cache clear.
            int separator = imageHash.IndexOf('-');
            if (separator > 0 && imageHash.Length - separator - 1 == 64 &&
                int.TryParse(imageHash.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0 &&
                imageHash.AsSpan(separator + 1).IndexOfAnyExcept("0123456789ABCDEF") < 0)
            {
                var database = App.Services.GetRequiredService<MusicDatabaseService>().GetDbConnection();
                string original = Path.Combine(Path.GetDirectoryName(database.DatabasePath)!, "VersionCovers", imageHash + ".bin");
                if (File.Exists(original)) return original;
            }
            return Services.WebDav.WebDavCachePaths.FindCover(AppSettings.MusicCoverCache, imageHash);
        }

        private static readonly string[] AudioInfoProps =
        [
            "System.Audio.SampleRate",
            "System.Audio.ChannelCount",
            "System.Audio.SampleSize",
            "System.Audio.EncodingBitrate",
            "System.Media.Duration",
        ];

        /// <summary>
        /// ATL 主路径失败时的兜底探测（原实现依赖 BASS，主程序移除 BASS 后改用
        /// Windows 属性系统获取音频属性；标签字段仍尽量取自 ATL）。
        /// </summary>
        /// <summary>
        /// 文件被占用（外部程序写入中、标签重写并发等）时的指数退避重试。
        /// 大文件的容器级标签重写可达数秒，窗口需覆盖；总时长约 12 秒。
        /// </summary>
        private static T RetryOnFileBusy<T>(Func<T> factory, string path, int maxRetries = 6)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return factory();
                }
                catch (IOException) when (attempt < maxRetries)
                {
                    _logger.LogWarning($"文件被占用，重试 {attempt + 1}/{maxRetries}: {path}");
                    Thread.Sleep(Math.Min(200 << attempt, 3200));
                }
            }
        }

        public static Task<AudioFileInfo> GetAudioInfo(StorageFile file)
            => GetAudioInfoCoreAsync(file, null, readAtl: true);

        private static async Task<AudioFileInfo> GetAudioInfoCoreAsync(StorageFile file, Track? track, bool readAtl)
        {
            if (readAtl)
            {
                try { track = new Track(file.Path); }
                catch (Exception ex) { _logger.LogWarning(ex, "ATL 读取失败: {Path}", file.Path); }
            }
            var info = new AudioFileInfo
            {
                AdditionalMetadata = track is null ? null : AudioMetadataTags.Read(track),
                TitleFromFileName = string.IsNullOrWhiteSpace(track?.Title),
                Title = string.IsNullOrWhiteSpace(track?.Title) ? Path.GetFileNameWithoutExtension(file.Path) : track.Title,
                Artist = string.IsNullOrWhiteSpace(track?.Artist) ? "未知艺术家" : track.Artist,
                Album = string.IsNullOrWhiteSpace(track?.Album) ? "未知专辑" : track.Album,
                Year = track?.Year ?? 0,
                TrackNumber = track?.TrackNumber ?? 0,
                DiskNumber = track?.DiscNumber ?? 0,
                SampleRate = (int)(track?.SampleRate ?? 0),
                ChannelCount = track?.ChannelsArrangement?.NbChannels ?? 0,
                BitDepth = IsDsdExtension(file.Path) ? 1 : Math.Max(0, track?.BitDepth ?? 0),
                BitRate = Math.Max(0, track?.Bitrate ?? 0),
                Duration = track is not null && double.IsFinite(track.DurationMs) && track.DurationMs > 0
                    && track.DurationMs < TimeSpan.MaxValue.TotalMilliseconds
                    ? TimeSpan.FromMilliseconds(track.DurationMs) : TimeSpan.Zero,
                Lyrics = track?.Lyrics?.Count > 0 ? ParseLyrics(track.Lyrics[0].SynchronizedLyrics) : string.Empty
            };
            try
            {
                var props = await file.Properties.RetrievePropertiesAsync(AudioInfoProps);
                if (info.SampleRate <= 0) info.SampleRate = GetPropertyValue(props, "System.Audio.SampleRate", 0);
                if (info.ChannelCount <= 0) info.ChannelCount = GetPropertyValue(props, "System.Audio.ChannelCount", 0);
                if (info.BitDepth <= 0) info.BitDepth = GetPropertyValue(props, "System.Audio.SampleSize", 0);
                if (info.BitRate <= 0) info.BitRate = GetPropertyValue(props, "System.Audio.EncodingBitrate", 0) / 1000;
                if (info.Duration <= TimeSpan.Zero)
                {
                    ulong ticks = GetPropertyValue(props, "System.Media.Duration", 0UL);
                    if (ticks > 0 && ticks <= long.MaxValue) info.Duration = TimeSpan.FromTicks((long)ticks);
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Windows 音频属性读取失败: {Path}", file.Path); }

            // Independent fallback: Windows property-handler failure must not bypass FFmpeg.
            if (info.Duration <= TimeSpan.Zero || info.SampleRate <= 0 || info.ChannelCount <= 0 || info.BitRate <= 0 || info.BitDepth <= 0)
            {
                if (AudioConverters.FFmpegMetadataProbe.TryProbe(file.Path, out var probe))
                {
                    if (info.Duration <= TimeSpan.Zero && probe.DurationMs > 0)
                        info.Duration = TimeSpan.FromMilliseconds(probe.DurationMs);
                    if (info.SampleRate <= 0) info.SampleRate = probe.SampleRate;
                    if (info.ChannelCount <= 0) info.ChannelCount = probe.Channels;
                    if (info.BitRate <= 0) info.BitRate = probe.BitRateKbps;
                    if (info.BitDepth <= 0) info.BitDepth = probe.BitDepth;
                }
            }
            return info;
        }

        private static bool IsDsdExtension(string path)
        {
            var ext = Path.GetExtension(path.AsSpan());
            return ext.Equals(".dsf", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".dff", StringComparison.OrdinalIgnoreCase);
        }

        private static T GetPropertyValue<T>(IDictionary<string, object> props, string key, T fallback) where T : struct
        {
            if (props.TryGetValue(key, out var value) && value is not null)
            {
                try { return (T)Convert.ChangeType(value, typeof(T)); }
                catch { return fallback; }
            }
            return fallback;
        }

        private static string ParseLyrics(IList<LyricsInfo.LyricsPhrase> SynchronizedLyrics)
        {
            var sb = new StringBuilder();
            foreach (LyricsInfo.LyricsPhrase phrase in SynchronizedLyrics)
            {
                sb.Append('[').Append(EncodeTimecode_ms(phrase.TimestampStart)).Append("] ").Append(phrase.Text).Append('\n');
            }
            return sb.ToString();
        }

        private static string EncodeTimecode_ms(int timestampMs)
        {
            // 确保时间戳不为负数（处理可能的异常值）
            int ms = Math.Max(timestampMs, 0);

            // 拆分时间单位
            int totalSeconds = ms / 1000;
            int milliseconds = ms % 1000;

            int minutes = totalSeconds / 60;
            int seconds = totalSeconds % 60;

            // 格式化输出（分:秒.毫秒，补零对齐）
            return $"{minutes:D2}:{seconds:D2}.{milliseconds:D3}";
        }

        public static bool IsMusicFile(string fileType)
        {
            return MusicFileTypes.Contains(fileType);
        }

        // 将字典转换为JSON字符串的方法
        public static string ConvertToJson(Dictionary<string, double> dict)
        {
            if (dict is null)
            {
                throw new ArgumentNullException(nameof(dict), "字典不能为空");
            }

            try
            {
                var typeInfo = AppJsonSerializerContextHelper.Default.DictionaryStringDouble;
                // 使用System.Text.Json进行序列化
                return JsonSerializer.Serialize(dict, typeInfo);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"ConvertToJson 序列化失败: {ex.Message}");
                throw;
            }
        }

        // 将JSON字符串转回字典的方法
        public static Dictionary<string, double> ConvertToDictionary(string? jsonString)
        {
            if (string.IsNullOrEmpty(jsonString))
            {
                return new Dictionary<string, double>
               {
                   {"32Hz", 0},
                   {"64Hz", 0},
                   {"125Hz", 0},
                   {"250Hz", 0},
                   {"500Hz", 0},
                   {"1kHz", 0},
                   {"2kHz", 0},
                   {"4kHz", 0},
                   {"8kHz", 0},
                   {"16kHz", 0}
               };
            }

            try
            {
                // 使用System.Text.Json进行反序列化  
                var typeInfo = AppJsonSerializerContextHelper.Default.DictionaryStringDouble;

                // 2. 使用重载的 Deserialize 方法，传入 TypeInfo
                return (Dictionary<string, double>)
                    JsonSerializer.Deserialize(jsonString, typeInfo);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"ConvertToDictionary 反序列化失败: {ex.Message}");
                return new Dictionary<string, double>
               {
                   {"32Hz", 0},
                   {"64Hz", 0},
                   {"125Hz", 0},
                   {"250Hz", 0},
                   {"500Hz", 0},
                   {"1kHz", 0},
                   {"2kHz", 0},
                   {"4kHz", 0},
                   {"8kHz", 0},
                   {"16kHz", 0}
               };
            }
        }

        public static string GetPlayModeText(PlayMode playMode)
        {
            switch (playMode)
            {
                case PlayMode.SingleLoop:
                    return GetString("IconSingleTuneCirculation");
                case PlayMode.ListLoop:
                    return GetString("IconListLoop");
                case PlayMode.RandomLoop:
                    return GetString("IconRandomLoop");
                case PlayMode.RepeatOff:
                    return GetString("IconSinglePlayback");
                default:
                    return GetString("IconListLoop");
            }
        }

        public static async Task<bool> DeleteFileFromDiskAsync(Music music)
        {
            if (music is null || !music.CanEditFile) return false;
            using var lease = await LibraryOperationGate.EnterAsync(reportBusy: false);
            var db = App.Services.GetRequiredService<MusicDatabaseService>().GetDbConnection();
            if (await db.ExecuteScalarAsync<int>("SELECT EXISTS(SELECT 1 FROM Music WHERE Path=? COLLATE NOCASE AND (IsCueContainer=1 OR (CueTrackNo>0 AND IsMissing=0 AND IsDetached=0)))", music.Path) != 0) return false;
            return DeleteFileFromDisk(music.Path);
        }

        private static bool DeleteFileFromDisk(string path)
        {
            try
            {
                if (System.IO.File.Exists(path))
                {
                    // 删除文件到回收站
                    FileSystem.DeleteFile(
                        path,
                        UIOption.OnlyErrorDialogs,
                        RecycleOption.SendToRecycleBin
                    );
                    return true;
                }
                else
                {
                    return true;
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"DeleteFileFromDisk 删除文件失败: {ex.Message}");
                return false;
            }
        }

        public static string GetFirstLetterAdvanced(string text)
        {
            if (string.IsNullOrEmpty(text))
                return CharStringCache.GetHashTag();

            string trimmedText = text.Trim();
            if (trimmedText.Length == 0)
                return CharStringCache.GetHashTag();

            char firstChar = trimmedText[0];

            if (firstChar >= 'A' && firstChar <= 'Z')
                return CharStringCache.GetLetter(firstChar);

            if (firstChar >= 'a' && firstChar <= 'z')
            {
                char upperChar = char.ToUpper(firstChar);
                return CharStringCache.GetLetter(upperChar);
            }
            if (char.IsDigit(firstChar))
                return CharStringCache.GetHashTag();
            if (ChineseChar.IsValidChar(firstChar))
            {
                try
                {
                    ChineseChar chineseChar = new ChineseChar(firstChar);
                    var pinyinCollection = chineseChar.Pinyins;

                    if (pinyinCollection is not null && pinyinCollection.Count > 0)
                    {
                        string firstPinyin = pinyinCollection[0];
                        if (!string.IsNullOrEmpty(firstPinyin))
                        {
                            char firstLetter = '\0';
                            foreach (char c in firstPinyin.AsValueEnumerable().Where(char.IsLetter))
                            {
                                firstLetter = c;
                                break;
                            }

                            if (firstLetter != '\0')
                            {
                                char upperChar = char.ToUpper(firstLetter);
                                return CharStringCache.GetLetter(upperChar);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"GetFirstLetterAdvanced 拼音转换失败: {ex.Message}");
                    return CharStringCache.GetZhongChar();
                }
            }
            return CharStringCache.GetHashTag();
        }

        [GeneratedRegex(@"\[(\d{2}):(\d{2})\.(\d{2,3})\]")]
        private static partial Regex TimeCodeRegex();

        private static readonly SpanAction<char, string> _convertLyricsWriter = ConvertLyricsCore;

        public static string ConvertLyrics(string lyrics)
        {
            var regex = TimeCodeRegex();
            var source = lyrics.AsSpan();

            int ms3Count = 0;
            foreach (var match in regex.EnumerateMatches(source))
                if (match.Length == 11) ms3Count++;

            int finalLength = source.Length - ms3Count;
            if (finalLength == source.Length)
                return lyrics;

            return string.Create(finalLength, lyrics, _convertLyricsWriter);
        }

        private static void ConvertLyricsCore(Span<char> dest, string lyrics)
        {
            var r = TimeCodeRegex();
            var src = lyrics.AsSpan();
            int srcPos = 0, destPos = 0;

            foreach (var match in r.EnumerateMatches(src))
            {
                int literalLen = match.Index - srcPos;
                if (literalLen > 0)
                {
                    src.Slice(srcPos, literalLen).CopyTo(dest.Slice(destPos));
                    destPos += literalLen;
                }

                if (match.Length == 11)
                {
                    src.Slice(match.Index, 9).CopyTo(dest.Slice(destPos));
                    destPos += 9;
                    dest[destPos++] = src[match.Index + 10];
                }
                else
                {
                    src.Slice(match.Index, 10).CopyTo(dest.Slice(destPos));
                    destPos += 10;
                }

                srcPos = match.Index + match.Length;
            }

            if (srcPos < src.Length)
                src.Slice(srcPos).CopyTo(dest.Slice(destPos));
        }

        public static string SanitizeFileName(string name, char[] invalidChars)
        {
            foreach (char c in invalidChars)
            {
                name = name.Replace(c, '_');
            }
            return name;
        }

        /// <summary>在资源管理器中定位文件；文件缺失或启动失败返回 false。</summary>
        public static bool OpenFileInExplorer(string filePath)
        {
            if (!System.IO.File.Exists(filePath))
            {
                _logger.LogWarning($"OpenFileInExplorer 文件不存在: {filePath}");
                return false;
            }
            try
            {
                Process.Start("explorer.exe", $"/select,\"{filePath}\"");
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"OpenFileInExplorer 打开资源管理器失败: {ex.Message}");
                return false;
            }
        }

        private static async Task<byte[]?> GetPicByteFromNet(
            Music music,
            bool isManual = false,
            CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] picture = null;
                if (AppSettings.IsAutoCoverEnabled && !isManual)
                {
                    if (!Directory.Exists(AppSettings.MusicCoverCache))
                    {
                        Directory.CreateDirectory(AppSettings.MusicCoverCache);
                    }
                    string fileName = $"{music.Title}_{music.Album}_{music.Author}";
                    fileName = InvalidFileNameCharsRegex.Replace(fileName, "_");
                    string filePath = System.IO.Path.Combine(AppSettings.MusicCoverCache, fileName + ".bin");
                    if (System.IO.File.Exists(filePath))
                    {
                        picture = await System.IO.File.ReadAllBytesAsync(filePath, cancellationToken);
                    }
                    else
                    {
                        picture ??= await App.Services.GetRequiredService<LrcService>()
                            .GetMixedCoverImageAsync(music, cancellationToken);
                        if (picture is not null)
                        {
                            await System.IO.File.WriteAllBytesAsync(filePath, picture, cancellationToken);
                        }
                    }
                }
                return picture;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"GetPicByteFromNet 网络获取图片失败: {ex.Message}");
                return null;
            }
        }



        public static DateTime GetSafeFileCreateTime(string filePath)
        {
            try
            {
                return System.IO.File.GetCreationTime(filePath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"GetSafeFileCreateTime 获取创建时间失败: {ex.Message}");
                return DateTime.Now;
            }
        }

        public static DateTime GetSafeFileUpdateTime(string filePath)
        {
            try
            {
                return System.IO.File.GetLastWriteTime(filePath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"GetSafeFileUpdateTime 获取修改时间失败: {ex.Message}");
                return DateTime.Now;
            }
        }

        public static async Task<(Music? Music, string? Lyrics)> GetMusicInfo(StorageFile file)
        {
            string lastLevelDirectory = Path.GetDirectoryName(file.Path);
            string lastLevelFolderPath = Path.GetFileName(Path.TrimEndingDirectorySeparator(lastLevelDirectory));
            bool isWave = WaveSourceFormat.IsWave(file.FileType);
            WaveSourceFormat? wave = isWave
                ? await Task.Run(() => WaveSourceFormat.ReadFile(file.Path)).ConfigureAwait(false) : null;
            Track? track = null;
            try
            {
                track = RetryOnFileBusy(() => new Track(file.Path), file.Path);
                string title = "未知标题";
                string artist = "未知艺术家";
                string album = "未知专辑";
                string lyrics = string.Empty;
                TimeSpan duration = TimeSpan.Zero;
                int trackNumber = track.TrackNumber ?? 0;
                int diskNumber = track.DiscNumber ?? 0;
                title = !string.IsNullOrWhiteSpace(track.Title) ?
                   track.Title : Path.GetFileNameWithoutExtension(file.Name);
                if (!string.IsNullOrWhiteSpace(track.Artist)) artist = track.Artist;
                if (!string.IsNullOrWhiteSpace(track.Album)) album = track.Album;
                int sampleRate = (int)track.SampleRate;
                int bitDepth = isWave ? wave?.BitDepth ?? 0
                    : IsDsdExtension(file.Path) ? 1 : track.BitDepth <= 0 ? await GetBitDepth(file) : track.BitDepth;
                int bitRate = track.Bitrate == 0 ? await GetBitRate(file) : track.Bitrate;
                int year = track.Year ?? 0;
                duration = TimeSpan.FromMilliseconds(track.DurationMs);
                int channelCount = track.ChannelsArrangement.NbChannels;
                LyricsInfo? lyricsInfo = track.Lyrics.AsValueEnumerable().FirstOrDefault();
                if (lyricsInfo is not null)
                {
                    var synced = lyricsInfo.SynchronizedLyrics;
                    var sb = new StringBuilder(synced.Count * 64);
                    foreach (LyricsInfo.LyricsPhrase phrase in synced)
                    {
                        sb.Append('[').Append(EncodeTimecode_ms(phrase.TimestampStart)).Append("] ").Append(phrase.Text).Append('\n');
                    }
                    lyrics = synced.Count > 0 ? sb.ToString() : lyricsInfo.UnsynchronizedLyrics;
                }
                if (GarbledTextFixer.IsGbkToIso88591Garbled(title))
                {
                    title = GarbledTextFixer.FixGbkToIso88591(title);
                }
                if (GarbledTextFixer.IsGbkToIso88591Garbled(artist))
                {
                    artist = GarbledTextFixer.FixGbkToIso88591(artist);
                }
                if (GarbledTextFixer.IsGbkToIso88591Garbled(album))
                {
                    album = GarbledTextFixer.FixGbkToIso88591(album);
                }
                var music = new Music
                {
                    Path = file.Path,
                    TitleFromFileName = string.IsNullOrWhiteSpace(track.Title),
                    Title = title,
                    Author = artist,
                    Album = album,
                    Duration = duration,
                    FolderPath = lastLevelDirectory,
                    Order = 0,
                    LastLevelFolderPath = lastLevelFolderPath,
                    Extension = file.FileType.TrimStart('.').ToUpper(),
                    BitDepth = bitDepth,
                    BitRate = bitRate,
                    SampleRate = sampleRate,
                    Channel = channelCount,
                    TrackNumber = trackNumber,
                    DiskNumber = diskNumber,
                    Year = year,
                    CreateTime = ToolUtils.GetSafeFileCreateTime(file.Path),
                    UpdateTime = ToolUtils.GetSafeFileUpdateTime(file.Path)
                };
                AudioMetadataTags.Read(track).ApplyTo(music);
                if (isWave) ApplyWaveFormat(music, wave);
                else
                {
                    music.CodecId = track.AudioFormat.ShortName ?? "";
                    music.EncodingKind = track.CodecFamily switch
                    {
                        ATL.AudioData.AudioDataIOFactory.CF_LOSSLESS => 1,
                        ATL.AudioData.AudioDataIOFactory.CF_LOSSY => 2,
                        _ => 0
                    };
                }
                return (music, lyrics);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"GetMusicInfo 读取音乐信息失败: {ex.Message}");
                AudioFileInfo wavFileInfo = await GetAudioInfoCoreAsync(file, track, readAtl: false);
                try
                {
                    var music = new Music
                    {
                        Path = file.Path,
                        TitleFromFileName = wavFileInfo.TitleFromFileName,
                        Title = wavFileInfo.Title,
                        Author = wavFileInfo.Artist,
                        Duration = wavFileInfo.Duration,
                        Album = wavFileInfo.Album,
                        FolderPath = lastLevelDirectory,
                        Order = 0,
                        LastLevelFolderPath = lastLevelFolderPath,
                        Extension = file.FileType.TrimStart('.').ToUpper(),
                        BitDepth = wavFileInfo.BitDepth,
                        BitRate = wavFileInfo.BitRate,
                        SampleRate = wavFileInfo.SampleRate,
                        Year = wavFileInfo.Year,
                        Channel = wavFileInfo.ChannelCount,
                        TrackNumber = wavFileInfo.TrackNumber,
                        DiskNumber = wavFileInfo.DiskNumber,
                        CreateTime = ToolUtils.GetSafeFileCreateTime(file.Path),
                        UpdateTime = ToolUtils.GetSafeFileUpdateTime(file.Path)
                    };
                    wavFileInfo.AdditionalMetadata?.ApplyTo(music);
                    if (isWave) ApplyWaveFormat(music, wave);
                    return (music, wavFileInfo.Lyrics);
                }
                catch (Exception innerEx)
                {
                    _logger.LogError(innerEx, $"GetMusicInfo 创建基本音乐条目失败: {file.Path}, {innerEx.Message}");
                }

            }
            return (null, null);
        }

        internal static void ApplyWaveFormat(Music music, WaveSourceFormat? wave)
        {
            // ATL and the shell can both report the encoded container size for WAV.
            music.BitDepth = wave?.BitDepth ?? 0;
            music.EncodingKind = wave?.EncodingKind ?? 0;
            music.CodecId = wave?.CodecId ?? "";
            if (wave is { } format)
            {
                music.SampleRate = format.SampleRate;
                music.Channel = format.Channels;
            }
        }

        private static readonly string[] SampleSizeProps = ["System.Audio.SampleSize"];
        private static readonly string[] EncodingBitrateProps = ["System.Audio.EncodingBitrate"];

        private static async Task<int> GetBitDepth(StorageFile file)
        {
            var bitDepth = 0;
            try
            {
                var audioProps = await file.Properties.RetrievePropertiesAsync(SampleSizeProps);
                // 处理位深度
                if (audioProps.ContainsKey("System.Audio.SampleSize") && audioProps["System.Audio.SampleSize"] is not null)
                {
                    var sampleSize = Convert.ToInt32(audioProps["System.Audio.SampleSize"]);
                    bitDepth = sampleSize;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"GetBitDepth 获取音频位深度失败: {ex.Message}");
            }
            return bitDepth;
        }

        private static async Task<int> GetBitRate(StorageFile file)
        {
            var bitRate = 0;
            try
            {
                var audioProps = await file.Properties.RetrievePropertiesAsync(EncodingBitrateProps);
                if (audioProps.ContainsKey("System.Audio.EncodingBitrate") && audioProps["System.Audio.EncodingBitrate"] is not null)
                {
                    int rawBitrate = Convert.ToInt32(audioProps["System.Audio.EncodingBitrate"]);
                    bitRate = rawBitrate > 0 ? rawBitrate / 1000 : 0;
                }
            }
            catch (Exception ex)
            {
                bitRate = 0;
                _logger.LogError(ex, $"GetBitRate 获取音频比特率失败: {ex.Message}");
            }
            return bitRate;
        }

        public async static Task<List<PlayList>> OpenM3u8File()
        {
            var playLists = new List<PlayList>();
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.MainWindow.AppWindow.Id);
            // 添加m3u8文件筛选器
            picker.FileTypeFilter.Add(".m3u8");
            // 显示文件选择器并获取结果
            var filesPickerResult = await picker.PickMultipleFilesAsync();
            foreach (var filePickerResult in filesPickerResult)
            {
                var file = await StorageFile.GetFileFromPathAsync(filePickerResult.Path);
                if (file is not null)
                {
                    try
                    {
                        PlayList playList = await App.Services.GetRequiredService<MusicDatabaseService>().GetLocalPlayListByName(Path.GetFileNameWithoutExtension(file.Name));
                        int playListId = 0;
                        if (playList is not null)
                        {
                            playListId = playList.Id;
                        }
                        else
                        {
                            playList = new() { Name = Path.GetFileNameWithoutExtension(file.Name) };
                            playListId = await App.Services.GetRequiredService<MusicDatabaseService>().InsertPlayList(playList);
                        }

                        string fileContent = await FileIO.ReadTextAsync(file);
                        if (!string.IsNullOrEmpty(fileContent))
                        {
                            await ParseM3u8Content(fileContent, playListId);
                        }
                        int songCount = 0;
                        for (int k = 0; k < AppData.AllPlayListMusics.Count; k++)
                        {
                            if (AppData.AllPlayListMusics[k].PlayListId == playListId)
                                songCount++;
                        }
                        playList.SongCount = songCount;
                        playLists.Add(playList);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"OpenM3u8File 处理播放列表文件失败: {ex.Message}");
                    }
                }
            }
            return playLists;
        }

        public async static Task ParseM3u8Content(string fileContent, int playListId)
        {
            if (string.IsNullOrEmpty(fileContent))
                return;
            var database = App.Services.GetRequiredService<MusicDatabaseService>();
            var tracks = MusicPlaylistFile.Resolve(fileContent, App.Services.GetRequiredService<AppViewModel>().SongsSource);
            tracks.Reverse(); // New playlist entries are displayed in descending insertion order.
            await database.AddMusicListToPlayList(tracks, playListId, pinCueTracks: true);
        }

        public static string GenerateM3U8Content(IEnumerable<PlayListMusicItem> musics, string playlistName)
        {
            var sb = new StringBuilder();
            sb.AppendLine("#EXTM3U");
            sb.AppendLine($"# Playlist: {playlistName}");
            sb.AppendLine($"# Created: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            foreach (var music in musics)
            {
                MusicPlaylistFile.WriteEntry(sb, music.Music);
            }
            return sb.ToString();
        }

        public static string GetCleanFontName(string fontSource)
        {
            if (string.IsNullOrEmpty(fontSource)) return fontSource;
            var index = fontSource.IndexOf(',');
            return index > 0 ? fontSource.Substring(0, index).Trim() : fontSource.Trim();
        }
        private static string? _cachedCultureName;
        private static string[]? _cachedLocaleCandidates;

        public static FontInfo ResolveFont(IList<FontInfo> fonts, string? savedName)
        {
            string name = GetCleanFontName(savedName ?? string.Empty);
            FontInfo? fallback = null;
            foreach (var font in fonts)
            {
                if (string.Equals(font.Name, name, StringComparison.OrdinalIgnoreCase)) return font;
                if (string.Equals(font.Name, "Segoe UI", StringComparison.OrdinalIgnoreCase)) fallback = font;
            }
            if (fallback is not null) return fallback;
            // 枚举失败或已保存字体被卸载时仍提供可选默认项，避免空选择使整份设置保存失败。
            fallback = FontInfo.CreateDefault();
            fonts.Add(fallback);
            return fallback;
        }

        public static List<FontInfo> GetSystemFontsInternal()
        {
            try
            {
                var ui = CultureInfo.CurrentUICulture;
                var cultureKey = ui.Name.ToLowerInvariant();
                if (_cachedLocaleCandidates is null || _cachedCultureName != cultureKey)
                {
                    _cachedCultureName = cultureKey;
                    _cachedLocaleCandidates = BuildLocaleCandidates(ui);
                }
                var names = CanvasTextFormat.GetSystemFontFamilies();
                var displayNames = CanvasTextFormat.GetSystemFontFamilies(_cachedLocaleCandidates);
                var list = new List<FontInfo>();
                for (var i = 0; i < names.Length; i++)
                {
                    try
                    {
                        list.Add(
                            new FontInfo
                            {
                                Name = names[i],
                                DisplayName = displayNames[i],
                                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(names[i]),
                            }
                        );
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"GetSystemFontsInternal 处理字体失败: {ex.Message}");
                    }
                }
                return [.. list.AsValueEnumerable().OrderBy(f => f.DisplayName, StringComparer.CurrentCultureIgnoreCase)];
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"GetSystemFontsInternal 获取系统字体失败: {ex.Message}");
                return new List<FontInfo>();
            }
        }

        // DWrite 字体名表按 BCP-47 精确匹配：CurrentUICulture 可能是 zh-Hans-CN 这类带脚本
        // 子标签的形式（App 启动时来自 ApplicationLanguages.Languages），也可能是 ja、es 这类
        // 中性形式（App.xaml.cs 的语言覆盖用的是 2 字母标签），匹配不到字体名表里的 zh-CN、
        // ja-JP 条目会整体回退英文，因此按序传原始名、去脚本紧凑名、地区限定名和父级名回退。
        private static string[] BuildLocaleCandidates(CultureInfo ui)
        {
            HashSet<string> candidates = [ui.Name.ToLowerInvariant()];
            string[] parts = ui.Name.Split('-');
            if (parts.Length >= 3 && parts[1].Length == 4)
                candidates.Add(string.Join('-', parts[0], parts[^1]).ToLowerInvariant());
            try
            {
                candidates.Add(CultureInfo.CreateSpecificCulture(ui.Name).Name.ToLowerInvariant());
            }
            catch (CultureNotFoundException)
            {
                // 映射不到地区限定形式时跳过，不影响已有候选
            }
            if (!string.IsNullOrEmpty(ui.Parent.Name) && ui.Parent.Name != ui.Name)
                candidates.Add(ui.Parent.Name.ToLowerInvariant());
            return [.. candidates];
        }

        public static async Task ExportPlayList(PlayList playList)
        {
            try
            {
                var fileSavePicker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(App.MainWindow.AppWindow.Id);
                fileSavePicker.FileTypeChoices.Add("M3U8 播放列表", new List<string>() { ".m3u8" });
                fileSavePicker.SuggestedFileName = playList.Name;
                var file = await fileSavePicker.PickSaveFileAsync();
                if (file is not null)
                {
                    IEnumerable<PlayListMusicItem> musics = App.Services.GetRequiredService<MusicDatabaseService>().GetMusicByPlayListIdFromMem(playList.Id);
                    var m3u8Content = ToolUtils.GenerateM3U8Content(System.Linq.Enumerable.Where(musics, static item => !item.IsUnavailable), playList.Name);
                    await System.IO.File.WriteAllTextAsync(file.Path, m3u8Content);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"ExportPlayList 导出播放列表失败: {ex.Message}");
            }
        }

        public static void CleanupStaleCacheFiles()
        {
            try
            {
                var cacheFolder = Path.Combine(AppSettings.MusicCoverCache, "Cache");
                if (!Directory.Exists(cacheFolder)) return;

                // 收集应保留的文件
                var keepFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // 当前尺寸的 .bmp 缩略图
                var thumbPattern = $"*_{CoverLoadQueue.CoverSize}.bmp";
                foreach (var f in Directory.EnumerateFiles(cacheFolder, thumbPattern))
                    keepFiles.Add(f);

                // _raw.bin 全尺寸缓存（与 coverSize 无关）
                foreach (var f in Directory.EnumerateFiles(cacheFolder, "*_raw.bin"))
                    keepFiles.Add(f);

                foreach (var f in Directory.EnumerateFiles(cacheFolder, "*" + PlaybackCoverImage.CacheSuffix))
                    keepFiles.Add(f);

                // 删除旧格式/旧尺寸缓存
                var cacheExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { ".bmp", ".raw", ".bgra8", ".png", ".jpg" };

                foreach (var file in Directory.EnumerateFiles(cacheFolder))
                {
                    if (keepFiles.Contains(file)) continue;
                    if (cacheExts.Contains(Path.GetExtension(file)))
                        try { System.IO.File.Delete(file); } catch (Exception ex) { _logger.LogError(ex, $"CleanupStaleCacheFiles: {ex.Message}"); }
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "CleanupStaleCacheFiles 失败"); }
        }

        public static string PlayModeToString(PlayMode playMode)
        {
            return playMode switch
            {
                PlayMode.SingleLoop => "SingleLoop",
                PlayMode.ListLoop => "ListLoop",
                PlayMode.RandomLoop => "RandomLoop",
                PlayMode.RepeatOff => "RepeatOff",
                _ => "ListLoop",
            };
        }

        public static int ComputeFastHash(byte[] b)
        {
            int len = b.Length;
            var hc = new HashCode();
            hc.Add(b[0]);
            hc.Add(b[len / 4]);
            hc.Add(b[len / 2]);
            hc.Add(b[len * 3 / 4]);
            hc.Add(b[len - 1]);
            hc.Add(len);
            return hc.ToHashCode();
        }
    }
}
