"""Decode an owned, contiguous FSB5 resource stream with the project's native library."""
import argparse
import collections
from contextlib import contextmanager
import ctypes as ct
import hashlib
import json
import mmap
import os
from pathlib import Path
import struct
import sys
import time

class AudioInfo(ct.Structure):
    _fields_ = [("channels", ct.c_int32), ("rate", ct.c_int32), ("frames", ct.c_uint32),
                ("loop_start", ct.c_uint32), ("loop_length", ct.c_uint32), ("setup_id", ct.c_uint32)]


def banks(data):
    offset = 0
    while offset < len(data):
        version, count, headers, names, audio, codec = struct.unpack_from("<6I", data, offset + 4)
        size = 60 + headers + names + audio
        if (data[offset:offset + 4] != b"FSB5" or (version, count, codec) != (1, 1, 15)
                or headers < 8 or size > len(data) - offset):
            raise ValueError(f"Invalid bank at stream offset {offset}")
        yield offset, size
        offset += size


def run(library, resource, first_xnb):
    native = ct.CDLL(str(library.resolve()))
    sink_type = ct.CFUNCTYPE(ct.c_int, ct.c_void_p, ct.c_size_t, ct.c_void_p)
    decode = native.tml_decode_fsb5_memory
    decode.argtypes = [ct.c_void_p, ct.c_size_t, ct.POINTER(AudioInfo), sink_type, ct.c_void_p]
    decode.restype = ct.c_int
    results = []
    start = time.monotonic()
    with resource.open("rb") as file, mmap.mmap(file.fileno(), 0, access=mmap.ACCESS_COPY) as data:
        for index, (offset, size) in enumerate(banks(data)):
            digest = hashlib.sha256()
            byte_count = 0

            @sink_type
            def receive(ptr, n, _context):
                nonlocal byte_count
                byte_count += n
                digest.update(ct.string_at(ptr, n))
                return 0

            info = AudioInfo()
            with memory_pointer(data, offset) as source:
                status = decode(source, size, ct.byref(info), receive, None)
                if status == 0 and first_xnb and index == 0:
                    write_xnb(native, source, size, first_xnb, info, digest.hexdigest())
            declared = struct.unpack_from("<Q", data, offset + 60)[0] >> 34
            passed = status == 0 and info.frames == declared and byte_count == info.frames * info.channels * 2
            entry = {"index": index, "offset": offset, "bankBytes": size, "status": "PASS" if passed else "FAIL",
                     "nativeResult": status, "declaredFrames": declared}
            if passed:
                entry.update(channels=info.channels, rate=info.rate, frames=info.frames,
                             setupId=f"{info.setup_id:08x}", loopStart=info.loop_start,
                             loopLength=info.loop_length, pcmSha256=digest.hexdigest())
            results.append(entry)
    return {"schema": 1, "seconds": round(time.monotonic() - start, 3),
            "results": dict(collections.Counter(row["status"] for row in results)),
            "setupIds": dict(collections.Counter(row["setupId"] for row in results if "setupId" in row)),
            "banks": results}



@contextmanager
def memory_pointer(data, offset):
    # ACCESS_COPY provides a stable buffer pointer without modifying the resource.
    marker = ct.c_char.from_buffer(data, offset)
    try:
        yield ct.addressof(marker)
    finally:
        del marker


def write_xnb(native, source, size, path, info, pcm_digest):
    native.tml_fsb5_sound_xnb.argtypes = [ct.c_void_p, ct.c_size_t, ct.c_char_p]
    native.tml_fsb5_sound_xnb.restype = ct.c_int
    if native.tml_fsb5_sound_xnb(source, size, os.fsencode(path)) != 0:
        raise ValueError("The production SoundEffect serializer rejected the first bank")
    with path.open("rb") as xnb:
        assert xnb.read(6) == b"XNBw\x05\x01"
        assert struct.unpack("<I", xnb.read(4))[0] == path.stat().st_size
        assert xnb.read(1) == b"\x01"
        name_length = xnb.read(1)[0]
        assert xnb.read(name_length) == b"Microsoft.Xna.Framework.Content.SoundEffectReader"
        assert xnb.read(6) == b"\0\0\0\0\0\x01"
        fields = struct.unpack("<IHHIIHHHI", xnb.read(26))
        pcm_len = info.frames * info.channels * 2
        assert fields == (18, 1, info.channels, info.rate, info.rate * info.channels * 2,
                          info.channels * 2, 16, 0, pcm_len)
        assert hashlib.sha256(xnb.read(pcm_len)).hexdigest() == pcm_digest
        assert struct.unpack("<III", xnb.read(12)) == (
            info.loop_start, info.loop_length, info.frames * 1000 // info.rate)
        assert not xnb.read(1)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("library", type=Path)
    parser.add_argument("resource", type=Path)
    parser.add_argument("--first-xnb", type=Path)
    args = parser.parse_args()
    report = run(args.library, args.resource, args.first_xnb)
    print(json.dumps(report, indent=2))
    return int(not report["banks"] or bool(report["results"].get("FAIL")))


if __name__ == "__main__":
    sys.exit(main())
