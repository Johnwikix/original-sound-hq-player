using System;
using System.IO;
using System.Text;
using AudioDecoding.Shared;
using BassPlayerIpc.Shared;
using FFmpeg.AutoGen;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.AudioConverters
{
    /// <summary>
    /// 基于 FFmpeg(libavformat/libavcodec/libswresample) DLL 的进程内音频转换器，
    /// 取代旧的 BASS(bassenc) 转换管线：解码 → swresample 重采样/位深/DSD 增益 → 编码封装。
    /// 位深决策与旧版 BASS 转换器保持一致：
    ///   wav  : 24bit 源 → 24bit PCM；16bit/未知(非 DSD) → 16bit；其余(32bit/float/DSD) → float；
    ///   flac/alac : ≥24bit 或 DSD → 24bit，否则 16bit；
    ///   mp3/aac/ogg/opus : 有损，按 bitRateKbps 编码（默认 320 kbps）；wma 输出已移除。
    /// </summary>
    public sealed unsafe class FFmpegAudioConverter
    {
        /// <summary>转换进度(0-100)，在转换线程上回调。</summary>
        public EventHandler<double>? progressEvent;

        // 单次 Convert 期间的有效字段（供编码回调取包，避免闭包捕获指针）
        private AVCodecContext* _encCtx;
        private AVFormatContext* _ofmtCtx;
        private AVStream* _outStream;
        private AVPacket* _pkt;
        private int _outRate;

        private const int FlacCompressionLevel = 8; // 对应旧版 libflac "--best"
        private static readonly int[] OpusRates = [8000, 12000, 16000, 24000, 48000];

        /// <summary>
        /// 元数据内联能力（随转换一次写入，不再有 ATL 后置）：
        /// 基本标签：除 wav 外全部容器（RIFF INFO 无 UTF-8 互操作——中文在按本地码页
        /// 读取的播放器/资源管理器里必然乱码，wav 干脆不写）；
        /// 歌词：flac/aac/alac/ogg/opus（mp3 经 ffmpeg 只能写成 TXXX、ATL 不识别）；
        /// 封面：mp3/flac/aac/alac 走附加图片流；ogg/opus 走 METADATA_BLOCK_PICTURE
        /// （这两类 muxer 都不接受视频流， wav 不支持）。
        /// </summary>
        private static bool SupportsInlineLyrics(string format) => format is "flac" or "aac" or "alac" or "ogg" or "opus";
        private static bool SupportsAttachedPicCover(string format) => format is "mp3" or "flac" or "aac" or "alac";
        private static bool SupportsPictureCommentCover(string format) => format is "ogg" or "opus";
        private static bool SupportsInlineTags(string format) => format != "wav";

        public void Convert(string inputPath, string outputPath, string format, int dsdPcmFreq = 0, int dsdGainDb = 0, int bitRateKbps = 320, ConversionMetadata? metadata = null)
            => Convert(new AudioInput(inputPath), outputPath, format, dsdPcmFreq, dsdGainDb, bitRateKbps, metadata);

        public void Convert(AudioInput input, string outputPath, string format, int dsdPcmFreq = 0, int dsdGainDb = 0,
            int bitRateKbps = 320, ConversionMetadata? metadata = null)
        {
            input.Validate();
            string inputPath = input.Path;
            if (string.Equals(Path.GetFullPath(inputPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
                throw new IOException("转换目标与源文件相同。");
            // RIFF INFO 没有 UTF-8 互操作（中文按本地码页读取的软件必乱码），wav 不写任何元数据
            if (!SupportsInlineTags(format)) metadata = null;
            bool isDsd = IsDsdFile(inputPath);
            bool applyGain = isDsd && dsdGainDb != 0;
            double gainLinear = applyGain ? Math.Pow(10, dsdGainDb / 20.0) : 1.0;

            AVFormatContext* inFmt = null;
            AVDictionary* inputOptions = null;
            AVCodecContext* decCtx = null;
            AVFormatContext* ofmtCtx = null;
            AVCodecContext* encCtx = null;
            SwrContext* swr = null;
            SwrContext* gainSwr = null;
            AVPacket* pkt = ffmpeg.av_packet_alloc();
            AVFrame* decFrame = ffmpeg.av_frame_alloc();
            AVFrame* swrFrame = ffmpeg.av_frame_alloc();
            AVFrame* gainFrame = ffmpeg.av_frame_alloc();
            EncoderFrameFeeder? chunker = null;

            try
            {
                if (input.SampleRange is not null)
                    CuePcmSource.SetInputOptions(&inputOptions);
                int ret = ffmpeg.avformat_open_input(&inFmt, inputPath, null, &inputOptions);
                if (ret < 0) throw CreateException(ret, $"无法打开音频文件: {inputPath}");
                if (ffmpeg.avformat_find_stream_info(inFmt, null) < 0)
                    throw new InvalidOperationException($"无法读取流信息: {inputPath}");

                int streamIndex = ffmpeg.av_find_best_stream(inFmt, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
                if (streamIndex < 0)
                {
                    // 实测存在 RAR/ZIP 改名 .flac、0 字节空文件：把检测到的容器报出来，别只说"没有音频流"
                    byte* namePtr = inFmt->iformat->name;
                    int nameLen = 0;
                    while (namePtr != null && namePtr[nameLen] != 0) nameLen++;
                    string container = namePtr != null ? Encoding.ASCII.GetString(namePtr, nameLen) : "?";
                    string size = new FileInfo(inputPath).Length.ToString("N0");
                    throw new InvalidOperationException(
                        $"文件中没有音频流: 容器={container}，文件 {size} 字节（疑似非音频文件）: {inputPath}");
                }
                AVStream* inStream = inFmt->streams[streamIndex];
                PcmSampleRange? crop = null;
                if (input.SampleRange is { } range)
                {
                    crop = new(range, inFmt, inStream, inputPath, inFmt->pb != null && (inFmt->pb->seekable & ffmpeg.AVIO_SEEKABLE_NORMAL) != 0);
                    if (range.StartSample != 0 && !crop.Seek(inFmt, streamIndex, range.StartSample))
                        throw new IOException("无法定位到 CUE 音频区间。");
                }

                AVCodec* decoder = ffmpeg.avcodec_find_decoder(inStream->codecpar->codec_id);
                if (decoder == null) throw new InvalidOperationException($"没有可用解码器: {inStream->codecpar->codec_id}");
                decCtx = ffmpeg.avcodec_alloc_context3(decoder);
                ffmpeg.avcodec_parameters_to_context(decCtx, inStream->codecpar);
                if (ffmpeg.avcodec_open2(decCtx, decoder, null) < 0)
                    throw new InvalidOperationException("解码器打开失败");

                // WAV/PCM 解码器常给出 UNSPEC 顺序布局；swr_init 会把 UNSPEC 规范化成
                // 原生默认布局，导致 swr_convert_frame 的配置比较报 INPUT_CHANGED。
                // 仅补全未知布局；E-AC-3 的 5.1(side) 不能替换成默认 5.1(back)，
                // 否则重采样器配置与真实解码帧不同，且侧环绕语义会丢失。
                if (decCtx->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
                {
                    int channels = Math.Max(1, decCtx->ch_layout.nb_channels);
                    ffmpeg.av_channel_layout_uninit(&decCtx->ch_layout);
                    ffmpeg.av_channel_layout_default(&decCtx->ch_layout, channels);
                }

                int depth = DetectBitDepth(decCtx, isDsd);
                AVSampleFormat rangedSampleFormat = AVSampleFormat.AV_SAMPLE_FMT_NONE;
                if (crop is not null)
                {
                    rangedSampleFormat = ffmpeg.av_get_packed_sample_fmt(decCtx->sample_fmt);
                    if (depth == 0)
                        depth = decCtx->bits_per_coded_sample > 0 ? decCtx->bits_per_coded_sample
                            : ffmpeg.av_get_bytes_per_sample(rangedSampleFormat) * 8;
                }
                int inRate = decCtx->sample_rate != 0 ? decCtx->sample_rate : 48000;
                int outRate = isDsd && dsdPcmFreq > 0 ? dsdPcmFreq : inRate;

                SelectEncoder(format, depth, isDsd, rangedSampleFormat, ref outRate,
                    out string muxerName, out AVCodecID encCodecId, out AVSampleFormat encFmt, out int flacBps);

                ffmpeg.avformat_alloc_output_context2(&ofmtCtx, null, muxerName, outputPath);
                if (ofmtCtx == null) throw new InvalidOperationException($"不支持的输出格式: {format}");

                // These CUE WAV formats already match the packed samples produced by swresample.
                bool rawPcmWav = encCodecId is AVCodecID.AV_CODEC_ID_PCM_S32LE or AVCodecID.AV_CODEC_ID_PCM_F64LE;
                AVCodec* encoder = rawPcmWav ? null : ffmpeg.avcodec_find_encoder(encCodecId);
                if (encoder == null && !rawPcmWav) throw new InvalidOperationException($"没有可用编码器: {encCodecId}");

                encCtx = ffmpeg.avcodec_alloc_context3(encoder);
                if (encCtx == null) throw new OutOfMemoryException();
                encCtx->sample_fmt = encFmt;
                encCtx->sample_rate = outRate;
                encCtx->bit_rate = IsLossless(encCodecId) ? 0 : Math.Max(16, bitRateKbps) * 1000L;
                if (encCodecId == AVCodecID.AV_CODEC_ID_VORBIS)
                {
                    // libvorbis 的受管 ABR 模式在 DSD 转换的高采样率（88.2k/176.4k）下低于
                    // 编码器允许的最小码率，vorbis_encode_setup 直接失败（DSF→OGG 无反应的根因）；
                    // 改用质量模式（等价 CLI -q:a），码率档位映射到就近的 vorbis 质量档。
                    encCtx->flags |= ffmpeg.AV_CODEC_FLAG_QSCALE;
                    encCtx->global_quality = VorbisQualityFor(bitRateKbps) * ffmpeg.FF_QP2LAMBDA;
                    encCtx->bit_rate = 0;
                }
                if (rawPcmWav)
                {
                    if (!BitConverter.IsLittleEndian)
                        throw new PlatformNotSupportedException("WAV PCM export requires little-endian samples.");
                    ret = ffmpeg.av_channel_layout_copy(&encCtx->ch_layout, &decCtx->ch_layout);
                    if (ret < 0) throw CreateException(ret, "设置 WAV 声道布局失败");
                    encCtx->codec_type = AVMediaType.AVMEDIA_TYPE_AUDIO;
                    encCtx->codec_id = encCodecId;
                    encCtx->bits_per_coded_sample = ffmpeg.av_get_bits_per_sample(encCodecId);
                    encCtx->block_align = ffmpeg.av_get_bytes_per_sample(encFmt) * encCtx->ch_layout.nb_channels;
                    encCtx->bit_rate = (long)encCtx->block_align * outRate * 8;
                }
                else
                {
                    // lame 等编码器只接受原生声道布局；解码器可能是 UNSPEC 顺序，统一规范化
                    ffmpeg.av_channel_layout_default(&encCtx->ch_layout, Math.Max(1, decCtx->ch_layout.nb_channels));
                    SelectEncoderChannelLayout(encCtx, encoder);
                    // 采样率对齐编码器支持表（lame 最高 48k 等），避免 DSD 高采样率直接失败
                    outRate = SnapRateToEncoder(encCtx, encoder, outRate);
                    encCtx->sample_rate = outRate;
                    if (flacBps > 0) encCtx->bits_per_raw_sample = flacBps;
                    if (encCodecId == AVCodecID.AV_CODEC_ID_FLAC)
                    {
                        encCtx->compression_level = FlacCompressionLevel;
                        // FFmpeg otherwise reduces a 32-bit FLAC request to 24 bits.
                        if (flacBps == 32) encCtx->strict_std_compliance = ffmpeg.FF_COMPLIANCE_EXPERIMENTAL;
                    }
                    if ((ofmtCtx->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
                        encCtx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;

                    ret = ffmpeg.avcodec_open2(encCtx, encoder, null);
                    if (ret < 0)
                        throw CreateException(ret, $"编码器打开失败 ({encCodecId}, {outRate} Hz, {encCtx->ch_layout.nb_channels} 声道)");
                }

                AVStream* outStream = ffmpeg.avformat_new_stream(ofmtCtx, null);
                if (outStream == null) throw new OutOfMemoryException();
                outStream->time_base = new AVRational { num = 1, den = outRate };
                ret = ffmpeg.avcodec_parameters_from_context(outStream->codecpar, encCtx);
                if (ret < 0) throw CreateException(ret, "设置输出音频参数失败");

                // 封面（mp3/flac/m4a）：附加图片流，包数据在 write_header 后首个写入；
                // ogg/opus 的 muxer 不接受视频流，封面走 METADATA_BLOCK_PICTURE 注释。
                // 损坏封面（解析不出宽高，如截断 JPEG）必须跳过：mp4/m4a 封装器会因
                // 0x0 尺寸的视频流在 write_header 直接 EINVAL，导致整首歌失败。
                AVStream* picStream = null;
                if (metadata?.CoverBytes is { Length: > 0 } coverBytes && SupportsAttachedPicCover(format))
                {
                    var (cw, chh) = DetectImageDimensions(coverBytes);
                    if (cw > 0 && chh > 0)
                        picStream = CreateAttachedPicStream(ofmtCtx, coverBytes);
                }

                // 第一级重采样：解码格式 → 编码格式（DSD 需增益且目标为整型时先到 float，
                // 由第二级 gainSwr 完成 float → 整型，保证增益在浮点域施加）。
                bool gainNeedsFloatStage = applyGain && !IsFloatFormat(encFmt);
                AVSampleFormat primaryFmt = gainNeedsFloatStage ? AVSampleFormat.AV_SAMPLE_FMT_FLT : encFmt;

                ffmpeg.swr_alloc_set_opts2(&swr, &encCtx->ch_layout, primaryFmt, outRate,
                    &decCtx->ch_layout, decCtx->sample_fmt, decCtx->sample_rate, 0, null);
                if (swr == null) throw new InvalidOperationException("swresample 创建失败");
                if (ffmpeg.swr_init(swr) < 0) throw new InvalidOperationException("swresample 初始化失败");

                // 跟踪 swr 实际按什么输入参数初始化：拼接/损坏的 MP3 会在文件中途切换
                // 采样率/声道数（实测 44.1k 立体声 → 24k、结尾混入单声道帧），固定参数的
                // swresample 会返回 AVERROR_INPUT_CHANGED 让整首歌失败。参数变化时重建即可
                // 连续转换（与 ffmpeg CLI 的 aresample 行为一致）。
                AVSampleFormat swrInFmt = decCtx->sample_fmt;
                int swrInRate = decCtx->sample_rate;
                int swrInNbCh = decCtx->ch_layout.nb_channels;
                int swrInOrder = (int)decCtx->ch_layout.order;
                ulong swrInMask = decCtx->ch_layout.u.mask;

                bool SwrMatchesFrame(AVFrame* f) =>
                    (AVSampleFormat)f->format == swrInFmt && f->sample_rate == swrInRate
                    && f->ch_layout.nb_channels == swrInNbCh && (int)f->ch_layout.order == swrInOrder
                    && (f->ch_layout.order != AVChannelOrder.AV_CHANNEL_ORDER_NATIVE
                        || f->ch_layout.u.mask == swrInMask);

                void RebuildSwr(ref SwrContext* swr, AVCodecContext* encoderCtx, AVFrame* f)
                {
                    SwrContext* fresh = null;
                    try
                    {
                        int result = ffmpeg.swr_alloc_set_opts2(&fresh, &encoderCtx->ch_layout, primaryFmt, outRate,
                            &f->ch_layout, (AVSampleFormat)f->format, f->sample_rate, 0, null);
                        if (result < 0) throw new InvalidOperationException($"重采样器分配失败: {result}");
                        InitializeOwnedResampler(ref fresh);
                        SwrContext* old = swr;
                        swr = fresh;
                        fresh = null; // 外层转换流程接管；失败时仍保留旧上下文供 finally 清理。
                        if (old != null) ffmpeg.swr_free(&old);
                    }
                    finally
                    {
                        if (fresh != null) ffmpeg.swr_free(&fresh);
                    }
                    swrInFmt = (AVSampleFormat)f->format;
                    swrInRate = f->sample_rate;
                    swrInNbCh = f->ch_layout.nb_channels;
                    swrInOrder = (int)f->ch_layout.order;
                    swrInMask = f->ch_layout.u.mask;
                }

                if (gainNeedsFloatStage)
                {
                    ffmpeg.swr_alloc_set_opts2(&gainSwr, &encCtx->ch_layout, encFmt, outRate,
                        &encCtx->ch_layout, AVSampleFormat.AV_SAMPLE_FMT_FLT, outRate, 0, null);
                    if (gainSwr == null || ffmpeg.swr_init(gainSwr) < 0)
                        throw new InvalidOperationException("DSD 增益级初始化失败");
                }

                // 先确认输入可重采样，再创建或截断目标文件。
                if ((ofmtCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
                {
                    ret = ffmpeg.avio_open(&ofmtCtx->pb, outputPath, ffmpeg.AVIO_FLAG_WRITE);
                    if (ret < 0) throw CreateException(ret, $"无法创建输出文件: {outputPath}");
                }

                // 标签/歌词/（ogg·opus 的封面注释）在 write_header 时落入容器
                if (metadata is not null)
                    WriteInlineTags(ofmtCtx, metadata, format);

                AVDictionary* headerOpts = null;
                if (muxerName == "ipod")
                    ffmpeg.av_dict_set(&headerOpts, "movflags", "+faststart", 0); // m4a 元数据前置，利于流式播放
                else if (rawPcmWav)
                    ffmpeg.av_dict_set(&headerOpts, "rf64", "auto", 0);
                int headerRet = ffmpeg.avformat_write_header(ofmtCtx, &headerOpts);
                ffmpeg.av_dict_free(&headerOpts);
                if (headerRet < 0)
                    throw CreateException(headerRet, "写入文件头失败");

                // 附加封面包：首个写入，位于所有音频包之前
                if (picStream != null)
                    WriteAttachedPic(ofmtCtx, picStream, metadata!.CoverBytes!);

                chunker = new EncoderFrameFeeder(encCtx, rawPcmWav ? WritePcmFrame : EncodeFrame);
                double totalSeconds = input.SampleRange is { } segment ? segment.FrameCount / (double)segment.SampleRate
                    : inFmt->duration > 0 ? inFmt->duration / (double)ffmpeg.AV_TIME_BASE : 0;
                long samplesWritten = 0;
                int lastPercent = -1;

                // 每帧编码后需要立即取包写出，编码器内部缓冲有限，积压会返回 EAGAIN
                _encCtx = encCtx;
                _ofmtCtx = ofmtCtx;
                _outStream = outStream;
                _outRate = outRate;
                _pkt = pkt;

                void ConvertDecodedFrames(AVCodecContext* decoderContext, AVCodecContext* encoderContext,
                    AVFrame* decoded, SwrContext* gainResampler, AVFrame* gained, AVFrame* resampled, ref SwrContext* resampler)
                {
                    byte** offsetData = stackalloc byte*[64];
                    while (crop is not { EndReached: true } && ffmpeg.avcodec_receive_frame(decoderContext, decoded) >= 0)
                    {
                        AVFrame cropped = default;
                        AVFrame* frame = decoded;
                        if (crop is not null)
                        {
                            crop.Crop(decoded, out int skip, out int take);
                            if (take == 0) continue;
                            if (decoded->ch_layout.nb_channels is < 1 or > 64)
                                throw new InvalidDataException("CUE 声道数超出支持范围。");
                            // swresample 借用裁剪后的视图，解码帧仍持有原始缓冲区。
                            cropped = *decoded;
                            cropped.nb_samples = take;
                            cropped.extended_data = PcmSampleRange.OffsetInput(decoded, skip, offsetData);
                            frame = &cropped;
                        }
                        if (!SwrMatchesFrame(frame)) RebuildSwr(ref resampler, encoderContext, frame);
                        ConvertFrame(frame, resampler, gainResampler, gained, resampled,
                            applyGain, gainLinear, primaryFmt, encFmt, outRate, &encoderContext->ch_layout,
                            chunker, ref samplesWritten);
                    }
                }

                while (crop is not { EndReached: true } && ffmpeg.av_read_frame(inFmt, pkt) >= 0)
                {
                    if (pkt->stream_index == streamIndex)
                    {
                        ffmpeg.avcodec_send_packet(decCtx, pkt);
                        ConvertDecodedFrames(decCtx, encCtx, decFrame, gainSwr, gainFrame, swrFrame, ref swr);
                    }
                    ffmpeg.av_packet_unref(pkt);
                    ReportProgress(totalSeconds, samplesWritten, outRate, ref lastPercent);
                }

                if (crop is not { EndReached: true })
                {
                    ffmpeg.avcodec_send_packet(decCtx, null);
                    ConvertDecodedFrames(decCtx, encCtx, decFrame, gainSwr, gainFrame, swrFrame, ref swr);
                    if (crop is not null && !crop.EndReached)
                        throw new InvalidDataException("音频源在 CUE 区间完成前结束。");
                }

                // 冲洗两级 swresample 的延迟缓冲
                FlushSwr(swr, gainSwr, gainFrame, swrFrame,
                    applyGain, gainLinear, primaryFmt, encFmt, outRate, &encCtx->ch_layout,
                    chunker, ref samplesWritten);

                chunker.Flush();

                // 冲洗编码器并写出剩余包
                if (!rawPcmWav)
                {
                    ffmpeg.avcodec_send_frame(encCtx, null);
                    DrainEncodedPackets();
                }

                ret = ffmpeg.av_write_trailer(ofmtCtx);
                if (ret < 0) throw CreateException(ret, "完成音频文件失败");
                ReportProgress(totalSeconds, samplesWritten, outRate, ref lastPercent, force: true);
            }
            finally
            {
                chunker?.Dispose();
                ffmpeg.av_frame_free(&gainFrame);
                ffmpeg.av_frame_free(&swrFrame);
                ffmpeg.av_frame_free(&decFrame);
                ffmpeg.av_packet_free(&pkt);
                if (swr != null) ffmpeg.swr_free(&swr);
                if (gainSwr != null) ffmpeg.swr_free(&gainSwr);
                if (encCtx != null) ffmpeg.avcodec_free_context(&encCtx);
                if (ofmtCtx != null)
                {
                    if (ofmtCtx->pb != null && (ofmtCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
                        ffmpeg.avio_closep(&ofmtCtx->pb);
                    ffmpeg.avformat_free_context(ofmtCtx);
                }
                if (decCtx != null) ffmpeg.avcodec_free_context(&decCtx);
                if (inFmt != null) ffmpeg.avformat_close_input(&inFmt);
                ffmpeg.av_dict_free(&inputOptions);
            }
        }

        // 初始化失败后调用方不能继续持有半初始化的原生资源。
        internal static void InitializeOwnedResampler(ref SwrContext* context)
        {
            int result = context == null ? -1 : ffmpeg.swr_init(context);
            if (result >= 0) return;
            fixed (SwrContext** owned = &context) ffmpeg.swr_free(owned);
            throw new InvalidOperationException($"重采样器按新输入参数初始化失败: {result}");
        }

        // ──────────────── 内联元数据写入 ────────────────

        /// <summary>把基本标签 + 歌词（+ ogg/opus 的封面注释）写入输出上下文 metadata。</summary>
        private static void WriteInlineTags(AVFormatContext* ofmtCtx, ConversionMetadata meta, string format)
        {
            void Set(string key, string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                ffmpeg.av_dict_set(&ofmtCtx->metadata, key, value, 0);
            }

            Set("title", meta.Title);
            Set("artist", meta.Artist);
            Set("album", meta.Album);
            if (meta.TrackNumber > 0) Set("track", meta.TrackNumber.ToString());
            if (meta.DiscNumber > 0) Set("disc", meta.DiscNumber.ToString());
            if (meta.Year > 0) Set("date", meta.Year.ToString());
            // mp3 经 ffmpeg 只能写成 TXXX（ATL 不识别），故 mp3 不内联歌词；
            // vorbis 系（flac/ogg/opus）用大写 LYRICS（ATL 对 vorbis 字段名大小写敏感）
            if (SupportsInlineLyrics(format))
                Set(format == "mp3" ? "lyrics" : "LYRICS", meta.Lyrics);

            // ogg/opus 封面：vorbis comment 标准位图键（FLAC picture block 的 base64）
            if (meta.CoverBytes is { Length: > 0 } cover && SupportsPictureCommentCover(format))
            {
                var (w, h) = DetectImageDimensions(cover);
                if (w <= 0 || h <= 0) return; // 损坏封面不写入注释（无意义且膨胀文件）
                string mime = string.IsNullOrWhiteSpace(meta.CoverMime) ? DetectImageMime(cover) : meta.CoverMime;
                Set("METADATA_BLOCK_PICTURE", System.Convert.ToBase64String(BuildFlacPictureBlock(mime, cover)));
            }
        }

        /// <summary>创建附加封面流（mp3/flac/m4a）：codec 按图片签名判定，不参与编码。</summary>
        private static AVStream* CreateAttachedPicStream(AVFormatContext* ofmtCtx, byte[] cover)
        {
            AVStream* picStream = ffmpeg.avformat_new_stream(ofmtCtx, null);
            picStream->disposition = ffmpeg.AV_DISPOSITION_ATTACHED_PIC;
            picStream->codecpar->codec_type = AVMediaType.AVMEDIA_TYPE_VIDEO;
            picStream->codecpar->codec_id = DetectImageCodec(cover);
            picStream->codecpar->format = -1;
            var (w, h) = DetectImageDimensions(cover);
            picStream->codecpar->width = w;
            picStream->codecpar->height = h;
            return picStream;
        }

        /// <summary>把封面字节作为单包写入附加图片流（紧随 write_header、先于所有音频包）。</summary>
        private static void WriteAttachedPic(AVFormatContext* ofmtCtx, AVStream* picStream, byte[] cover)
        {
            AVPacket* pkt = ffmpeg.av_packet_alloc();
            try
            {
                byte* buf = (byte*)ffmpeg.av_malloc((ulong)cover.Length);
                System.Runtime.InteropServices.Marshal.Copy(cover, 0, (IntPtr)buf, cover.Length);
                ffmpeg.av_packet_from_data(pkt, buf, cover.Length);
                pkt->stream_index = picStream->index;
                pkt->pts = 0;
                pkt->dts = 0;
                ffmpeg.av_packet_rescale_ts(pkt, new AVRational { num = 1, den = 1000 }, picStream->time_base);
                ffmpeg.av_write_frame(ofmtCtx, pkt);
                ffmpeg.av_packet_unref(pkt);
            }
            finally
            {
                ffmpeg.av_packet_free(&pkt);
            }
        }

        /// <summary>按图片字节签名判定编码（JPEG → mjpeg，PNG → png）。</summary>
        private static AVCodecID DetectImageCodec(byte[] data)
        {
            if (data.Length > 3 && data[0] == 0xFF && data[1] == 0xD8) return AVCodecID.AV_CODEC_ID_MJPEG;
            if (data.Length > 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
                return AVCodecID.AV_CODEC_ID_PNG;
            return AVCodecID.AV_CODEC_ID_MJPEG;
        }

        private static string DetectImageMime(byte[] data)
            => DetectImageCodec(data) == AVCodecID.AV_CODEC_ID_PNG ? "image/png" : "image/jpeg";

        /// <summary>解析图片尺寸：JPEG 扫 SOF0/SOF2 标记，PNG 读 IHDR 定长偏移；失败返回 (0,0)。</summary>
        private static (int Width, int Height) DetectImageDimensions(byte[] data)
        {
            if (data.Length > 24 && data[0] == 0x89 && data[1] == 0x50) // PNG：IHDR 固定在 16..23
            {
                int w = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
                int h = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
                return (w, h);
            }
            if (data.Length > 9 && data[0] == 0xFF && data[1] == 0xD8) // JPEG：扫 SOF0/SOF2
            {
                for (int i = 2; i + 9 < data.Length;)
                {
                    if (data[i] != 0xFF) { i++; continue; }
                    byte marker = data[i + 1];
                    if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3)
                    {
                        int h = (data[i + 5] << 8) | data[i + 6];
                        int w = (data[i + 7] << 8) | data[i + 8];
                        return (w, h);
                    }
                    if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) { i += 2; continue; } // 无长度段
                    int segLen = (data[i + 2] << 8) | data[i + 3];
                    if (segLen < 2) break;
                    i += 2 + segLen;
                }
            }
            return (0, 0);
        }

        /// <summary>
        /// 构造 FLAC PICTURE 元数据块（ogg/opus 的 METADATA_BLOCK_PICTURE 载荷）：
        /// 图片类型 3（front cover）+ MIME + 描述 + 尺寸（未知填 0）+ 位图数据，全大端。
        /// </summary>
        private static byte[] BuildFlacPictureBlock(string mime, byte[] image)
        {
            byte[] mimeBytes = System.Text.Encoding.ASCII.GetBytes(mime);
            using var ms = new MemoryStream(32 + mimeBytes.Length + image.Length);
            // FLAC 块为全大端，BinaryWriter 是小端，逐字段 BigEndian 写入
            void WriteU32(uint v)
            {
                ms.Write([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
            }
            WriteU32(0x00000003);              // picture type: front cover
            WriteU32((uint)mimeBytes.Length); ms.Write(mimeBytes);
            WriteU32(0);                       // description: 空
            WriteU32(0); WriteU32(0); WriteU32(0); // width/height/depth: 未知
            WriteU32(0);                       // colors: 未知
            WriteU32((uint)image.Length); ms.Write(image);
            return ms.ToArray();
        }

        // ──────────────── 内部管线 ────────────────

        private void ConvertFrame(AVFrame* decFrame, SwrContext* swr, SwrContext* gainSwr, AVFrame* gainFrame,
            AVFrame* swrFrame, bool applyGain, double gainLinear, AVSampleFormat primaryFmt, AVSampleFormat encFmt,
            int outRate, AVChannelLayout* outLayout, EncoderFrameFeeder chunker, ref long samplesWritten)
        {
            PrepareFrame(swrFrame, primaryFmt, outRate, outLayout);
            int ret = ffmpeg.swr_convert_frame(swr, swrFrame, decFrame);
            if (ret < 0) throw CreateException(ret, "重采样失败");
            if (swrFrame->nb_samples == 0) return;

            samplesWritten += swrFrame->nb_samples;

            if (gainSwr != null)
            {
                ApplyGain(swrFrame, gainLinear); // 浮点域施加 DSD 增益
                PrepareFrame(gainFrame, encFmt, outRate, outLayout);
                ret = ffmpeg.swr_convert_frame(gainSwr, gainFrame, swrFrame);
                if (ret < 0) throw CreateException(ret, "DSD 增益级转换失败");
                if (gainFrame->nb_samples > 0) chunker.Push(gainFrame);
            }
            else
            {
                if (applyGain) ApplyGain(swrFrame, gainLinear);
                chunker.Push(swrFrame);
            }
        }

        private void FlushSwr(SwrContext* swr, SwrContext* gainSwr, AVFrame* gainFrame, AVFrame* swrFrame,
            bool applyGain, double gainLinear, AVSampleFormat primaryFmt, AVSampleFormat encFmt,
            int outRate, AVChannelLayout* outLayout, EncoderFrameFeeder chunker, ref long samplesWritten)
        {
            while (true)
            {
                PrepareFrame(swrFrame, primaryFmt, outRate, outLayout);
                int ret = ffmpeg.swr_convert_frame(swr, swrFrame, null);
                if (ret < 0 || swrFrame->nb_samples == 0) break;

                samplesWritten += swrFrame->nb_samples;
                if (gainSwr != null)
                {
                    ApplyGain(swrFrame, gainLinear);
                    while (true)
                    {
                        PrepareFrame(gainFrame, encFmt, outRate, outLayout);
                        ret = ffmpeg.swr_convert_frame(gainSwr, gainFrame, swrFrame);
                        if (ret < 0 || gainFrame->nb_samples == 0) break;
                        chunker.Push(gainFrame);
                        if (ffmpeg.swr_get_out_samples(gainSwr, 0) <= 0) break;
                    }
                }
                else
                {
                    if (applyGain) ApplyGain(swrFrame, gainLinear);
                    chunker.Push(swrFrame);
                }
                if (ffmpeg.swr_get_out_samples(swr, 0) <= 0) break;
            }
        }

        /// <summary>av_frame_unref 会清空全部字段，重设 swr_convert_frame 要求的输出帧参数。</summary>
        private static void PrepareFrame(AVFrame* frame, AVSampleFormat fmt, int outRate, AVChannelLayout* outLayout)
        {
            ffmpeg.av_frame_unref(frame);
            frame->format = (int)fmt;
            frame->sample_rate = outRate;
            ffmpeg.av_channel_layout_copy(&frame->ch_layout, outLayout);
        }

        private static void ApplyGain(AVFrame* frame, double linear)
        {
            if (frame->format == (int)AVSampleFormat.AV_SAMPLE_FMT_FLT)
            {
                float* p = (float*)frame->data[0];
                int n = frame->nb_samples * frame->ch_layout.nb_channels;
                for (int i = 0; i < n; i++) p[i] = (float)(p[i] * linear);
            }
            else if (frame->format == (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP)
            {
                for (int ch = 0; ch < frame->ch_layout.nb_channels; ch++)
                {
                    float* p = (float*)frame->data[(uint)ch];
                    for (int i = 0; i < frame->nb_samples; i++) p[i] = (float)(p[i] * linear);
                }
            }
        }

        private void WritePacket(AVPacket* pkt, AVFormatContext* ofmtCtx, AVStream* stream, int encRate)
        {
            ffmpeg.av_packet_rescale_ts(pkt,
                new AVRational { num = 1, den = encRate },
                stream->time_base);
            pkt->stream_index = stream->index;
            int ret = ffmpeg.av_interleaved_write_frame(ofmtCtx, pkt);
            ffmpeg.av_packet_unref(pkt);
            if (ret < 0) throw CreateException(ret, "写入音频数据失败");
        }

        private void EncodeFrame(AVFrame* frame)
        {
            int ret = ffmpeg.avcodec_send_frame(_encCtx, frame);
            if (ret < 0) throw CreateException(ret, "编码失败");
            DrainEncodedPackets();
        }

        private void WritePcmFrame(AVFrame* frame)
        {
            // WAV has one stream. av_write_frame writes synchronously and borrows the packed frame.
            AVPacket packet = new()
            {
                data = frame->extended_data[0],
                size = checked(frame->nb_samples * _encCtx->block_align),
                pts = frame->pts,
                dts = frame->pts,
                duration = frame->nb_samples,
                pos = -1,
                flags = ffmpeg.AV_PKT_FLAG_KEY,
                stream_index = _outStream->index
            };
            ffmpeg.av_packet_rescale_ts(&packet, new AVRational { num = 1, den = _outRate }, _outStream->time_base);
            int ret = ffmpeg.av_write_frame(_ofmtCtx, &packet);
            ffmpeg.av_packet_unref(&packet);
            if (ret < 0) throw CreateException(ret, "写入 WAV PCM 数据失败");
        }

        /// <summary>每帧送入编码器后立即取空输出包并写入封装器。</summary>
        private void DrainEncodedPackets()
        {
            while (ffmpeg.avcodec_receive_packet(_encCtx, _pkt) >= 0)
            {
                WritePacket(_pkt, _ofmtCtx, _outStream, _outRate);
            }
        }

        private void ReportProgress(double totalSeconds, long samplesWritten, int outRate, ref int lastPercent, bool force = false)
        {
            if (progressEvent == null) return;
            int percent;
            if (force)
                percent = 100; // 收尾必达 100：时长若是码率估算值（DSF 常见），按采样数折算会差 1% 卡在 99
            else if (totalSeconds <= 0)
                percent = lastPercent < 0 ? 0 : lastPercent;
            else
                percent = (int)Math.Clamp(samplesWritten / (double)outRate / totalSeconds * 100, 0, 100);
            if (force || percent != lastPercent)
            {
                lastPercent = percent;
                progressEvent?.Invoke(this, percent);
            }
        }

        private static bool IsDsdFile(string path)
        {
            var ext = Path.GetExtension(path.AsSpan());
            return ext.Equals(".dsf", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".dff", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsFloatFormat(AVSampleFormat fmt)
            => fmt is AVSampleFormat.AV_SAMPLE_FMT_FLT or AVSampleFormat.AV_SAMPLE_FMT_FLTP;

        private static bool IsLossless(AVCodecID id)
            => id is AVCodecID.AV_CODEC_ID_FLAC or AVCodecID.AV_CODEC_ID_ALAC
                or AVCodecID.AV_CODEC_ID_PCM_S16LE or AVCodecID.AV_CODEC_ID_PCM_S24LE
                or AVCodecID.AV_CODEC_ID_PCM_F32LE;

        /// <summary>码率档位映射到 libvorbis 质量档（44.1k 立体声 VBR 参考码率）。</summary>
        private static int VorbisQualityFor(int kbps) => kbps switch
        {
            >= 300 => 9,   // ~320k
            >= 220 => 8,   // ~256k
            >= 170 => 7,   // ~224k
            >= 140 => 5,   // ~160k
            >= 110 => 4,   // ~128k
            _ => 2,        // ~96k
        };

        /// <summary>
        /// 把采样率对齐到编码器支持表中最接近的一档（如 lame 最高 48k、libopus 的五档）；
        /// 编码器未声明则原样返回。
        /// </summary>
        private static int SnapRateToEncoder(AVCodecContext* encCtx, AVCodec* encoder, int rate)
        {
            void* cfg = null;
            int count = 0;
            int ret = ffmpeg.avcodec_get_supported_config(encCtx, encoder,
                AVCodecConfig.AV_CODEC_CONFIG_SAMPLE_RATE, 0, &cfg, &count);
            if (ret < 0 || cfg == null || count <= 0) return rate;
            int* rates = (int*)cfg;
            int best = 0, bestDiff = int.MaxValue;
            for (int i = 0; i < count; i++)
            {
                int diff = Math.Abs(rates[i] - rate);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = rates[i];
                }
            }
            return best != 0 ? best : rate;
        }

        // 优先使用当前布局或同声道数布局；不支持多声道的编码器（如 MP3）
        // 回退到立体声/单声道，由 swresample 实际下混，不能只改输入帧的标签。
        private static void SelectEncoderChannelLayout(AVCodecContext* encCtx, AVCodec* encoder)
        {
            void* config = null;
            int count = 0;
            int ret = ffmpeg.avcodec_get_supported_config(encCtx, encoder,
                AVCodecConfig.AV_CODEC_CONFIG_CHANNEL_LAYOUT, 0, &config, &count);
            if (ret < 0) throw CreateException(ret, "查询编码器声道布局失败");
            if (config == null || count <= 0) return;
            AVChannelLayout* layouts = (AVChannelLayout*)config;
            AVChannelLayout* selected = null;
            int channels = encCtx->ch_layout.nb_channels;
            for (int i = 0; i < count; i++)
            {
                if (ffmpeg.av_channel_layout_compare(&encCtx->ch_layout, &layouts[i]) == 0) return;
                int candidateChannels = layouts[i].nb_channels;
                if (candidateChannels == channels ||
                    (candidateChannels <= Math.Min(2, channels) &&
                     (selected == null || candidateChannels > selected->nb_channels)))
                    selected = &layouts[i];
            }
            if (selected == null) throw new InvalidOperationException($"编码器不支持 {channels} 声道且没有兼容的下混布局");
            ffmpeg.av_channel_layout_uninit(&encCtx->ch_layout);
            ret = ffmpeg.av_channel_layout_copy(&encCtx->ch_layout, selected);
            if (ret < 0) throw CreateException(ret, "设置编码器声道布局失败");
        }

        private static InvalidOperationException CreateException(int errorCode, string message)
        {
            const int BufSize = 512;
            byte* buf = stackalloc byte[BufSize];
            ffmpeg.av_strerror(errorCode, buf, (ulong)BufSize);
            int len = 0;
            while (len < BufSize && buf[len] != 0) len++;
            return new InvalidOperationException($"{message} (FFmpeg 错误 {errorCode}: {Encoding.ASCII.GetString(buf, len)})");
        }

        /// <summary>源位深：优先解码器 bits_per_raw_sample（FLAC/DSD 容器会给出），其次按编码器推断；DSD 恒为 1。</summary>
        private static int DetectBitDepth(AVCodecContext* decCtx, bool isDsd)
        {
            if (isDsd) return 1;
            if (decCtx->bits_per_raw_sample > 0) return decCtx->bits_per_raw_sample;
            return decCtx->codec_id switch
            {
                AVCodecID.AV_CODEC_ID_PCM_S16LE or AVCodecID.AV_CODEC_ID_PCM_S16BE
                    or AVCodecID.AV_CODEC_ID_PCM_U8 => 16,
                AVCodecID.AV_CODEC_ID_PCM_S24LE or AVCodecID.AV_CODEC_ID_PCM_S24BE => 24,
                AVCodecID.AV_CODEC_ID_PCM_S32LE or AVCodecID.AV_CODEC_ID_PCM_S32BE
                    or AVCodecID.AV_CODEC_ID_PCM_F32LE or AVCodecID.AV_CODEC_ID_PCM_F32BE => 32,
                AVCodecID.AV_CODEC_ID_PCM_F64LE or AVCodecID.AV_CODEC_ID_PCM_F64BE => 64,
                _ => 0,
            };
        }

        /// <summary>按旧版 BASS 规则选择封装器/编码器/采样格式与输出采样率。</summary>
        private static void SelectEncoder(string format, int depth, bool isDsd, AVSampleFormat rangedSampleFormat, ref int outRate,
            out string muxerName, out AVCodecID encCodecId, out AVSampleFormat encFmt, out int flacBps)
        {
            flacBps = 0;
            bool ranged = rangedSampleFormat != AVSampleFormat.AV_SAMPLE_FMT_NONE;
            switch (format)
            {
                case "wav":
                    muxerName = "wav";
                    if (ranged)
                    {
                        (encCodecId, encFmt) = rangedSampleFormat switch
                        {
                            AVSampleFormat.AV_SAMPLE_FMT_DBL => (AVCodecID.AV_CODEC_ID_PCM_F64LE, AVSampleFormat.AV_SAMPLE_FMT_DBL),
                            AVSampleFormat.AV_SAMPLE_FMT_FLT => (AVCodecID.AV_CODEC_ID_PCM_F32LE, AVSampleFormat.AV_SAMPLE_FMT_FLT),
                            _ when depth > 24 => (AVCodecID.AV_CODEC_ID_PCM_S32LE, AVSampleFormat.AV_SAMPLE_FMT_S32),
                            _ when depth > 16 => (AVCodecID.AV_CODEC_ID_PCM_S24LE, AVSampleFormat.AV_SAMPLE_FMT_S32),
                            _ => (AVCodecID.AV_CODEC_ID_PCM_S16LE, AVSampleFormat.AV_SAMPLE_FMT_S16)
                        };
                    }
                    else if (depth == 24)
                    {
                        encCodecId = AVCodecID.AV_CODEC_ID_PCM_S24LE;
                        encFmt = AVSampleFormat.AV_SAMPLE_FMT_S32; // pcm_s24le 以 s32 承载（高 24 位有效）
                    }
                    else if ((depth == 0 || depth == 16) && !isDsd)
                    {
                        encCodecId = AVCodecID.AV_CODEC_ID_PCM_S16LE;
                        encFmt = AVSampleFormat.AV_SAMPLE_FMT_S16;
                    }
                    else
                    {
                        encCodecId = AVCodecID.AV_CODEC_ID_PCM_F32LE;
                        encFmt = AVSampleFormat.AV_SAMPLE_FMT_FLT;
                    }
                    return;
                case "flac":
                    muxerName = "flac";
                    encCodecId = AVCodecID.AV_CODEC_ID_FLAC;
                    if (depth >= 24 || isDsd || ranged && depth > 16)
                    {
                        encFmt = AVSampleFormat.AV_SAMPLE_FMT_S32;
                        flacBps = rangedSampleFormat == AVSampleFormat.AV_SAMPLE_FMT_S32 && depth > 24 ? 32 : 24;
                    }
                    else
                    {
                        encFmt = AVSampleFormat.AV_SAMPLE_FMT_S16;
                        flacBps = 16;
                    }
                    return;
                case "mp3":
                    muxerName = "mp3";
                    encCodecId = AVCodecID.AV_CODEC_ID_MP3;
                    encFmt = AVSampleFormat.AV_SAMPLE_FMT_S32P; // libmp3lame 首选格式
                    return;
                case "ogg":
                    muxerName = "ogg";
                    encCodecId = AVCodecID.AV_CODEC_ID_VORBIS;
                    encFmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP; // libvorbis 仅支持 fltp
                    return;
                case "opus":
                    muxerName = "opus";
                    encCodecId = AVCodecID.AV_CODEC_ID_OPUS;
                    encFmt = AVSampleFormat.AV_SAMPLE_FMT_FLT; // libopus 接受 packed fmt
                    // Opus 只工作在 8/12/16/24/48 kHz
                    int best = OpusRates[0];
                    foreach (var r in OpusRates)
                        if (Math.Abs(r - outRate) < Math.Abs(best - outRate)) best = r;
                    outRate = best;
                    return;
                case "aac":
                    // AAC 主流封装为 .m4a（ipod 兼容 muxer）；原生编码器仅支持 FLTP
                    muxerName = "ipod";
                    encCodecId = AVCodecID.AV_CODEC_ID_AAC;
                    encFmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
                    return;
                case "alac":
                    // Apple 无损，封装 .m4a；位深规则与 flac 一致
                    muxerName = "ipod";
                    encCodecId = AVCodecID.AV_CODEC_ID_ALAC;
                    if (depth >= 24 || isDsd || ranged && depth > 16)
                    {
                        encFmt = AVSampleFormat.AV_SAMPLE_FMT_S32P;
                        flacBps = 24;
                    }
                    else
                    {
                        encFmt = AVSampleFormat.AV_SAMPLE_FMT_S16P;
                        flacBps = 16;
                    }
                    return;
                default:
                    throw new InvalidOperationException($"不支持的输出格式: {format}");
            }
        }

        private delegate void WriteAudioFrame(AVFrame* frame);

        /// <summary>
        /// 固定 frame_size 编码器（如 libopus 960 采样）的分帧供料器：
        /// 把任意大小的转换帧切成编码器要求的精确帧长，结尾发送剩余短帧并冲刷。
        /// </summary>
        private sealed unsafe class EncoderFrameFeeder : IDisposable
        {
            private readonly AVCodecContext* _encCtx;
            private readonly WriteAudioFrame _write;
            private readonly AVFrame* _frame;
            private readonly bool _planar;
            private readonly int _bytesPerSample;
            private readonly int _channels;
            private readonly int _capacity;
            private int _filled;
            private long _nextPts;

            public EncoderFrameFeeder(AVCodecContext* encCtx, WriteAudioFrame write)
            {
                _encCtx = encCtx;
                _write = write;
                _capacity = encCtx->frame_size > 0 ? encCtx->frame_size : 0;
                _bytesPerSample = ffmpeg.av_get_bytes_per_sample(encCtx->sample_fmt);
                _channels = encCtx->ch_layout.nb_channels;
                _planar = ffmpeg.av_sample_fmt_is_planar(encCtx->sample_fmt) != 0;

                _frame = ffmpeg.av_frame_alloc();
                _frame->format = (int)encCtx->sample_fmt;
                _frame->sample_rate = encCtx->sample_rate;
                ffmpeg.av_channel_layout_copy(&_frame->ch_layout, &encCtx->ch_layout);
                _frame->nb_samples = _capacity > 0 ? _capacity : 1152;
                if (ffmpeg.av_frame_get_buffer(_frame, 0) < 0)
                    throw new InvalidOperationException("编码帧缓冲分配失败");
            }

            public void Push(AVFrame* src)
            {
                if (_capacity == 0)
                {
                    // 编码器接受任意帧长（lame/vorbis/pcm/flac），直通
                    src->pts = _nextPts;
                    _nextPts += src->nb_samples;
                    _write(src);
                    return;
                }
                int srcOffset = 0;
                while (srcOffset < src->nb_samples)
                {
                    int copy = Math.Min(src->nb_samples - srcOffset, _capacity - _filled);
                    CopySamples(src, srcOffset, _filled, copy);
                    _filled += copy;
                    srcOffset += copy;
                    if (_filled == _capacity)
                    {
                        _frame->nb_samples = _capacity;
                        _frame->pts = _nextPts;
                        _nextPts += _capacity;
                        _write(_frame);
                        ReallocFrame();
                    }
                }
            }

            public void Flush()
            {
                if (_capacity > 0 && _filled > 0)
                {
                    _frame->nb_samples = _filled;
                    _frame->pts = _nextPts;
                    _write(_frame);
                    ReallocFrame();
                }
            }

            private void ReallocFrame()
            {
                ffmpeg.av_frame_unref(_frame);
                _frame->format = (int)_encCtx->sample_fmt;
                _frame->sample_rate = _encCtx->sample_rate;
                ffmpeg.av_channel_layout_copy(&_frame->ch_layout, &_encCtx->ch_layout);
                _frame->nb_samples = _capacity > 0 ? _capacity : 1152;
                if (ffmpeg.av_frame_get_buffer(_frame, 0) < 0)
                    throw new InvalidOperationException("编码帧缓冲分配失败");
                _filled = 0;
            }

            private void CopySamples(AVFrame* src, int srcStart, int dstStart, int count)
            {
                if (_planar)
                {
                    for (int ch = 0; ch < _channels; ch++)
                    {
                        Buffer.MemoryCopy(
                            src->extended_data[ch] + (long)srcStart * _bytesPerSample,
                            _frame->data[(uint)ch] + (long)dstStart * _bytesPerSample,
                            (long)count * _bytesPerSample,
                            (long)count * _bytesPerSample);
                    }
                }
                else
                {
                    Buffer.MemoryCopy(
                        src->extended_data[0] + (long)srcStart * _channels * _bytesPerSample,
                        _frame->data[0] + (long)dstStart * _channels * _bytesPerSample,
                        (long)count * _channels * _bytesPerSample,
                        (long)count * _channels * _bytesPerSample);
                }
            }

            public void Dispose()
            {
                fixed (AVFrame** pp = &_frame)
                {
                    ffmpeg.av_frame_free(pp);
                }
            }
        }
    }
}
