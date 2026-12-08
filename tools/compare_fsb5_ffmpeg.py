"""Compare owned FSB5 audio against FFmpeg's native Vorbis decoder."""
import argparse
import array
import ctypes as ct
from ctypes.util import find_library
import json
import mmap
from pathlib import Path
import re
import struct
import subprocess
import sys
import zlib

from qualify_fsb5 import AudioInfo, banks, memory_pointer


class Packet(ct.Structure):
    _fields_ = [("packet", ct.c_char_p), ("bytes", ct.c_long), ("bos", ct.c_long),
                ("eos", ct.c_long), ("granule", ct.c_int64), ("number", ct.c_int64)]


class VorbisInfo(ct.Structure):
    _fields_ = [("version", ct.c_int), ("channels", ct.c_int), ("rate", ct.c_long),
                ("bitrate_upper", ct.c_long), ("bitrate_nominal", ct.c_long),
                ("bitrate_lower", ct.c_long), ("bitrate_window", ct.c_long),
                ("codec_setup", ct.c_void_p)]


class VorbisComment(ct.Structure):
    _fields_ = [("comments", ct.c_void_p), ("lengths", ct.c_void_p),
                ("count", ct.c_int), ("vendor", ct.c_void_p)]


def setup_packets(path):
    for key, body in re.findall(r"vcb_([a-f0-9]{8})\[\]\s*=\s*\{([^}]+)\}", path.read_text()):
        packet = bytes(int(v, 16) for v in re.findall(r"0x([0-9a-f]{2})", body))
        identifier = int(key, 16)
        if zlib.crc32(packet) != identifier:
            raise ValueError(f"Setup packet CRC mismatch for {key}")
        yield identifier, packet


def granules(headers, packets, expected_frames):
    library = find_library("vorbis")
    if not library:
        raise ValueError("Install the host libvorbis library to read packet window sizes")
    codec = ct.CDLL(library)
    info, comment = VorbisInfo(), VorbisComment()
    codec.vorbis_synthesis_headerin.argtypes = [ct.POINTER(VorbisInfo), ct.POINTER(VorbisComment), ct.POINTER(Packet)]
    codec.vorbis_packet_blocksize.argtypes = [ct.POINTER(VorbisInfo), ct.POINTER(Packet)]
    codec.vorbis_packet_blocksize.restype = ct.c_long
    codec.vorbis_info_init(ct.byref(info))
    codec.vorbis_comment_init(ct.byref(comment))
    try:
        for index, data in enumerate(headers):
            packet = Packet(data, len(data), index == 0, 0, 0, index)
            if codec.vorbis_synthesis_headerin(ct.byref(info), ct.byref(comment), ct.byref(packet)):
                raise ValueError("Vorbis header rejected")
        previous = None
        position = 0
        for index, data in enumerate(packets):
            packet = Packet(data, len(data), 0, 0, -1, index + 3)
            block = codec.vorbis_packet_blocksize(ct.byref(info), ct.byref(packet))
            if block <= 0:
                raise ValueError("Invalid Vorbis packet window")
            if previous is not None:
                position += (previous + block) // 4
            previous = block
            final = index == len(packets) - 1
            if final and position < expected_frames:
                raise ValueError("Packets contain fewer samples than the FSB declares")
            yield min(position, expected_frames)
    finally:
        codec.vorbis_comment_clear(ct.byref(comment))
        codec.vorbis_info_clear(ct.byref(info))


def ogg_crc_table():
    table = []
    for byte in range(256):
        crc = byte << 24
        for _ in range(8):
            crc = ((crc << 1) ^ (0x04C11DB7 if crc & 0x80000000 else 0)) & 0xFFFFFFFF
        table.append(crc)
    return table


OGG_CRC = ogg_crc_table()


def append_ogg_packet(ogg, packet, sequence, flags, position):
    """Append complete pages, preserving a terminating lace for exact multiples of 255."""
    cursor = 0
    first = True
    while True:
        count, remainder = divmod(len(packet) - cursor, 255)
        final = count < 255
        laces = bytes([255] * count + [remainder]) if final else bytes([255] * 255)
        length = sum(laces)
        page_flags = (flags & 2 if first else 1) | (flags & 4 if final else 0)
        page = bytearray(struct.pack("<4sBBqIIIB", b"OggS", 0, page_flags, position if final else -1,
                                     1, sequence, 0, len(laces)))
        page.extend(laces)
        page.extend(packet[cursor:cursor + length])
        crc = 0
        for byte in page:
            crc = ((crc << 8) & 0xFFFFFFFF) ^ OGG_CRC[(crc >> 24) ^ byte]
        struct.pack_into("<I", page, 22, crc)
        ogg.extend(page)
        cursor += length
        sequence += 1
        if final:
            return sequence
        first = False


