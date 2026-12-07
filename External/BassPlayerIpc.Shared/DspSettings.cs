using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Serialization;

namespace BassPlayerIpc.Shared;

/// <summary>保存 PCM 音效的用户偏好；位流旁路不修改这些偏好。</summary>
public sealed record DspSettings
{
    public const int MinCrossfadeMilliseconds = 300;
    public const int MaxCrossfadeMilliseconds = 3000;
    public const int DefaultCrossfadeMilliseconds = 1000;

    /// <summary>获取或设置 DSP 总开关；默认开启以保留旧版音效偏好。</summary>
    public bool IsEnabled { get; init; } = true;
    /// <summary>获取普通 PCM 重采样策略；默认保持源率。</summary>
    public PcmResampleMode ResampleMode { get; init; }
    /// <summary>获取重采样目标或整数倍上限，单位 Hz。</summary>
    public int ResampleTargetRate { get; init; } = 192000;
    /// <summary>获取是否启用最终 PCM 四倍 True Peak 前瞻保护。</summary>
    public bool TruePeakLimiterEnabled { get; init; }
    /// <summary>响度标准化、压限器采样保护与最终 True Peak 保护共用的上限，单位 dB。</summary>
    public double TruePeakCeilingDb { get; init; } = -1;
    /// <summary>获取整数输出是否使用 TPDF 抖动；默认关闭以保留位透明路径。</summary>
    public bool DitherEnabled { get; init; }
    /// <summary>获取 Crossfeed 低通截止频率，单位 Hz。</summary>
    public double CrossfeedCutoffHz { get; init; } = 700;
    /// <summary>是否启用曲终自动过渡；沿用旧配置和 IPC 的无缝开关。</summary>
    public bool GaplessPlayback { get; init; } = true;
    /// <summary>启用自动过渡时使用的方式。旧偏好仍使用无缝衔接。</summary>
    public TrackTransitionStyle TransitionStyle { get; init; }
    /// <summary>固定交叉淡化时长或智能过渡的时长上限，单位为毫秒。</summary>
    public int CrossfadeMilliseconds { get; init; } = DefaultCrossfadeMilliseconds;

