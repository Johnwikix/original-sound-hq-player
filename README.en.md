**English** | [**中文**](README.md)

<div align="center">
  <img src="Assets/Music.png" alt="Sincerus icon" width="120">

  <h1>Sincerus — Hi‑Fi Music Player</h1>

  <p><strong>OriginalSound HQ Player is now Sincerus.</strong></p>

  <h4>
    Hi-fi playback on Windows with WASAPI exclusive mode, ASIO, and DSD output<br>
    Play music from your PC, NAS, and self-hosted music servers in one library
  </h4>

  <div>
    <img src="https://img.shields.io/badge/Language-C%23-purple" alt="C#">
    <img src="https://img.shields.io/badge/Framework-WinUI%203-blue" alt="WinUI 3">
    <img src="https://img.shields.io/badge/License-AGPL--3.0-blue" alt="License">
    <a href="https://github.com/Johnwikix/original-sound-hq-player/stargazers"><img src="https://img.shields.io/github/stars/Johnwikix/original-sound-hq-player" alt="Star"></a>
    <a href="https://github.com/Johnwikix/original-sound-hq-player/releases/latest"><img src="https://img.shields.io/github/downloads/Johnwikix/original-sound-hq-player/total?label=Downloads" alt="Downloads"></a>
  </div>

  <br>

</div>

<br>

<div align="center">

