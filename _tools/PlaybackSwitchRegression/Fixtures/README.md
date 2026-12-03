`eac3-5.1.m4a` is a generated one-second, 48 kHz E-AC-3 5.1(side) test signal,
not an Atmos/JOC encode. It reproduces the missing E-AC-3 decoder in the bundled
FFmpeg build without including commercial music. Each channel has a distinct tone.

Generation (FFmpeg CLI):

```powershell
ffmpeg -f lavfi -i 'aevalsrc=0.08*sin(2*PI*440*t)|0.08*sin(2*PI*550*t)|0.08*sin(2*PI*660*t)|0.08*sin(2*PI*80*t)|0.08*sin(2*PI*770*t)|0.08*sin(2*PI*880*t):s=48000:d=1:c=5.1(side)' -c:a eac3 -b:a 384k -f mp4 eac3-5.1.m4a
```

`flac-invalid-tail.flac` contains a generated six-second, 44.1 kHz stereo tone
(264,600 valid PCM frames), followed by 64 bytes with values 0 through 63. This
reproduces `AVERROR_INVALIDDATA` after the complete audio has decoded. It guards
natural EOF and seeking after EOF, including DirectSound with fading enabled.

Generate the clean file, then append the bytes in Python:

```powershell
ffmpeg -f lavfi -i 'sine=frequency=440:sample_rate=44100:duration=6' -ac 2 -c:a flac -compression_level 5 -metadata_header_padding 0 -fflags +bitexact -flags:a +bitexact tone.flac
python -c "from pathlib import Path; Path('flac-invalid-tail.flac').write_bytes(Path('tone.flac').read_bytes() + bytes(range(64)))"
```

`dts-cd.wav` contains 31 generated DTS frames in a WAV container tagged as
44.1 kHz, 16-bit stereo PCM. The payload uses the 14-bit little-endian DTS-CD
packing. DTS decoding yields 5.1(side), with one distinct tone per channel.

Generate the source with FFmpeg:

```powershell
ffmpeg -f lavfi -i 'aevalsrc=0.12*sin(2*PI*440*t)|0.12*sin(2*PI*550*t)|0.12*sin(2*PI*660*t)|0.12*sin(2*PI*70*t)|0.12*sin(2*PI*770*t)|0.12*sin(2*PI*880*t):s=44100:d=0.35:c=5.1(side)' -c:a dca -strict -2 -b:a 1234800 -f dts tones.dts
```

Pack each seven-byte big-endian group into four signed 14-bit words stored as
little-endian 16-bit integers. Write the result as stereo PCM using Python:

```python
import wave
from pathlib import Path

source = Path("tones.dts").read_bytes()
assert len(source) == 31 * 1792
payload = bytearray()
for offset in range(0, len(source), 7):
    group = int.from_bytes(source[offset:offset + 7], "big")
    for shift in (42, 28, 14, 0):
        word = (group >> shift) & 0x3FFF
        if word & 0x2000:
            word |= 0xC000
        payload.extend(word.to_bytes(2, "little"))
with wave.open("dts-cd.wav", "wb") as wav:
    wav.setparams((2, 2, 44100, 0, "NONE", "not compressed"))
    wav.writeframes(payload)
```

`generate_dts_extensions.py` creates the raw DTS samples from synthetic signals
with Python 3 and the FFmpeg CLI. The samples contain no third-party audio.

| Fixture | PCM from full FFmpeg | PCM from the Core-only build |
| --- | --- | --- |
| `dts-core.dts` | 48 kHz 5.1(side), 5,120 frames | Same |
| `dts-express.dts` | 48 kHz 2.1, 57,344 frames with a nonzero LFE signal | Rejected |
| `dts-xll.dts` | 48 kHz stereo square waves, 5,120 frames | Rejected |
| `dts-core-xll.dts` | 48 kHz stereo square waves, 5,120 frames | Same samples as `dts-core.dts` |
| `dts-core-x96.dts` | 96 kHz 5.1(side), 10,240 frames | Same samples as `dts-core.dts` |
| `dts-core-padded.mp4` | Same samples as `dts-core.dts` | Same samples as `dts-core.dts` |

The XLL samples contain CRC-protected headers and losslessly coded stereo samples.
The embedded X96 sample signals the 96 kHz synthesis stage with zero additional
high-frequency subband coefficients. The playback regression also wraps the
full Express stream and a single Express frame in PCM-tagged WAVs to verify
that they yield no PCM in the restricted build. Ordinary PCM with a matching
sync word or an invalid EXSS header still decodes as PCM.

The MP4 stores the same Core frames with four zero bytes before each demuxed
sample. It exercises decoder resynchronization after a container has already
split the packets. The native regression also appends a Core frame to an
Express packet to verify that an EXSS sync word stops the Core search.

From the repository root:

```powershell
python _tools/PlaybackSwitchRegression/Fixtures/generate_dts_extensions.py _tools/PlaybackSwitchRegression/Fixtures
```