    // Legacy settings files specify whole seconds. New files write only the millisecond property.
    [JsonPropertyName("CrossfadeSeconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyCrossfadeSeconds
    {
        get => null;
        init
        {
            if (value is int seconds) CrossfadeMilliseconds = FromLegacyCrossfadeSeconds(seconds);
        }
    }
    public double PlaybackRate { get; init; } = 1;
    public bool CompressorEnabled { get; init; }
    public double CompressorThresholdDb { get; init; } = -18;
    public double CompressorRatio { get; init; } = 4;
    public double CompressorMakeupDb { get; init; } = 6;
    /// <summary>获取或设置是否按整曲响度应用固定增益。</summary>
    public bool NormalizeLoudness { get; init; }
    /// <summary>获取或设置目标综合响度，单位 LUFS。</summary>
    public double TargetLufs { get; init; } = -12;
    /// <summary>获取或设置 DSP 前置衰减，单位 dB。</summary>
    public double HeadroomDb { get; init; }
    /// <summary>Null reads legacy separate gain controls; new editors use one manual/automatic preamp.</summary>
    public bool? AutoPreamp { get; init; }

    public DspSettings ToUnifiedGain() => AutoPreamp.HasValue ? Sanitize() : (this with
    {
        AutoPreamp = ConvolutionEnabled && CorrectionCurve.UsesCurve(this) && AutoConvolutionHeadroom,
        HeadroomDb = HeadroomDb + (ConvolutionEnabled ? ConvolutionTrimDb : 0),
        ConvolutionTrimDb = 0, AutoConvolutionHeadroom = false
    }).Sanitize();
    /// <summary>获取或设置左右平衡，-1 为左，1 为右。</summary>
    public double Balance { get; init; }
    /// <summary>获取或设置是否互换左右声道。</summary>
    public bool SwapChannels { get; init; }
    /// <summary>获取或设置是否将左右声道平均混合为单声道。</summary>
    public bool Mono { get; init; }
    /// <summary>获取或设置耳机低频交叉馈送强度，0 表示关闭。</summary>
    public double Crossfeed { get; init; }
    /// <summary>获取或设置立体声宽度，1 为原始宽度。</summary>
    public double StereoWidth { get; init; } = 1;

    /// <summary>是否为单声道或双声道 PCM 添加音乐厅混响。</summary>
    public bool ConcertHallEnabled { get; init; }

    public ConvolutionSource ConvolutionSource { get; init; }
    public string CurvePoints { get; init; } = CorrectionCurve.Flat;
    /// <summary>UI-only preset identity, persisted locally and intentionally omitted from audio IPC.</summary>
    public string CurvePresetName { get; init; } = "";
    public bool AutoConvolutionHeadroom { get; init; } = true;
    public bool ConvolutionEnabled { get; init; }
    public string ImpulsePath { get; init; } = "";
    public double ConvolutionTrimDb { get; init; } = -6;

    /// <summary>返回经过有限值和范围校验的设置快照。</summary>
    public DspSettings Sanitize()
    {
        var mode = Enum.IsDefined(ResampleMode) ? ResampleMode : PcmResampleMode.Source;
        int targetRate = PcmResampling.ValidateTarget(ResampleTargetRate);
        double ceiling = Finite(TruePeakCeilingDb, -12, -0.1, -1);
        double cutoff = Finite(CrossfeedCutoffHz, 200, 2000, 700);
        string curve;
        try { curve = CorrectionCurve.Encode(CorrectionCurve.Parse(CurvePoints)); } catch (ArgumentException) { curve = CorrectionCurve.Flat; }
        var source = Enum.IsDefined(ConvolutionSource) ? ConvolutionSource : ConvolutionSource.Automatic;
        double trim = Finite(ConvolutionTrimDb, -24, 0, -6);
        string path = ImpulsePath ?? "";
        if (Encoding.UTF8.GetByteCount(path) > 1024 || path.Contains('\0')) path = "";
        double target = Finite(TargetLufs, -24, -8, -12);
        double headroom = Finite(HeadroomDb, AutoPreamp.HasValue ? -48 : -24, AutoPreamp.HasValue ? 24 : 0, 0);
        double balance = Finite(Balance, -1, 1, 0);
        double crossfeed = Finite(Crossfeed, 0, 0.5, 0);
        double width = Finite(StereoWidth, 0, 1.5, 1);
        double rate = Finite(PlaybackRate, 0.25, 5, 1);
        var transitionStyle = NormalizeTransitionStyle(TransitionStyle);
        int crossfadeMilliseconds = NormalizeCrossfadeMilliseconds(CrossfadeMilliseconds);
        double threshold = Finite(CompressorThresholdDb, -40, -3, -18);
        double ratio = Finite(CompressorRatio, 1, 20, 4);
        double makeup = Finite(CompressorMakeupDb, 0, 18, 6);
        if (ResampleMode == mode && ResampleTargetRate == targetRate && TruePeakCeilingDb == ceiling && CrossfeedCutoffHz == cutoff
            && TargetLufs == target && HeadroomDb == headroom && Balance == balance
            && TransitionStyle == transitionStyle && CrossfadeMilliseconds == crossfadeMilliseconds
            && PlaybackRate == rate && CompressorThresholdDb == threshold && CompressorRatio == ratio && CompressorMakeupDb == makeup
            && Crossfeed == crossfeed && StereoWidth == width && ConvolutionTrimDb == trim && ImpulsePath == path && CurvePoints == curve && ConvolutionSource == source) return this;
        return this with { ResampleMode = mode, ResampleTargetRate = targetRate, TruePeakCeilingDb = ceiling, CrossfeedCutoffHz = cutoff, TargetLufs = target, HeadroomDb = headroom, Balance = balance,
            TransitionStyle = transitionStyle, CrossfadeMilliseconds = crossfadeMilliseconds,
            PlaybackRate = rate, CompressorThresholdDb = threshold, CompressorRatio = ratio, CompressorMakeupDb = makeup,
            Crossfeed = crossfeed, StereoWidth = width, ConvolutionTrimDb = trim, ImpulsePath = path, CurvePoints = curve, ConvolutionSource = source };
    }

    internal static TrackTransitionStyle NormalizeTransitionStyle(TrackTransitionStyle value) =>
        Enum.IsDefined(value) ? value : TrackTransitionStyle.Gapless;

    public static int NormalizeCrossfadeMilliseconds(int value) =>
        Math.Clamp(value, MinCrossfadeMilliseconds, MaxCrossfadeMilliseconds);

    internal static int FromLegacyCrossfadeSeconds(int value) =>
        (int)Math.Clamp((long)value * 1000, MinCrossfadeMilliseconds, MaxCrossfadeMilliseconds);

    private static double Finite(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

/// <summary>兼容本地 PCM 曲目自然结束时的自动过渡方式。</summary>
public enum TrackTransitionStyle
{
    /// <summary>无缝衔接，不重叠曲目。</summary>
    Gapless,
    /// <summary>重叠曲目并按设定时长交叉淡化。</summary>
    Crossfade,
    /// <summary>按曲目关系和边界选择无缝衔接或交叉淡化。</summary>
    Smart
}

/// <summary>标记当前曲目的响度分析状态。</summary>
public enum LoudnessStatus : byte
{
    /// <summary>未启用。</summary>
    Off,
    /// <summary>正在后台分析。</summary>
    Analyzing,
    /// <summary>已应用固定增益。</summary>
    Applied,
    /// <summary>为保留动态和峰值余量，无法达到目标响度。</summary>
    PeakLimited,
    /// <summary>格式、声道布局或内容不支持分析。</summary>
    Unavailable,
    /// <summary>分析失败，保留未知源的安全增益策略。</summary>
    Failed
}

/// <summary>提供播放端当前实际的 PCM/位流及音效状态。</summary>
public readonly record struct DspState(byte RenderKind, bool EqualizerActive, int Channels,
    LoudnessStatus Loudness, double GainDb, double IntegratedLufs, bool IsEnabled = true, ConvolutionStatus Convolution = ConvolutionStatus.Off, int SampleRate = 0, string OutputDeviceId = "", long OutputGeneration = 0,
    AtmosPlaybackStatus AtmosStatus = AtmosPlaybackStatus.Off, AtmosFailure AtmosReason = AtmosFailure.None,
    long AtmosFailureSequence = 0, AtmosFailure LastAtmosFailure = AtmosFailure.None,
    bool AtmosFailureStopped = false, ActualOutputMode ActualOutput = ActualOutputMode.None,
    SurroundPlaybackStatus SurroundStatus = SurroundPlaybackStatus.Off, long SurroundFailureSequence = 0, bool SurroundFailureStopped = false, bool CanChangePlaybackRate = true)
{
    public ConfirmedAudioOutput? ConfirmedOutput { get; init; }
}

/// <summary>提供版本化 DSP 协议；独立命令保持旧设置和 EQ 载荷兼容。</summary>
public static class DspProtocol
{
    /// <summary>设置载荷字节数。</summary>
    public const int SettingsSize = SettingsV9Size + 1;
    internal const int SettingsV9Size = SettingsV7Size + 3;
    internal const int SettingsV7Size = 1654;
    internal const int SettingsV8Size = SettingsV7Size + 2;
    /// <summary>状态载荷字节数。</summary>
    private const int StateV9Size = 320;
    private const int DeviceNameSize = 512;
    private const int DeviceNameOffset = 346;
    public const int StateSize = DeviceNameOffset + DeviceNameSize;

    public static bool IsStateSize(int length) => length is 24 or 25 or 26 or 30 or 288 or 296 or 309 or 319 or StateV9Size or StateSize;

    /// <summary>写入 DSP 设置。</summary>
    public static void WriteSettings(Span<byte> data, DspSettings settings)
    {
        data[..SettingsSize].Clear();
        data[0] = 10;
        data[SettingsV9Size] = settings.ConcertHallEnabled ? (byte)1 : (byte)0;
        data[SettingsV7Size] = (byte)DspSettings.NormalizeTransitionStyle(settings.TransitionStyle);
        BinaryPrimitives.WriteUInt16LittleEndian(data[(SettingsV7Size + 1)..],
            (ushort)DspSettings.NormalizeCrossfadeMilliseconds(settings.CrossfadeMilliseconds));
        data[1630] = (byte)settings.ResampleMode;
        data[1631] = settings.TruePeakLimiterEnabled ? (byte)1 : (byte)0;
        data[1632] = settings.DitherEnabled ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(data[1634..], settings.ResampleTargetRate);
        BinaryPrimitives.WriteDoubleLittleEndian(data[1638..], settings.TruePeakCeilingDb);
        BinaryPrimitives.WriteDoubleLittleEndian(data[1646..], settings.CrossfeedCutoffHz);
        data[1596] = settings.GaplessPlayback ? (byte)1 : (byte)0;
        data[1597] = settings.CompressorEnabled ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteDoubleLittleEndian(data[1598..], settings.PlaybackRate);
        BinaryPrimitives.WriteDoubleLittleEndian(data[1606..], settings.CompressorThresholdDb);
        BinaryPrimitives.WriteDoubleLittleEndian(data[1614..], settings.CompressorRatio);
        BinaryPrimitives.WriteDoubleLittleEndian(data[1622..], settings.CompressorMakeupDb);
        data[1595] = settings.AutoPreamp switch { true => 2, false => 1, null => 0 };
        data[1] = settings.NormalizeLoudness ? (byte)1 : (byte)0;
        data[2] = settings.SwapChannels ? (byte)1 : (byte)0;
        data[3] = settings.Mono ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteDoubleLittleEndian(data[4..], settings.TargetLufs);
        BinaryPrimitives.WriteDoubleLittleEndian(data[12..], settings.HeadroomDb);
        BinaryPrimitives.WriteDoubleLittleEndian(data[20..], settings.Balance);
        BinaryPrimitives.WriteDoubleLittleEndian(data[28..], settings.Crossfeed);
        BinaryPrimitives.WriteDoubleLittleEndian(data[36..], settings.StereoWidth);
        data[44] = settings.IsEnabled ? (byte)1 : (byte)0;
        data[45] = settings.ConvolutionEnabled ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteDoubleLittleEndian(data[46..], settings.ConvolutionTrimDb);
        int length = Encoding.UTF8.GetBytes(settings.ImpulsePath, data.Slice(56, 1024));
        BinaryPrimitives.WriteUInt16LittleEndian(data[54..], (ushort)length);
        data[1080] = (byte)settings.ConvolutionSource;
        data[1081] = settings.AutoConvolutionHeadroom ? (byte)1 : (byte)0;
        var points = CorrectionCurve.Parse(settings.CurvePoints);
        data[1082] = (byte)points.Length;
        for (int i = 0; i < points.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(data[(1083 + i * 16)..], points[i].Frequency);
            BinaryPrimitives.WriteDoubleLittleEndian(data[(1091 + i * 16)..], points[i].GainDb);
        }
    }

    /// <summary>读取并校验 DSP 设置。</summary>
    public static DspSettings ReadSettings(ReadOnlySpan<byte> data)
    {
        bool legacy = data.Length == 44 && data[0] == 1;
        bool v2 = data.Length == 45 && data[0] == 2;
        bool v3 = data.Length == 1080 && data[0] == 3;
        bool v10 = data.Length == SettingsSize && data[0] == 10;
        if (v10 && data[SettingsV9Size] > 1) throw new ArgumentException("Invalid concert hall flag.");
        bool v9 = (data.Length == SettingsV9Size && data[0] == 9) || v10;
        bool v8 = data.Length == SettingsV8Size && data[0] == 8 || v9;
        bool v7 = (data.Length == SettingsV7Size && data[0] == 7) || v8;
        if (v7 && (!Enum.IsDefined((PcmResampleMode)data[1630]) || data[1631] > 1 || data[1632] > 1 || data[1633] != 0))
            throw new ArgumentException("Invalid PCM DSP settings.");
        bool v6 = (data.Length == 1630 && data[0] == 6) || v7;
        if (v6 && (data[1596] > 1 || data[1597] > 1)) throw new ArgumentException("Invalid playback effects flags.");
        bool v5 = (data.Length == 1596 && data[0] == 5) || v6;
        bool v4 = (data.Length == 1595 && data[0] == 4) || v5;
        if (v5 && data[1595] > 2) throw new ArgumentException("Invalid preamp mode.");
        bool convolution = v3 || v4;
        if ((!legacy && ((!v2 && !v3 && !v4) || data[44] > 1))
            || data[1] > 1 || data[2] > 1 || data[3] > 1)
            throw new ArgumentException("Invalid DSP settings payload.");
        if (convolution && (data[45] > 1 || BinaryPrimitives.ReadUInt16LittleEndian(data[54..]) > 1024))
            throw new ArgumentException("Invalid convolution settings.");
        string curve = CorrectionCurve.Flat;
        if (v4)
        {
            if (data[1080] > 2 || data[1081] > 1 || data[1082] is < 2 or > 32) throw new ArgumentException("Invalid curve payload.");
            var points = new CurvePoint[data[1082]];
            for (int i = 0; i < points.Length; i++) points[i] = new(
                BinaryPrimitives.ReadDoubleLittleEndian(data[(1083 + i * 16)..]),
                BinaryPrimitives.ReadDoubleLittleEndian(data[(1091 + i * 16)..]));
            curve = CorrectionCurve.Encode(points);
            CorrectionCurve.Parse(curve);
        }
        return new DspSettings
        {
            ResampleMode = v7 ? (PcmResampleMode)data[1630] : PcmResampleMode.Source,
            ResampleTargetRate = v7 ? BinaryPrimitives.ReadInt32LittleEndian(data[1634..]) : 192000,
            TruePeakLimiterEnabled = v7 && data[1631] != 0,
            DitherEnabled = v7 && data[1632] != 0,
            TruePeakCeilingDb = v7 ? BinaryPrimitives.ReadDoubleLittleEndian(data[1638..]) : -1,
            CrossfeedCutoffHz = v7 ? BinaryPrimitives.ReadDoubleLittleEndian(data[1646..]) : 700,
            GaplessPlayback = !v6 || data[1596] != 0,
            TransitionStyle = v8 ? (TrackTransitionStyle)data[SettingsV7Size] : TrackTransitionStyle.Gapless,
            CrossfadeMilliseconds = v9 ? BinaryPrimitives.ReadUInt16LittleEndian(data[(SettingsV7Size + 1)..])
                : v8 ? DspSettings.FromLegacyCrossfadeSeconds(data[SettingsV7Size + 1]) : DspSettings.DefaultCrossfadeMilliseconds,
            ConcertHallEnabled = v10 && data[SettingsV9Size] != 0,
            CompressorEnabled = v6 && data[1597] != 0,
            PlaybackRate = v6 ? BinaryPrimitives.ReadDoubleLittleEndian(data[1598..]) : 1,
            CompressorThresholdDb = v6 ? BinaryPrimitives.ReadDoubleLittleEndian(data[1606..]) : -18,
            CompressorRatio = v6 ? BinaryPrimitives.ReadDoubleLittleEndian(data[1614..]) : 4,
            CompressorMakeupDb = v6 ? BinaryPrimitives.ReadDoubleLittleEndian(data[1622..]) : 6,
            AutoPreamp = v5 ? data[1595] switch { 2 => true, 1 => false, _ => (bool?)null } : null,
            ConvolutionSource = v4 ? (ConvolutionSource)data[1080] : ConvolutionSource.Automatic,
            CurvePoints = curve,
            AutoConvolutionHeadroom = !v4 || data[1081] != 0,
            ConvolutionEnabled = convolution && data[45] != 0,
            ConvolutionTrimDb = convolution ? BinaryPrimitives.ReadDoubleLittleEndian(data[46..]) : -6,
            ImpulsePath = convolution ? new UTF8Encoding(false, true).GetString(data.Slice(56, BinaryPrimitives.ReadUInt16LittleEndian(data[54..]))) : "",
            IsEnabled = legacy || data[44] != 0,
            NormalizeLoudness = data[1] != 0, SwapChannels = data[2] != 0, Mono = data[3] != 0,
            TargetLufs = BinaryPrimitives.ReadDoubleLittleEndian(data[4..]),
            HeadroomDb = BinaryPrimitives.ReadDoubleLittleEndian(data[12..]),
            Balance = BinaryPrimitives.ReadDoubleLittleEndian(data[20..]),
            Crossfeed = BinaryPrimitives.ReadDoubleLittleEndian(data[28..]),
            StereoWidth = BinaryPrimitives.ReadDoubleLittleEndian(data[36..])
        }.Sanitize();
    }

    /// <summary>写入播放端状态。</summary>
    public static void WriteState(Span<byte> data, DspState state)
    {
        data[0] = state.RenderKind;
        data[1] = state.EqualizerActive ? (byte)1 : (byte)0;
        data[2] = (byte)state.Loudness;
        data[3] = 10;
        data.Slice(StateV9Size, StateSize - StateV9Size).Clear();
        if (state.ConfirmedOutput is { } output)
        {
            data[320] = (byte)output.Transport;
            data[321] = output.ExclusivePush ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt32LittleEndian(data[324..], output.DsdBitRate);
            WriteOutputFormat(data[328..], output.Stream);
            WriteOutputFormat(data[337..], output.SharedMix);
            ReadOnlySpan<char> name = output.DeviceName.AsSpan();
            Span<byte> encodedName = data.Slice(DeviceNameOffset, DeviceNameSize);
            int length;
            if (Encoding.UTF8.GetByteCount(name) <= encodedName.Length)
                length = Encoding.UTF8.GetBytes(name, encodedName);
            else
                Encoding.UTF8.GetEncoder().Convert(name, encodedName, true, out _, out length, out _);
            BinaryPrimitives.WriteUInt16LittleEndian(data[322..], (ushort)length);
        }
        data[319] = state.CanChangePlaybackRate ? (byte)1 : (byte)0;
        data[309] = (byte)state.SurroundStatus;
        BinaryPrimitives.WriteInt64LittleEndian(data[310..], state.SurroundFailureSequence);
        data[318] = state.SurroundFailureStopped ? (byte)1 : (byte)0;
        data[296] = (byte)state.AtmosStatus;
        data[297] = (byte)state.AtmosReason;
        BinaryPrimitives.WriteInt64LittleEndian(data[298..], state.AtmosFailureSequence);
        data[306] = (byte)state.LastAtmosFailure;
        data[307] = state.AtmosFailureStopped ? (byte)1 : (byte)0;
        data[308] = (byte)state.ActualOutput;
        BinaryPrimitives.WriteInt64LittleEndian(data[288..], state.OutputGeneration);
        data.Slice(30, 258).Clear();
        int deviceLength = Encoding.UTF8.GetBytes(state.OutputDeviceId ?? "", data.Slice(32, 256));
        BinaryPrimitives.WriteUInt16LittleEndian(data[30..], (ushort)deviceLength);
        BinaryPrimitives.WriteInt32LittleEndian(data[4..], state.Channels);
        BinaryPrimitives.WriteDoubleLittleEndian(data[8..], state.GainDb);
        BinaryPrimitives.WriteDoubleLittleEndian(data[16..], state.IntegratedLufs);
        data[24] = state.IsEnabled ? (byte)1 : (byte)0;
        data[25] = (byte)state.Convolution;
        BinaryPrimitives.WriteInt32LittleEndian(data[26..], state.SampleRate);
    }

    /// <summary>读取播放端状态。</summary>
    public static DspState ReadState(ReadOnlySpan<byte> data)
    {
        if (!IsStateSize(data.Length)) throw new ArgumentException("Invalid DSP state size.");
        bool legacy = data.Length == 24 && data[3] == 1;
        bool v2 = data.Length == 25 && data[3] == 2;
        bool v3 = data.Length == 26 && data[3] == 3;
        bool v10 = data.Length == StateSize && data[3] == 10;
        bool v9 = (data.Length == StateV9Size && data[3] == 9) || v10;
        if (v9 && data[319] > 1) throw new ArgumentException("Invalid playback rate capability.");
        bool v8 = (data.Length == 319 && data[3] == 8) || v9;
        if (v8 && (data[309] > (byte)SurroundPlaybackStatus.Stopped || data[318] > 1)) throw new ArgumentException("Invalid surround state.");
        bool v7 = (data.Length == 309 && data[3] == 7) || v8;
        if (v7 && (data[296] > (byte)AtmosPlaybackStatus.Stopped || data[297] > (byte)AtmosFailure.SelectDevice
            || data[306] > (byte)AtmosFailure.SelectDevice || data[307] > 1 || data[308] > (byte)ActualOutputMode.Asio))
            throw new ArgumentException("Invalid Atmos state.");
        bool v6 = (data.Length == 296 && data[3] == 6) || v7;
        bool v5 = (data.Length == 288 && data[3] == 5) || v6;
        bool v4 = (data.Length == 30 && data[3] == 4) || v5;
        if (v5 && BinaryPrimitives.ReadUInt16LittleEndian(data[30..]) > 256)
            throw new ArgumentException("Invalid output device ID.");
        if ((!legacy && ((!v2 && !v3 && !v4) || data[24] > 1)) || ((v3 || v4) && data[25] > (byte)ConvolutionStatus.Unsupported))
            throw new ArgumentException("Invalid DSP state payload.");
        return new DspState(data[0], data[1] != 0, BinaryPrimitives.ReadInt32LittleEndian(data[4..]),
            (LoudnessStatus)data[2], BinaryPrimitives.ReadDoubleLittleEndian(data[8..]),
            BinaryPrimitives.ReadDoubleLittleEndian(data[16..]), legacy || data[24] != 0, v3 || v4 ? (ConvolutionStatus)data[25] : ConvolutionStatus.Off,
            v4 ? BinaryPrimitives.ReadInt32LittleEndian(data[26..]) : 0,
            v5 ? new UTF8Encoding(false, true).GetString(data.Slice(32, BinaryPrimitives.ReadUInt16LittleEndian(data[30..]))) : "",
            v6 ? BinaryPrimitives.ReadInt64LittleEndian(data[288..]) : 0,
            v7 ? (AtmosPlaybackStatus)data[296] : AtmosPlaybackStatus.Off,
            v7 ? (AtmosFailure)data[297] : AtmosFailure.None,
            v7 ? BinaryPrimitives.ReadInt64LittleEndian(data[298..]) : 0,
            v7 ? (AtmosFailure)data[306] : AtmosFailure.None,
            v7 && data[307] != 0,
            v7 ? (ActualOutputMode)data[308] : ActualOutputMode.None,
            v8 ? (SurroundPlaybackStatus)data[309] : SurroundPlaybackStatus.Off,
            v8 ? BinaryPrimitives.ReadInt64LittleEndian(data[310..]) : 0, v8 && data[318] != 0, !v9 || data[319] != 0)
        {
            ConfirmedOutput = v10 ? ReadConfirmedOutput(data) : null
        };
    }

    private static ConfirmedAudioOutput? ReadConfirmedOutput(ReadOnlySpan<byte> data)
    {
        var transport = (OutputTransport)data[320];
        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(data[322..]);
        var dsdRate = BinaryPrimitives.ReadInt32LittleEndian(data[324..]);
        if (transport > OutputTransport.Eac3 || data[321] > 1 || nameLength > DeviceNameSize || dsdRate < 0)
            throw new ArgumentException("Invalid audio output details.");
        if (transport == OutputTransport.None) return null;
        var name = nameLength == 0 ? null : new UTF8Encoding(false, true).GetString(data.Slice(DeviceNameOffset, nameLength));
        return new(name, transport, ReadOutputFormat(data[328..]), ReadOutputFormat(data[337..]), dsdRate, data[321] != 0);
    }

    private static void WriteOutputFormat(Span<byte> data, OutputStreamFormat format)
    {
        BinaryPrimitives.WriteInt32LittleEndian(data, format.SampleRate);
        BinaryPrimitives.WriteUInt16LittleEndian(data[4..], format.Channels);
        data[6] = format.ValidBits;
        data[7] = format.ContainerBits;
        data[8] = (byte)format.Encoding;
    }

    private static OutputStreamFormat ReadOutputFormat(ReadOnlySpan<byte> data)
    {
        var rate = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (rate < 0 || data[6] > data[7] || data[8] > (byte)OutputSampleEncoding.Float)
            throw new ArgumentException("Invalid audio stream format.");
        return new(rate, BinaryPrimitives.ReadUInt16LittleEndian(data[4..]), data[6], data[7], (OutputSampleEncoding)data[8]);
    }
}