def compare(library, resource, codebooks, all_banks):
    native = ct.CDLL(str(library.resolve()))
    sink_type = ct.CFUNCTYPE(ct.c_int, ct.c_void_p, ct.c_size_t, ct.c_void_p)
    decode = native.tml_decode_fsb5_memory
    decode.argtypes = [ct.c_void_p, ct.c_size_t, ct.POINTER(AudioInfo), sink_type, ct.c_void_p]
    decode.restype = ct.c_int
    compared = set()
    rows = []
    with resource.open("rb") as handle, mmap.mmap(handle.fileno(), 0, access=mmap.ACCESS_COPY) as source:
        for index, (start, size) in enumerate(banks(source)):
            sample_headers, names = struct.unpack_from("<II", source, start + 12)
            cursor, key = start + 68, None
            while cursor < start + 60 + sample_headers:
                tag, = struct.unpack_from("<I", source, cursor)
                if tag >> 25 == 11:
                    key, = struct.unpack_from("<I", source, cursor + 4)
                cursor += 4 + ((tag >> 1) & 0xFFFFFF)
                if not tag & 1:
                    break
            if not all_banks and key in compared:
                continue
            setup = codebooks[key]
            compared.add(key)
            pcm = bytearray()

            @sink_type
            def collect(pointer, size_bytes, _context):
                pcm.extend(ct.string_at(pointer, size_bytes))
                return 0

            info = AudioInfo()
            with memory_pointer(source, start) as pointer:
                if decode(pointer, size, ct.byref(info), collect, None) != 0:
                    raise ValueError(f"Native decode failed for bank {index}")
            headers = [
                b"\x01vorbis" + struct.pack("<IBIiiiBB", 0, info.channels, info.rate, 0, 0, 0, 0xB8, 1),
                b"\x03vorbis" + struct.pack("<II", 0, 0) + b"\x01",
                setup,
            ]
            packets = []
            cursor = start + 60 + sample_headers + names
            while cursor + 2 <= start + size:
                size_bytes, = struct.unpack_from("<H", source, cursor)
                cursor += 2
                if size_bytes in (0, 65535):
                    break
                packets.append(source[cursor:cursor + size_bytes])
                cursor += size_bytes
            ogg = bytearray()
            sequence = 0
            for i, packet in enumerate(headers):
                sequence = append_ogg_packet(ogg, packet, sequence, 2 if i == 0 else 0, 0)
            for i, (packet, position) in enumerate(zip(packets, granules(headers, packets, info.frames))):
                final = i == len(packets) - 1
                sequence = append_ogg_packet(ogg, packet, sequence, 4 if final else 0, info.frames if final else position)
            result = subprocess.run(
                ["ffmpeg", "-hide_banner", "-loglevel", "error", "-xerror", "-c:a", "vorbis",
                 "-f", "ogg", "-i", "pipe:0", "-f", "s16le", "pipe:1"],
                input=ogg, check=True, capture_output=True)
            a, b = array.array("h", pcm), array.array("h", result.stdout)
            length = info.frames * info.channels
            max_error = max(abs(x - y) for x, y in zip(a, b))
            rows.append({"bank": index, "setupId": f"{key:08x}", "frames": info.frames,
                         "referenceFrames": len(b) // info.channels, "maxPcm16Difference": max_error,
                         "pass": len(a) == len(b) == length and max_error <= 2})
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("library", type=Path)
    parser.add_argument("resource", type=Path)
    parser.add_argument("codebook_header", type=Path)
    parser.add_argument("--all", action="store_true", help="Compare every bank rather than one per setup ID")
    args = parser.parse_args()
    rows = compare(args.library, args.resource, dict(setup_packets(args.codebook_header)), args.all)
    print(json.dumps(rows, indent=2))
    return int(not rows or not all(row["pass"] for row in rows))


if __name__ == "__main__":
    sys.exit(main())