[**🏠 Product Page/User Guide**](https://johnwikix.github.io/original-sound-player-page) | [**🎬 Promo Video**](https://www.bilibili.com/video/BV13ehE6DErQ) | [**🐞 Report Issue**](https://github.com/Johnwikix/original-sound-hq-player/issues)

</div>

<br>

## 📥 Download & Install

<div align="center">

| Microsoft Store (Recommended) |
| :---: |
| <a href="https://apps.microsoft.com/detail/9NFW1RPPT999?referrer=appbadge&mode=direct"><img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200"/></a><br>Get the best installation and update experience from the Microsoft Store |

</div>

## 🔒 Free Trial & Full Version

The Microsoft Store edition offers a free trial with all features enabled. See the Store listing for the trial length. A one-time purchase lets you continue using the app after the trial. GitHub Release and self-built versions continue to play local music for free and include the 10-band equalizer, loudness normalization, unified preamp, and channel and headphone effects. The following features require the full version.

- **Convolution correction**: curve editor, WAV impulse response (IR) import, per-output-device binding, and preset management
- **DSD bitstream output**: DoP and DSD Native
- **5.1 multichannel PCM output**
- **Atmos (E-AC-3/JOC) HDMI bitstream passthrough** (requires a compatible receiver)

While restricted, your existing settings are never modified or erased — complete the purchase from the DSP/general-settings banner or the About page and your original settings take effect again automatically. Builds obtained outside the Microsoft Store (including compiling from source) cannot verify a Store license and are treated as unlicensed in the same way; use the Microsoft Store version to access the full-version features.

## 🌟 Features

- 🎵 **Music Library Browsing**
  - Multi-dimensional browsing by song, artist, album, folder, or favorites
  - Manual local folder scanning with automatic rescan to keep your library in sync
  - Find tracks quickly and use the play and more actions on album and artist covers
  - Sort by default, title, artist, album, album artist, genre, release year, added time, or updated time
  - Search covers title, artist, album, custom tags, and original file names (with extension)

- 🏠 **Home & Personalized Recommendations**
  - A featured carousel plus For You, Recently Played, Soundalikes, Rediscover, and Explore Other Genres sections
  - Recommendations from local tags and audio features, optionally blended with Last.fm similarity; "another batch" reduces repeats
  - The carousel, side cards, and recommendations share one playback queue, so refreshing the batch never interrupts what is playing
  - Drag-and-drop import for an empty library; the home page can be set as the default start page

- ☁️ **WebDAV Music Sources**
  - Connect to WebDAV servers (NAS, Alist/OpenList, etc.) and manage them alongside your local library
  - Browse the remote directory tree to pick scan roots; incremental rescans with optional scan-on-startup
  - Automatic remote metadata (title/artist/album, etc.) and embedded cover art, plus matching `.lrc` lyrics by filename
  - HTTP Range streaming playback that resumes from the last position after a stream drop; live offline marking and availability probing per source — offline tracks are dimmed and online-only actions disabled
  - Optional audio cache: fully cached tracks play offline, with a size limit and one-tap cleanup
  - Identically named local and WebDAV albums merge into one card, with album details listing songs from all sources
  - HTTPS self-signed certificate confirmation by fingerprint; filter browsing by source (all/local/individual WebDAV source), with track counts shown on source cards

- 🌐 **Music Servers & Sync**
  - Connect Jellyfin, Navidrome, or FeiNiu Music, browse server tracks alongside your local collection, and filter the library by source
  - Sync favorites, manage playlists, and report plays per account. Import server playlists, pair existing local and remote playlists, or keep local copies of read-only lists
  - Mix local and remote tracks in one queue, with gapless playback and crossfades on compatible sources and output modes

- 💿 **CUE Albums**
  - Import local albums with CUE sheets as separate tracks in their original order, with per-track playback, seeking, tags, and lyrics. Read cover art from the same folder
  - Supports FLAC, WAV, PCM AIFF/AIFC, ALAC in M4A, seekable APE, and lossless PCM WavPack album images. Conversion, spectrograms, and USB exports use the same track ranges as playback

- 📂 **Favorites & Playlists**
  - Create and manage custom playlists
  - A dedicated "Favorite Audio List" for quick access

- 🎚️ **Song Version Management**
  - Duplicate files with matching title, album, and artist credits are grouped automatically as multiple versions of one song — audio files are never deleted or rewritten
  - The "Versions" page in song details can switch versions, set a preferred one, link existing versions, or split a version into a standalone song, and the last grouping action can be undone
  - Automatic playback prefers an available local file, then a fully cached or online copy, and picks the higher-quality source among equivalents
  - Versions whose files are missing are greyed out and can be removed, while the song's favorites, playlist entries, and shared lyrics stay intact

- 🎛️ **Full Playback Control**
  - Play, pause, skip, shuffle, sequential, single-loop
  - Normal, gapless, fixed crossfade, and smart transitions. Set the crossfade from 300 to 3,000 ms and use it when manually skipping to the next track
  - Reorder the current queue by dragging tracks. The Windows taskbar icon shows playback progress
  - 0.25×–5× playback speed with pitch preserved
  - Customizable global shortcuts

- 🔊 **Professional Audio Processing**
  - Supports 12+ audio formats including DSD, FLAC, WAV, MP3
  - Audio conversion: WAV, FLAC, ALAC, MP3, AAC, OGG, OPUS with selectable lossy bitrate
  - Built-in 10-band equalizer (per-band gain and Q) with multiple presets. Quick sound presets include Concert Hall reverb, clear vocals, and warm bass
  - Open EQ, correction curves, sound presets, upsampling, and speed controls from the playback bar
  - Convolution correction: draw a correction curve (2–32 draggable control points with named presets that can be updated or deleted in place) or import a headphone/room-correction WAV impulse response (IR); rendered into a minimum-phase FIR for real-time convolution, resampled to the output rate automatically; correction curves can be bound per output device and are applied automatically when devices are plugged, removed, or switched; edits take effect instantly with auto-save, and offline editing is supported when no audio output is active; live combined EQ/convolution response preview in the editor
  - Unified preamp: applied to EQ and convolution together — set manually or auto-compensated from the combined response peak (1 dB headroom, normalized to −1 dB) to prevent clipping from correction boosts
  - Loudness normalization: background EBU R128 analysis per track, smooth fixed gain applied once complete and cached — files untouched, dynamics uncompressed (target −24 to −12 LUFS, default −18)
  - Dynamic compressor: dynamic range compression and limiting with an adjustable peak-protection ceiling shared by loudness normalization and the compressor
  - Output resampling: choose a target sample rate
  - Channel & headphone effects: balance, L/R swap, mono mixdown, headphone crossfeed, stereo width
  - One-tap DSP master switch bypasses all effects; DoP / Native DSD bitstream playback bypasses them automatically with settings preserved
  - Full float64 high-precision audio pipeline with bit-transparent handling of 24-bit sources

- 🌈 **Shader Backgrounds & Word-by-word Lyrics**
  - 7 dynamic shader backgrounds (Fluid, PS3 XMB, Rotating Mesh, Liquid Flow, Gradient Flow, Wavy, Chromatic Resonance) rendered live with cover-based color extraction, plus light-wave and fog ambience effects; custom image backgrounds are also supported
  - HDR shader backgrounds, titles, and synced lyrics with adjustable reference white and peak levels. The view follows the current display's SDR or HDR mode and supports parallax and spectrum glow
  - Now-playing word-by-word lyrics: per-word highlighting, character float/scale animation, and eased per-line scrolling (FlowWave spring / per-line stagger easing options) with customizable font size, colors and opacity
  - Standalone desktop lyrics window: word/line modes, dual-line display (original + translation), glow and outline, fog/snow/rain effects, custom colors, lockable and click-through
  - Lyrics translation & romanization: bilingual original + translation display, TTML dual-language support, and a built-in local romanization engine
  - Taskbar lyrics and media controls show lyrics and a live spectrum, with playback, volume, and output selection. The lyrics area can be locked or resized

- 📝 **Music Info & Lyrics**
  - Track details show title, artist, album, duration, sample rate, bitrate, and file type. Quality badges appear in the library and playback bar. General settings show the active output device, mode, and format
  - Automatic album art and lyrics matching
  - Song/album property tag editing: album artist, genre, composer, lyricist, conductor, and catalog number — editable, searchable, and sortable; album properties save in batch (writing only changed fields)
  - Spectrogram view in song details: full-track spectrum with zoom, panning, hover readouts, and double-click seeking; the cursor follows playback

- 📊 **Playback Statistics & Listening Reports**
  - Choose a time range to view listening time, track counts, active days, hourly distribution, and your top tracks, artists, and albums
  - View monthly and yearly reports for current and past periods, then preview and export a 1080 × 1350 PNG summary

- 🔗 **Last.fm Scrobbling**
  - Enter your own API credentials and connect your account to report plays and now playing automatically; offline plays are cached and submitted when back online
  - Submit local play history with original timestamps (last 14 days by default)
  - One-way sync of local favorites to Last.fm loved tracks, with manual upload of existing favorites

- 📱 **USB Device Transfer (Walkman / Phone)**
  - Detects removable disks and drive-less Android phones (MTP internal storage and SD cards); pick one from the device drop-down in the library page
  - Right-click "Send to USB Device": send the original format, or transcode to WAV, FLAC, ALAC, MP3, AAC, OGG, or OPUS (with a bitrate choice for lossy formats)
  - Original, translation, and pronunciation lyrics are written alongside the audio; transcoding failures fall back to the original format
  - Device music is scanned incrementally with cached tags, and a send ledger avoids repeated transfers; target paths are checked before writing so conflicting files are never overwritten
  - Per-track send status is shown, and songs already on a device are marked in the library
  - Scan and import music from connected USB devices

- 🪟 **Modern UI Experience**
  - Clean and intuitive interface built with WinUI 3
  - Seven interface languages (Simplified Chinese, English, German, Spanish, Japanese, Russian, and Turkish). Follow the system language or choose one in General settings, then restart
  - 3 application styles: Mica, Acrylic, and more
  - 3 themes: System Default, Dark, Light
  - Changeable app font; lyrics and desktop lyrics follow it by default, each with an independent-font option
  - Integrated SMTC (System Media Transport Controls)
  - Original album art with timeline display

- 🗃️ **Data & Core Capabilities**
  - SQLite-powered music library and playlists
  - Single-instance enforcement — a second launch activates the running window; minimum window size guard

## 🎵 Audio Output Modes

Professional audio output options to match different quality needs:

- **WASAPI Exclusive Mode**
  - Push/event driven modes that bypass system mixing for lower latency and interference
  - Automatic format negotiation with buffer alignment retry
  - Same-format track switches hand over seamlessly with zero device interaction

- **WASAPI Shared / DirectSound Mode**
  - Source-format pass-through; sample rate and channel conversion handled by the audio engine
  - Follows default device switches, output format changes, and hot-unplug — output switches silently during playback

- **DSD Output**
  - DSD DoP (encapsulated into PCM frames in exclusive mode)
  - DSD Native (raw bitstream via ASIO)

- **ASIO Support**
  - Native ASIO output with automatic driver enumeration and buffer/rate negotiation
  - ASIO native DSD extension support (LSB1/MSB1/NER8)

- **Reliability**
  - Watchdog auto-recovery on output failure (playback position preserved) — device hotplug or format changes won't interrupt listening
  - End-of-track waits for the device pipeline to fully drain and progress nets out buffered audio — no clipped tails, no premature track switching
  - Device selection uses stable endpoint IDs, so replugged devices never resolve to the wrong output

## 🖼️ Screenshots

<img src="doc/img/en/playback.png" width="100%" alt="Playback details and word-by-word lyrics">

<img src="doc/img/en/library-home.png" width="49%" alt="Home recommendations"><img src="doc/img/en/library-albums.png" width="49%" alt="Album browsing">

<img src="doc/img/en/library-album.png" width="49%" alt="Album details"><img src="doc/img/en/library-sources.png" width="49%" alt="Local and remote music sources">

<img src="doc/img/en/library-quality.png" width="49%" alt="Library quality badges"><img src="doc/img/en/library-spectrogram.png" width="49%" alt="Full-track spectrogram and playhead">

<img src="doc/img/en/audio-output.png" width="49%" alt="Audio output devices and modes"><img src="doc/img/en/dsp-equalizer.png" width="49%" alt="10-band EQ and combined response">

<img src="doc/img/en/dsp-convolution.png" width="49%" alt="Convolution correction curve editor"><img src="doc/img/en/dsp-loudness.png" width="49%" alt="Loudness normalization and target level">

<img src="doc/img/en/playback-translation.png" width="49%" alt="Word-by-word lyrics and translations"><img src="doc/img/en/playback-shader.png" width="49%" alt="Real-time shader background">

<img src="doc/img/en/desktop-lyrics.png" width="49%" alt="Floating desktop lyrics"><img src="doc/img/en/taskbar-lyrics.png" width="49%" alt="Taskbar lyrics and live spectrum">

<img src="doc/img/en/listening-stats.png" width="49%" alt="Listening statistics"><img src="doc/img/en/listening-report.png" width="49%" alt="Yearly listening report">

<img src="doc/img/en/library-search.png" width="49%" alt="Searching for a song across sources"><img src="doc/img/en/library-source-filter.png" width="49%" alt="Filtering the library by source">

<img src="doc/img/en/playback-queue.png" width="49%" alt="Playback queue"><img src="doc/img/en/audio-transitions.png" width="49%" alt="Track transitions and fades">

<img src="doc/img/en/library-versions.png" width="49%" alt="Multiple versions of a song"><img src="doc/img/en/lyrics-sources.png" width="49%" alt="Lyrics source priority">

<img src="doc/img/en/listening-report-preview.png" width="49%" alt="Yearly listening report preview"><img src="doc/img/en/audio-convert.png" width="49%" alt="Audio conversion formats">

## ✍️ Contributing & Building

Issues and Pull Requests are welcome.

### Build from Source

**Prerequisites**

- [.NET 11 SDK](https://dotnet.microsoft.com/) (both the main app and the playback process are published with Satori GC; its MSBuild SDK is restored from NuGet automatically)
- Windows 10 19041 or later
- Visual Studio 2026 or later with the WinUI workload

**Steps**

1. Clone the repository:
   ```bash
   git clone https://github.com/Johnwikix/original-sound-hq-player.git
   ```
2. Install the private package `Microsoft.Windows.CsWinRT 2.3.2-prerelease.261026.1-nogcpressure`: the project references a modified build by the author that is not published to any NuGet feed. Download `Microsoft.Windows.CsWinRT.2.3.2-prerelease.261026.1-nogcpressure.nupkg` from the [CsWinRT release page](https://github.com/Johnwikix/CsWinRT/releases/tag/2.3.2-prerelease.261026.1), place it in any local folder (e.g. `C:\nuget-local`) to serve as a local nupkg repository, and register that folder as a NuGet package source before restoring:
   ```powershell
   dotnet nuget add source "C:\nuget-local" --name local
   ```
   You can also add it in VS under Tools → NuGet Package Manager → Package Manager Settings → Package Sources. The command-line build in the next section depends on this step too.
3. Open `WinUIMusicPlayer.sln` in Visual Studio and restore NuGet packages
4. Press `Ctrl+Shift+B` to build the solution
5. Press `Ctrl+F5` to launch without debugging

### Build and Deploy Release from the Command Line (no Visual Studio)

With just the .NET 11 SDK, the dotnet CLI can build and deploy the same way
Visual Studio does when running Release:

```powershell
# 1. Build the Release deployment layout (the TFM segment changes with TargetFramework)
$layout = "bin\x64\Release\net11.0-windows10.0.26100.0\win-x64"
dotnet build WinUIMusicPlayer.csproj -c Release -p:Platform=x64

# 2. Copy Content assets into the layout (app icons/tiles, default covers, and UpdateNotes.json
#    are not copied to the build output by default; VS does this automatically when deploying)
Copy-Item Assets\*.png, Assets\icon.ico "$layout\Assets\" -Force
Copy-Item UpdateNotes.json $layout -Force

# 3. Register the build output with the system — the same deployment step VS performs
#    (requires Developer Mode in Windows settings)
Add-AppxPackage -Register "$layout\AppxManifest.xml"
```

- The registration points at the build output folder: rebuild (repeating steps 2–3) and relaunch to run the new build; re-register after the manifest version changes
- The app shows up in the Start menu; remove the registration with `Get-AppxPackage SennpaiStudio.528762A6196EF | Remove-AppxPackage`
- Add `-ForceApplicationShutdown` when re-registering while the app is running
- For a distributable installer (.msix), add `-p:GenerateAppxPackageOnBuild=true` to step 1; the package is written to the repository's `AppPackages\` folder (sign it yourself before installing)

> **Architecture note**: audio playback runs in a standalone process,
> `External\AudioPlayer` (FFmpeg + self-developed WASAPI/ASIO interop, published
> as a single-file NativeAOT binary; `Player\AudioPlayer.exe` in the repo is the
> staged build artifact), communicating with the main app over shared-memory
> IPC. See [External/AudioPlayer/README.md](External/AudioPlayer/README.md) for
> engine details.

## 💰 Donations

If you find Sincerus helpful, consider buying the developer a coffee ☕ — your support keeps the project alive and updated!

**[Afdian](https://afdian.com/a/SennpeiStudio)** · Alipay / WeChat Pay QR codes:

| Alipay | WeChat Pay |
| :---: | :---: |
| <img src="doc/img/donation/alipay.png" width="240" alt="Alipay QR code"> | <img src="doc/img/donation/wechat.png" width="240" alt="WeChat Pay QR code"> |

## 💖 Dependencies & Credits

### Third-Party Libraries

| Library | Description | License |
| :--- | :--- | :--- |
| [H.NotifyIcon.WinUI](https://github.com/HavenDV/H.NotifyIcon) | System tray icon | MIT |
| [WinUIEx](https://github.com/dotMorten/WinUIEx) | WinUI window extensions | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MVVM framework | MIT |
| [DevWinUI](https://github.com/ghost1372/DevWinUI) | Locally maintained scrolling, shadow controls and carousel animations | MIT |
| [atldotnet (z440.atl.core)](https://github.com/Zeugma440/atldotnet) | Audio format metadata reading | MIT |
| [FFmpeg](https://ffmpeg.org/) (9.0.1 minimal audio build) | Audio decoding/resampling/conversion (one shared DLL set for both processes) | LGPL-2.1+ |
| [FFmpeg.AutoGen](https://github.com/FFmpeg/FFmpeg.AutoGen) | .NET bindings for FFmpeg | MIT |
| [Satori GC](https://github.com/hez2010/Satori) | Experimental .NET 11 GC (used when publishing the main app and the playback process) | MIT |
| [WavPack](https://www.wavpack.com/) | WavPack / WavPack-DSD decoding (native library) | BSD-3-Clause |
| [Lyricify.Lyrics.Helper](https://github.com/WXRIW/Lyricify-Lyrics-Helper) | Lyrics search and parsing | MIT |
| [Isolation](https://github.com/Storyteller-Studios/Isolation) | Shader fluid background | MIT |
| [Microsoft.PinYinConverter](https://github.com/stanzhai/MsPinyinConverter) | Pinyin conversion | MIT |
| [ZLinq](https://github.com/dotnet/ZLinq) | Zero-allocation LINQ | MIT |
| [sqlite-net-pcl](https://github.com/praeclarum/sqlite-net) | SQLite ORM | MIT |
| [Serilog](https://serilog.net/) | Structured logging | Apache-2.0 |
| [Microsoft.Graphics.Win2D](https://github.com/microsoft/Win2D) | 2D graphics rendering | MIT |

### Code References

- [BetterLyrics](https://github.com/jayfunc/BetterLyrics)
- [WindowsMusicPlayer-TheUntamedMusicPlayer](https://github.com/LanZhan-Harmony/WindowsMusicPlayer-TheUntamedMusicPlayer)
- [HyPlayer](https://github.com/HyPlayer/HyPlayer)
- [DevWinUI](https://github.com/ghost1372/DevWinUI)
- [AF Media Bar](https://github.com/Fervent-Tempo/AF-Media-Bar)

## 📄 License

This project is licensed under the [GNU AGPL-3.0 License](LICENSE).

## 📬 Contact

- QQ Group: Group 1 `1009034363`, Group 2 `1033738779`
- Email: [dannypan9709@foxmail.com](mailto:dannypan9709@foxmail.com)

## 🗂️ Data Storage

Application data is stored at:

- User data: `%userprofile%\documents\OriginalSoundPlayer`
- Loudness analysis cache: `%LOCALAPPDATA%\WinUIMusicPlayer\LoudnessCache` (redirected by MSIX filesystem virtualization to the same folder under `%LOCALAPPDATA%\Packages\<PackageFamilyName>\LocalCache\Local\` when installed from the Store)

### Library migration backups

Before a major schema change or bulk data migration, the player saves a standalone SQLite snapshot under `Backups` beside the active database. The default location is `OriginalSoundPlayer\DataBase\Backups` in your Documents folder. The startup log records the exact path. The filename includes the source and target library generations and the SHA-256 digest. An initial import needs space for both the snapshot and the new working database.

Each library generation upgrade (song version grouping, the USB send ledger, tag caches, etc.) produces its own snapshot — `v2-to-v3` means generation 2 upgraded to generation 3 — so the `Backups` folder may hold several generations side by side.

The snapshot includes tracks, favorites, playlists, lyrics, and history stored in the main library. Audio files, external artwork, separate caches, and settings have their own storage. Keep the snapshot while a migration is in progress. Once you have verified the upgraded library, you can archive or remove older snapshots.

To restore, exit the player completely. Move `MusicDatabase.song-v1.db` and any accompanying `-wal`, `-shm`, and `-journal` files together into a separate empty folder. Copy the desired snapshot to the database directory as `MusicDatabase.song-v1.db`, then launch the player to replay the applicable migrations. Releases predating song-version management use `MusicDatabase.db` and need a library from that era.

---

<div align="center">
  <sub>Crafted with ❤ by Sennpai Studio</sub>
</div>