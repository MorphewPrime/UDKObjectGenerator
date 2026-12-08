"""Minimal reader for plain (unencrypted, uncompressed) UDK packages, e.g. the RL dummy assets.

usage: udk_pkg.py <package.upk> [name ...]   -> header summary, top-level objects, and where each name lives
"""
import struct
import sys

sys.path.insert(0, __file__.rsplit("\\", 1)[0])
from upk_keycheck import parse_header  # noqa: E402  (summary fields up to CompressedChunks match UDK 868)


def decompress(b, h):
    """Standard UE3 package compression: summary stays plain, chunks hold the rest (zlib blocks)."""
    import zlib
    chunks = h["chunk_list"]
    total = max(uo + us for uo, us, co, cs in chunks)
    out = bytearray(total)
    first = min(uo for uo, us, co, cs in chunks)
    out[:first] = b[:first]
    for uo, us, co, cs in chunks:
        q = co + 16
        _, _, _, sum_u = struct.unpack_from("<IIII", b, co)
        blocks, got = [], 0
        while got < sum_u:
            bc, bu = struct.unpack_from("<ii", b, q); q += 8
            blocks.append((bc, bu)); got += bu
        w = uo
        for bc, bu in blocks:
            raw = zlib.decompress(b[q:q + bc]); q += bc
            out[w:w + len(raw)] = raw; w += len(raw)
    return bytes(out)


def load(path):
    b = open(path, "rb").read()
    h = parse_header(b)
    if h["compression"] and h["chunk_list"] and h["lic_ver"] < 22:
        b = decompress(b, h)
    p = h["name_off"]
    names = []
    for _ in range(h["name_count"]):
        n = struct.unpack_from("<i", b, p)[0]; p += 4
        names.append(b[p:p + n - 1].decode("latin-1")); p += n + 8
    nm = lambda i, k: names[i] + (f"_{k - 1}" if k else "")
    p = h["import_off"]
    imports = []
    for _ in range(h["import_count"]):
        cp, _, cn, _, outer, on, onum = struct.unpack_from("<7i", b, p); p += 28
        imports.append((names[cn], outer, nm(on, onum)))
    wide = h["lic_ver"] >= 22
    p = h["export_off"]
    exports = []
    for _ in range(h["export_count"]):
        cls, sup, outer, on, onum, arch = struct.unpack_from("<6i", b, p); p += 24 + 8
        size = struct.unpack_from("<i", b, p)[0]; p += 4
        off = struct.unpack_from("<q" if wide else "<i", b, p)[0]; p += 8 if wide else 4
        p += 4
        nnet = struct.unpack_from("<i", b, p)[0]; p += 4 + 4 * nnet + 20
        exports.append((cls, outer, nm(on, onum), off, size))
    return b, h, names, imports, exports


def path(imports, exports, i):
    parts = []
    while i:
        if i < 0:
            _, o, n = imports[-i - 1]
        else:
            _, o, n, _, _ = exports[i - 1]
        parts.append(n)
        i = o
    return ".".join(reversed(parts))


def cname(imports, exports, i):
    return "Class" if i == 0 else (imports[-i - 1][2] if i < 0 else exports[i - 1][2])


def main():
    b, h, names, imports, exports = load(sys.argv[1])
    print(f"version {h['file_ver']}/{h['lic_ver']} compression={h['compression']} names={len(names)} imports={len(imports)} exports={len(exports)}")
    for t in sys.argv[2:]:
        hit = False
        for i, (cls, outer, n) in enumerate(imports):
            if n.lower() == t.lower():
                print(f"  IMPORT {path(imports, exports, -i - 1):60} {cls}"); hit = True
        for i, (cls, outer, n, off, size) in enumerate(exports):
            if n.lower() == t.lower():
                print(f"  EXPORT {path(imports, exports, i + 1):60} {cname(imports, exports, cls)} size={size}"); hit = True
        if not hit:
            print(f"  ------ {t}: not in this package")


if __name__ == "__main__":
    main()
