"""Generate DTS extension regression fixtures from synthetic signals only."""

import argparse
import binascii
from pathlib import Path
import struct
import subprocess
from tempfile import TemporaryDirectory


def bits(*fields):
    """Pack (value, width) pairs as bytes, padding the last byte with zeroes."""
    value = count = 0
    for field, width in fields:
        assert 0 <= field < 1 << width
        value = (value << width) | field
        count += width
    padding = -count % 8
    return (value << padding).to_bytes((count + padding) // 8, "big")


def crc16(data, offset=0):
    return data + binascii.crc_hqx(data[offset:], 0xFFFF).to_bytes(2, "big")


def extension_substream(asset, express=False):
    """Wrap one LBR or XLL asset in an aligned EXSS frame."""
    header_size = 28
    asset += bytes(-len(asset) % 4)
    coding = 2 if express else 1
    descriptor_size = 8 if express else 9
    embedded_stereo = ((0, 1),) if express else ()
    hd_stream_id = () if express else ((0, 3),)
    descriptor = bits(
        (descriptor_size - 1, 9), (0, 3), (0, 3),  # asset 0, no type/language/text
        (15 if express else 23, 5), (12, 4), (2 if express else 1, 8),
        (1, 1), *embedded_stereo,  # direct speaker mapping, no embedded stereo
        (1, 1), (0, 2), (10 if express else 2, 4),
        (0, 3), (0, 2), (coding, 2),  # no remapping, DRC or dialog normalization
        (len(asset) - 1, 14 if express else 16), (0, 1),
        *hd_stream_id,
    )
    assert len(descriptor) == descriptor_size
    # The descriptor starts at a non-byte-aligned offset in the EXSS header.
    body = bits(
        (0x64582025, 32), (0, 8), (0, 2), (0, 1),  # EXSS, user bits, index, short header
        (header_size - 1, 8), (header_size + len(asset) - 1, 16),
        (1, 1), (2, 2), (7 if express else 0, 3), (0, 1),  # 48 kHz reference clock
        (0, 3), (0, 3), (1, 1), (1, 8), (0, 1),  # one presentation, one active asset
        (len(asset) - 1, 16), (int.from_bytes(descriptor, "big"), descriptor_size * 8),
    )
    return crc16(body.ljust(header_size - 2, b"\0"), offset=5) + asset


def express_frame():
    # 48 kHz, stereo + LFE, LBR v8, LFE enabled, 64 kbps.
    init = bytes.fromhex("0a801921020c0a000008") + struct.pack("<BBHH", 0x16, 0, 64000, 64000)
    # LFE predictor starts at 4096. Alternating positive/negative steps keep it audible.
    lfe = bytes.fromhex("100000") + bytes([0x08]) * 32
    chunk = bytes([10, len(lfe)]) + lfe
    # A padding chunk puts enough complete EXSS frames beyond the raw DTS probe's
    # initial 4096-byte skip without lengthening the audio.
    chunk += bytes.fromhex("8101c0") + bytes(448)
    return extension_substream(init + bytes.fromhex("86") + len(chunk).to_bytes(2, "big") + chunk,
                               express=True)


def lossless_frame():
    # Constant-amplitude synthetic square waves. XLL linear residuals are zigzag coded.
    segment = bits((1, 1), (0, 1), (0, 5), (12, 5), *(
        (2 * 2048 if (i // period) % 2 == 0 else 2 * 2048 - 1, 13)
        for period in (16, 32) for i in range(512)
    ))
    navi = crc16(bits((len(segment) - 1, 12)))
    channel_set = crc16(bits(
        (9 - 1, 10), (1, 4), (3, 2),  # two independently coded channels
        (23, 5), (23, 5), (12, 4), (0, 4),  # 24-bit, 48 kHz, no frequency modifier/replacement
        (1, 1), (0, 1), (0, 1), (1, 1), (6, 3),  # primary, L/R speaker mask
        (0, 1), (0, 8), (0, 4),  # no decorrelation or predictors
    ).ljust(7, b"\0"))
    header_size = 14
    frame_size = header_size + len(channel_set) + len(navi) + len(segment)
    frame_size += -frame_size % 4
    header = crc16(bits(
        (0x41A29547, 32), (0, 4), (header_size - 1, 8), (11, 5), (frame_size - 1, 12),
        (0, 4), (0, 4), (9, 4),  # one channel set, one segment, 512 samples
        (11, 5), (0, 2), (0, 1), (2, 5),  # 12-bit segment size, no MSB/LSB split
    ).ljust(header_size - 2, b"\0"), offset=4)
    return extension_substream((header + channel_set + navi + segment).ljust(frame_size, b"\0"))


def embedded_x96(core):
    # The 5.1 Core encode has five full-band channels and one subframe. X96
    # revision 8 starts at subband 32, so count 32 encodes no extra coefficients.
    extension = bits(
        (0x1D95F262, 32), (95, 12), (8, 4), (0, 1),
        *((31, 6),) * 5, (0, 45), (0, 60), (0xFFFF, 16),
    ).ljust(96, b"\0")
    header = int.from_bytes(core[:12], "big")
    for start, width, value in [(46, 14, len(core) + len(extension) - 1), (80, 3, 2), (83, 1, 1)]:
        shift = 96 - start - width
        header = (header & ~(((1 << width) - 1) << shift)) | (value << shift)
    return header.to_bytes(12, "big") + core[12:] + extension


def write_padded_core(ffmpeg, core, frame_size, output):
    """Make one MP4 sample per Core frame, with four leading zeroes per sample."""
    with TemporaryDirectory(dir=output.parent) as directory:
        clean_path = Path(directory) / "core.mp4"
        subprocess.run([
            ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "dts", "-i", "pipe:0",
            "-c:a", "copy", "-strict", "-2", str(clean_path),
        ], input=core, check=True)
        original = clean_path.read_bytes()

    # The single-track file has one mdat before moov and a fixed sample size.
    mdat_type = original.index(b"mdat")
    mdat_size = struct.unpack_from(">I", original, mdat_type - 4)[0]
    payload_start = mdat_type + 4
    payload_end = mdat_type - 4 + mdat_size
    assert original[payload_start:payload_end] == core and len(core) % frame_size == 0
    count = len(core) // frame_size
    prefix = bytearray(original[:payload_start])
    trailer = bytearray(original[payload_end:])
    stsz_type = trailer.index(b"stsz")
    stco_type = trailer.index(b"stco")
    assert struct.unpack_from(">II", trailer, stsz_type + 8) == (frame_size, count)
    padding = bytes(4)
    struct.pack_into(">I", prefix, mdat_type - 4, mdat_size + len(padding) * count)
    struct.pack_into(">I", trailer, stsz_type + 8, frame_size + len(padding))
    chunks = struct.unpack_from(">I", trailer, stco_type + 8)[0]
    for entry in range(stco_type + 12, stco_type + 12 + 4 * chunks, 4):
        offset = struct.unpack_from(">I", trailer, entry)[0]
        index, remainder = divmod(offset - payload_start, frame_size)
        assert remainder == 0 and 0 <= index < count
        struct.pack_into(">I", trailer, entry, offset + len(padding) * index)
    padded = b"".join(padding + core[i:i + frame_size] for i in range(0, len(core), frame_size))
    output.write_bytes(prefix + padded + trailer)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--ffmpeg", default="ffmpeg")
    options = parser.parse_args()
    options.output.mkdir(parents=True, exist_ok=True)
    tones = "|".join(f"0.12*sin(2*PI*{freq}*t)" for freq in (440, 550, 660, 70, 770, 880))
    raw_core = subprocess.check_output([
        options.ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error",
        "-f", "lavfi", "-i", f"aevalsrc={tones}:s=48000:c=5.1(side)",
        "-frames:a", "10", "-c:a", "dca", "-strict", "-2", "-b:a", "768k", "-f", "dts", "pipe:1",
    ])
    core_frame_size = 1024
    assert len(raw_core) == 10 * core_frame_size
    core = [raw_core[i:i + core_frame_size] for i in range(0, len(raw_core), core_frame_size)]
    express = express_frame()
    lossless = lossless_frame()
    fixtures = {
        "dts-express.dts": express * 14,
        "dts-xll.dts": lossless * len(core),
        "dts-core-xll.dts": b"".join(frame + lossless for frame in core),
        "dts-core-x96.dts": b"".join(map(embedded_x96, core)),
        "dts-core.dts": raw_core,
    }
    for name, data in fixtures.items():
        (options.output / name).write_bytes(data)
    write_padded_core(options.ffmpeg, raw_core, core_frame_size, options.output / "dts-core-padded.mp4")


if __name__ == "__main__":
    main()
