#!/usr/bin/env python3
"""
Verify Android APK native libraries (libonnxruntime.so / libsherpa-onnx-c-api.so),
ELF PT_LOAD p_align metadata, and zipalign status (4-byte strict, 16KB informational).
"""
from __future__ import annotations

import argparse
import os
import shutil
import struct
import subprocess
import sys
import zipfile
from pathlib import Path

ELF_MAGIC = b"\x7fELF"
PT_LOAD = 1
PAGE_16KB = 16384


def get_elf_pt_load_alignments(data: bytes) -> list[int]:
    if len(data) < 52 or data[:4] != ELF_MAGIC:
        raise ValueError("Entry is not a valid ELF binary.")

    ei_class = data[4]
    ei_data = data[5]
    if ei_data != 1:
        raise ValueError(f"Unsupported ELF endianness (ei_data={ei_data}).")

    alignments: list[int] = []
    if ei_class == 2:
        if len(data) < 64:
            raise ValueError("Truncated ELF64 header.")
        e_phoff = struct.unpack_from("<Q", data, 32)[0]
        e_phentsize, e_phnum = struct.unpack_from("<HH", data, 54)
        if e_phentsize < 56:
            raise ValueError(f"Invalid ELF64 phentsize: {e_phentsize}")
        for i in range(e_phnum):
            off = e_phoff + i * e_phentsize
            if off + 56 > len(data):
                raise ValueError("ELF64 program header out of bounds.")
            p_type = struct.unpack_from("<I", data, off)[0]
            if p_type == PT_LOAD:
                p_align = struct.unpack_from("<Q", data, off + 48)[0]
                alignments.append(p_align)
    elif ei_class == 1:
        e_phoff = struct.unpack_from("<I", data, 28)[0]
        e_phentsize, e_phnum = struct.unpack_from("<HH", data, 42)
        if e_phentsize < 32:
            raise ValueError(f"Invalid ELF32 phentsize: {e_phentsize}")
        for i in range(e_phnum):
            off = e_phoff + i * e_phentsize
            if off + 32 > len(data):
                raise ValueError("ELF32 program header out of bounds.")
            p_type = struct.unpack_from("<I", data, off)[0]
            if p_type == PT_LOAD:
                p_align = struct.unpack_from("<I", data, off + 28)[0]
                alignments.append(p_align)
    else:
        raise ValueError(f"Unsupported ELF class: {ei_class}")

    return alignments


def resolve_zipalign(explicit: str | None) -> str | None:
    if explicit:
        p = Path(explicit)
        if not p.is_file():
            raise FileNotFoundError(f"Specified zipalign executable not found: {explicit}")
        return str(p)

    found = shutil.which("zipalign")
    if found:
        return found

    sdk_roots = [os.environ.get("ANDROID_SDK_ROOT"), os.environ.get("ANDROID_HOME")]
    for root in sdk_roots:
        if not root:
            continue
        build_tools = Path(root) / "build-tools"
        if not build_tools.is_dir():
            continue
        for version_dir in sorted(build_tools.iterdir(), key=lambda d: d.name, reverse=True):
            if not version_dir.is_dir():
                continue
            for name in ("zipalign", "zipalign.exe"):
                candidate = version_dir / name
                if candidate.is_file():
                    return str(candidate)
    return None


def check_apk(apk_path: Path, abi: str, zipalign_exe: str | None) -> None:
    if not apk_path.is_file():
        raise FileNotFoundError(f"Packaged APK missing: {apk_path}")

    required_libs = [
        f"lib/{abi}/libonnxruntime.so",
        f"lib/{abi}/libsherpa-onnx-c-api.so",
    ]

    with zipfile.ZipFile(apk_path, "r") as zf:
        for entry_path in required_libs:
            try:
                info = zf.getinfo(entry_path)
            except KeyError as exc:
                raise RuntimeError(f"Required native library missing from {apk_path}: {entry_path}") from exc

            data = zf.read(info)
            aligns = get_elf_pt_load_alignments(data)
            if not aligns:
                raise RuntimeError(f"No PT_LOAD program headers found in {entry_path}")

            min_align = min(aligns)
            unique_aligns = ", ".join(f"0x{a:X} ({a}B)" for a in sorted(set(aligns)))
            is_16kb = min_align >= PAGE_16KB and (min_align % PAGE_16KB == 0)
            stored = info.compress_type == zipfile.ZIP_STORED and info.compress_size == info.file_size
            page_status = "16KB-aligned" if is_16kb else "4KB-upstream"
            store_mode = "stored" if stored else "compressed"
            size_mb = info.file_size / (1024 * 1024)
            print(
                f"  [OK] {entry_path}  size={size_mb:.2f} MB  "
                f"PT_LOAD p_align=[{unique_aligns}]  elf={page_status}  zip={store_mode}"
            )

    if zipalign_exe:
        res16 = subprocess.run(
            [zipalign_exe, "-c", "-P", "16", "4", str(apk_path)],
            capture_output=True,
            text=True,
        )
        if res16.returncode == 0:
            print("  [OK] zipalign -c -P 16 4: PASS")
        else:
            res4 = subprocess.run(
                [zipalign_exe, "-c", "4", str(apk_path)],
                capture_output=True,
                text=True,
            )
            if res4.returncode != 0:
                detail = (res4.stderr or res4.stdout or "").strip()
                raise RuntimeError(
                    f"zipalign -c 4 failed on {apk_path} (exit {res4.returncode})"
                    + (f": {detail}" if detail else "")
                )
            print(
                f"  [INFO] zipalign -c -P 16 4: exit {res16.returncode} "
                "(standard 4-byte zipalign PASS; 16 KB page alignment requires uncompressed/16KB-aligned upstream .so)"
            )
    else:
        print("  [INFO] zipalign not found; skipped zipalign check.")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Check EchoNote Android APK ELF alignment and zipalign status.")
    parser.add_argument("apk", type=Path, help="Path to the signed APK file.")
    parser.add_argument("--abi", required=True, help="Target Android ABI directory under lib/ (e.g. arm64-v8a, x86_64).")
    parser.add_argument("--zipalign", default=None, help="Optional path to zipalign executable.")
    args = parser.parse_args(argv)

    try:
        zipalign_exe = resolve_zipalign(args.zipalign)
        print(f"Checking {args.apk} ({args.abi})...")
        check_apk(args.apk, args.abi, zipalign_exe)
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
