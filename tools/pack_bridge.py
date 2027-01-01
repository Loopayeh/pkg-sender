#!/usr/bin/env python3
"""Pack the Python header bridge into obfuscated embedded resources.

The shipped app no longer carries loose ``pkg_header.py`` / ``pkgviewer.py``
files next to the exe.  Instead both scripts are gzip-compressed, XOR-masked
with a split key, and embedded as ``EmbeddedResource`` blobs in
``LoopDPI.Core`` (see ``LoopDPI.Core/BridgeAssets.cs``).

This is obfuscation, not cryptography: it stops casual reading/copying of the
scripts from the install folder, not a determined reverse engineer.  The same
key bytes live in ``BridgeAssets.cs`` and below; change both together.

Usage:
    python tools/pack_bridge.py                  # repack pkg_header.py + pkgviewer.py
    python tools/pack_bridge.py --pkgviewer PATH # use a specific pkgviewer.py
    python tools/pack_bridge.py --header-only    # only refresh pkg_header.bin
    python tools/pack_bridge.py --check          # verify committed blobs are in sync

The pkgviewer.py source lives in the sibling pkg-viewer repository
(Loopayeh/pkg-viewer); pass it explicitly or let the script find it in the
usual local checkout locations.
"""
import argparse
import gzip
import hashlib
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
HEADER_SRC = os.path.join(ROOT, "library", "pkg_header.py")
OUT_DIR = os.path.join(ROOT, "LoopDPI.Core", "Resources", "bridge")
HEADER_BLOB = os.path.join(OUT_DIR, "pkg_header.bin")
PARSER_BLOB = os.path.join(OUT_DIR, "pkgviewer.bin")

# Split key: must match BridgeAssets.KeyA / BridgeAssets.KeyB in C#.
KEY_A = bytes([0x4C, 0x6F, 0x6F, 0x70, 0x61, 0x79, 0x65, 0x68,
               0x2D, 0x42, 0x72, 0x69, 0x64, 0x67, 0x65, 0x31])
KEY_B = bytes([0x37, 0x11, 0x5A, 0x2C, 0x0B, 0x63, 0x44, 0x19,
               0x7E, 0x22, 0x31, 0x55, 0x0A, 0x48, 0x5C, 0x66])


def keystream():
    return bytes(a ^ KEY_B[(i * 5 + 3) % len(KEY_B)] for i, a in enumerate(KEY_A))


def pack(data):
    key = keystream()
    z = gzip.compress(data, compresslevel=9, mtime=0)
    return bytes(b ^ key[i % len(key)] for i, b in enumerate(z))


def unpack(blob):
    key = keystream()
    z = bytes(b ^ key[i % len(key)] for i, b in enumerate(blob))
    return gzip.decompress(z)


def read(path):
    with open(path, "rb") as f:
        return f.read()


def read_source(path):
    """Read a bridge script with canonical LF newlines.

    The committed scripts are LF in git, but Windows checkouts with
    core.autocrlf=true give CRLF worktree files. Normalizing here keeps the
    embedded blobs byte-identical across platforms (and in sync with the
    repo blobs and the Linux CI drift test).
    """
    return read(path).replace(b"\r\n", b"\n")


def sha(data):
    return hashlib.sha256(data).hexdigest()


def disp(path):
    """Repo-relative path when possible, absolute otherwise (source may be on another drive)."""
    try:
        return os.path.relpath(path, ROOT)
    except ValueError:
        return path


def find_pkgviewer(explicit):
    if explicit:
        return explicit if os.path.isfile(explicit) else None
    env = os.environ.get("PKGVIEWER_PY", "").strip()
    if env and os.path.isfile(env):
        return env
    cands = [
        os.path.normpath(os.path.join(ROOT, "..", "pkg-viewer", "pkgviewer.py")),
        r"D:\GitHub\pkg-viewer\pkgviewer.py",
        r"D:\OpenCode\pkg-viewer\pkgviewer.py",
    ]
    for c in cands:
        if os.path.isfile(c):
            return c
    return None


def sync(name, src, blob, check_only):
    if not os.path.isfile(src):
        print("ERROR: source not found: %s" % src)
        return False
    data = read_source(src)
    packed = pack(data)
    if check_only:
        if not os.path.isfile(blob):
            print("MISMATCH: missing %s" % os.path.relpath(blob, ROOT))
            return False
        if read(blob) != packed:
            print("MISMATCH: %s is stale (run tools/pack_bridge.py)" % os.path.relpath(blob, ROOT))
            return False
        # Decoding round-trip must yield the original source.
        if unpack(read(blob)) != data:
            print("MISMATCH: %s does not decode to %s" % (os.path.relpath(blob, ROOT), src))
            return False
        print("ok: %s <- %s (sha256 %s)" % (os.path.relpath(blob, ROOT), disp(src), sha(data)[:16]))
        return True
    os.makedirs(os.path.dirname(blob), exist_ok=True)
    old = read(blob) if os.path.isfile(blob) else None
    if old != packed:
        with open(blob, "wb") as f:
            f.write(packed)
        print("wrote %s (%d bytes packed, source sha256 %s)" %
              (os.path.relpath(blob, ROOT), len(packed), sha(data)[:16]))
    else:
        print("unchanged %s (source sha256 %s)" % (os.path.relpath(blob, ROOT), sha(data)[:16]))
    return True


def main(argv):
    ap = argparse.ArgumentParser(description="Pack Python bridge scripts into embedded resources.")
    ap.add_argument("--pkgviewer", help="path to pkgviewer.py (default: auto-detect)")
    ap.add_argument("--header-only", action="store_true", help="only refresh pkg_header.bin")
    ap.add_argument("--check", action="store_true", help="verify blobs are up to date, do not write")
    args = ap.parse_args(argv[1:])

    ok = sync("pkg_header.py", HEADER_SRC, HEADER_BLOB, args.check)
    if not ok:
        return 1
    if args.header_only:
        return 0

    pv = find_pkgviewer(args.pkgviewer)
    if pv is None:
        if args.check:
            # pkg-viewer checkout absent (e.g. CI): only check that the blob exists and decodes.
            if not os.path.isfile(PARSER_BLOB):
                print("MISMATCH: missing %s" % os.path.relpath(PARSER_BLOB, ROOT))
                return 1
            try:
                unpack(read(PARSER_BLOB))
            except Exception as ex:
                print("MISMATCH: %s cannot be decoded: %s" % (os.path.relpath(PARSER_BLOB, ROOT), ex))
                return 1
            print("ok: %s exists (pkgviewer.py source not available for comparison)" % os.path.relpath(PARSER_BLOB, ROOT))
            return 0
        if os.path.isfile(PARSER_BLOB):
            print("note: pkgviewer.py source not found; keeping existing %s" % os.path.relpath(PARSER_BLOB, ROOT))
            return 0
        print("ERROR: pkgviewer.py source not found (pass --pkgviewer PATH or set PKGVIEWER_PY)")
        return 1
    return 0 if sync("pkgviewer.py", pv, PARSER_BLOB, args.check) else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
