# 远程播放回归

直接运行项目可验证远程播放断线恢复、版本缓存和播放进度。混播验证使用生产选曲、网络桥接及 IPC 代码，并启动传入的 NativeAOT 播放器。通过 WASAPI 渲染进度和交接令牌检查播放效果，测试输出音量为零。

启动本机 Jellyfin 和 Navidrome 测试服务，并准备由 WsgiDAV 提供的 `network.wav`，格式为 48 kHz 双声道 PCM，时长 8 秒。飞牛场景在进程内启动本机 HTTP 协议夹具。脚本从 `TestService` 目录加载两个实服的播放凭据。`AudioPlayer.exe` 所在目录需包含主项目随包分发的 FFmpeg 和 WavPack DLL。

```powershell
$scratch = Join-Path $PWD 'artifacts/mixed-playback-regression'
dotnet build ./_tools/RemotePlaybackRegression -c Release --artifacts-path "$scratch/build"
$probe = "$scratch/build/bin/RemotePlaybackRegression/release/RemotePlaybackRegression.dll"
./_tools/RemotePlaybackRegression/RunMixedPlayback.ps1 -RegressionPath $probe `
    -AudioPlayerPath <发布目录的AudioPlayer.exe> -Workspace "$scratch/runs"
```

测试覆盖自然切歌、手动下一首、候播读取延迟后的直接切歌，以及 Jellyfin 和 Navidrome 之间的交接。WebDAV 用例还会延迟交接通知，确认控制命令先依据取消回执提交实际播放起点。飞牛夹具分别卡住认证、HTTP 响应头和无 Range 音频响应，验证连接随取消断开，连续两次 Next 只提交最终选中的曲目。可用 `-Providers` 选择音源，或用 `-WebDavUrl` 指定本机 WebDAV 根地址。检查结束后停止本次启动的测试服务并移除独立产物目录。
