#!/usr/bin/env python3
"""Packs a folder of SQF and config into an uncompressed Arma 3 PBO.

    python3 pack_pbo.py <source_dir> <output.pbo> --prefix PREFIX

Files are sorted and every entry gets the same timestamp ($SOURCE_DATE_EPOCH, else 0), so the same source always
gives the same bytes. Format: https://community.bistudio.com/wiki/PBO_File_Format
"""
import argparse
import hashlib
import os
import struct
from pathlib import Path


def entry(name: str, kind: int = 0, stamp: int = 0, size: int = 0) -> bytes:
    return name.encode("ascii") + b"\0" + struct.pack("<5I", kind, 0, 0, stamp, size)


def pack(source: Path, prefix: str, stamp: int) -> bytes:
    files = sorted((str(p.relative_to(source)).replace("/", "\\"), p.read_bytes()) for p in source.rglob("*") if p.is_file())
    if not any(name == "config.cpp" for name, _ in files):
        raise SystemExit(f"{source} has no config.cpp")
    out = entry("", 0x56657273) + b"prefix\0" + prefix.encode("ascii") + b"\0\0"
    out += b"".join(entry(name, stamp=stamp, size=len(data)) for name, data in files) + entry("")
    out += b"".join(data for _, data in files)
    return out + b"\0" + hashlib.sha1(out).digest()


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("source", type=Path)
    ap.add_argument("output", type=Path)
    ap.add_argument("--prefix", required=True)
    a = ap.parse_args()
    a.output.parent.mkdir(parents=True, exist_ok=True)
    a.output.write_bytes(pack(a.source, a.prefix, int(os.environ.get("SOURCE_DATE_EPOCH") or 0)))


if __name__ == "__main__":
    main()
