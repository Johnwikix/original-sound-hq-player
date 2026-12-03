# FFmpeg 构建记录（2026-12-03）

2026-12-03 使用 n9.0.1 源码、UCRT64 GCC 16.2.0 和独立构建目录，重新构建
`avcodec-63.dll`、`avformat-63.dll`。DTS 解封装器及其选择的 DCA 解析器继续识别
裸 DTS、PCM 标记的 DTS-CD WAV，以及现有解封装器已经识别的 DTS 音轨。

`build/ffmpeg-dts-core.patch` 将 DCA 解码路径限定为经典 DTS Core 转 PCM。
带 Core 的 DTS-HD 音轨仅取 Core，输出其采样率和声道布局。DTS Express（LBR）和
无 Core 的 DTS-HD（含 XLL）会被拒绝。解码器已移除扩展代码及 `core_only` 选项。
DCA 解析器保留扩展帧边界识别。探测器按长度、对齐和 CRC 校验载体起始处的 EXSS 头，
使仅含单帧扩展数据的 PCM 标记 WAV 也能识别为 DTS 并交由解码器拒绝。

在 MSYS2 UCRT64 中准备 n9.0.1 的独立源码副本和空输出目录。将以下三个参数
分别指向源码、构建输出和安装目录。调用时处理 Windows 工作树的 CRLF 行尾。

```bash
bash -c 'eval "$(tr -d "\r" < "$0")"' build/ffmpeg-network.sh \
  "$source_dir" "$build_dir" "$install_dir"
```

脚本在配置前校验并应用 DSF 和 DTS Core 补丁。备用的 `Libraries/FFmpeg/build-audio*.sh`
入口也应用 DTS Core 补丁。补丁已应用时可直接重跑。确认 MSYS2 中可调用 Git、
make、NASM 和 UCRT64 GCC。

从 Plugins 分支 df6f9d99 复用的网络版构建，2026-09-21 迁入。

2026-09-22 在原有 `network-src` / `build-network` 中应用仓库内
`build/ffmpeg-dsf-seek.patch`，使用同一工具链执行 `make -j8 && make install`，
仅替换 `avformat-63.dll`。DSF 新增固定块随机定位、样本数时长，跳过不存在的 ID3 标签。
`build/ffmpeg-network.sh` 会校验并按需应用同一补丁，已应用时不重复修改。
用户已授权按需使用 `G:\SoftwareProject\ffmpeg` 的源码重新编译 FFmpeg。

- 源码：`G:\SoftwareProject\ffmpeg\src`，tag `n9.0.1`。
- 独立源码工作树：`G:\SoftwareProject\ffmpeg\network-src`。
- 构建/安装：`G:\SoftwareProject\ffmpeg\build-network`、`install-network`。
- 工具链：`G:\msys64` UCRT64；完整 configure 参数与步骤见 `build/ffmpeg-network.sh`。
- Windows TLS 使用系统 Schannel，播放器强制验证证书；运行时协议白名单限制为 HTTP/HTTPS 及底层连接协议。
- 保留原有音频编解码功能（含 AC3/EAC3、DSD、WavPack、转换编码器）；未启用 HLS 或 DRM。
- DLL 新增系统依赖：Secur32/Crypt32/WS2_32；无需额外分发 TLS 库。

## 源码提交

bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa

## SHA-256

- `avcodec-63.dll`：`d371d6b18fc9dc48e7b766a13cdad86de8364c36ee87fe9f8dd752a1d41c55c6`
- `avformat-63.dll`：`f0381e9bd94ec891e556f7b5c58f400826d2f1f29847a6de3ceb2d373e92387a`
- `avutil-61.dll`：`7e831891ab03fb20eddd8ff57a1967bb8c694c35d974369ba22be570f4473169`
- `swresample-7.dll`：`44b35ea4483c3efa517c827ceee3bf8fe65fe514690a1d3aa6e55eb113e8d940`
