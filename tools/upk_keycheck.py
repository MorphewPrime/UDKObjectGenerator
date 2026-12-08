"""Parse an RL .upk header (RLUPKT layout) and find which AES key really decrypts it.

A key counts only if the decrypted name table starts with sane FStrings
(length 1..200, printable ASCII, NUL-terminated) for the first several names.
"""
import base64
import struct
import sys

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

DEFAULT_KEY = bytes([0xC7, 0xDF, 0x6B, 0x13, 0x25, 0x2A, 0xCC, 0x71, 0x47, 0xBB, 0x51, 0xC9,
                     0x8A, 0xD7, 0xE3, 0x4B, 0x7F, 0xE5, 0x00, 0xB7, 0x7F, 0xA5, 0xFA, 0xB2,
                     0x93, 0xE2, 0xF2, 0x4E, 0x6B, 0x17, 0xE7, 0x79])


class R:
    def __init__(self, b):
        self.b, self.p = b, 0

    def i32(self):
        v = struct.unpack_from("<i", self.b, self.p)[0]; self.p += 4; return v

    def u32(self):
        v = struct.unpack_from("<I", self.b, self.p)[0]; self.p += 4; return v

    def u16(self):
        v = struct.unpack_from("<H", self.b, self.p)[0]; self.p += 2; return v

    def fstring(self):
        n = self.i32()
        if n > 0:
            s = self.b[self.p:self.p + n]; self.p += n; return s[:-1].decode("ascii", "replace")
        if n < 0:
            s = self.b[self.p:self.p - 2 * n]; self.p += -2 * n; return s[:-2].decode("utf-16le", "replace")
        return ""


def parse_header(b):
    r = R(b)
    h = {}
    h["tag"] = hex(r.u32())
    h["file_ver"], h["lic_ver"] = r.u16(), r.u16()
    h["total_header"] = r.i32()
    h["folder"] = r.fstring()
    h["flags"] = r.u32()
    for k in ("name_count", "name_off", "export_count", "export_off", "import_count", "import_off",
              "depends_off", "unk1", "unk2", "unk3", "unk4"):
        h[k] = r.i32()
    r.p += 16  # guid
    gens = r.i32(); r.p += 12 * gens; h["generations"] = gens
    h["engine"], h["cooker"] = r.u32(), r.u32()
    h["compression"] = r.u32()
    chunks = r.i32(); h["header_chunks"] = chunks
    h["chunk_list"] = []
    for _ in range(chunks):  # plain UE3: (uncompressed off, size, compressed off, size), int32 each for lic < 22
        if h["lic_ver"] >= 22:
            uo, us, co, cs = struct.unpack_from("<qiqi", r.b, r.p); r.p += 24
        else:
            uo, us, co, cs = struct.unpack_from("<iiii", r.b, r.p); r.p += 16
        h["chunk_list"].append((uo, us, co, cs))
    h["unk5"] = r.i32()
    n = r.i32(); h["unk_strings"] = [r.fstring() for _ in range(n)]
    n = r.i32(); h["unk_types"] = n
    for _ in range(n):
        r.p += 20; m = r.i32(); r.p += 4 * m
    h["garbage"] = r.i32()
    h["chunkinfo_off"] = r.i32()
    h["last_block"] = r.i32()
    h["summary_end"] = r.p
    return h


def names_ok(dec, want=6):
    p = 0
    good = []
    for _ in range(want):
        if p + 4 > len(dec):
            return good
        n = struct.unpack_from("<i", dec, p)[0]
        if not (1 <= n <= 200) or p + 4 + n > len(dec):
            return good
        s = dec[p + 4:p + 4 + n]
        if s[-1] != 0 or not all(32 <= c < 127 for c in s[:-1]):
            return good
        good.append(s[:-1].decode())
        p += 4 + n + 8  # FName entry = FString + 64-bit flags
    return good


def main():
    upk = sys.argv[1]
    key_files = sys.argv[2:]
    with open(upk, "rb") as f:
        data = f.read()
    h = parse_header(data)
    for k, v in h.items():
        print(f"{k:>14}: {v}")
    enc_size = h["total_header"] - h["garbage"] - h["name_off"]
    enc_size = (enc_size + 15) & ~15
    print(f"{'enc_size':>14}: {enc_size}")
    first = data[h["name_off"]:h["name_off"] + 4096]

    keys = [("default", DEFAULT_KEY)]
    for kf in key_files:
        with open(kf, "r", encoding="utf-8-sig") as f:
            for i, line in enumerate(f):
                line = line.strip()
                if line:
                    keys.append((f"{kf}:{i + 1}", base64.b64decode(line)))
    print(f"\ntrying {len(keys)} keys")
    hits = []
    seen = set()
    for label, key in keys:
        dec = Cipher(algorithms.AES(key), modes.ECB()).decryptor().update(first)
        good = names_ok(dec)
        if len(good) >= 4:
            hits.append((label, good))
        seen.add(key)
    print(f"unique keys: {len(seen)}")
    for label, good in hits:
        print("MATCH", label, good)
    if not hits:
        print("NO key decrypts the name table")


if __name__ == "__main__":
    main()
