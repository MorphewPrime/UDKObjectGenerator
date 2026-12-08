"""Find and parse the native LODData at the end of a raw (decrypted) RL StaticMeshComponent export.

RL (licensee 34) uses the UE3 layout with two differences from UDK 868 in FUntypedBulkData: no OffsetInFile field
(Flags, ElementCount, SizeOnDisk, data) and RL stores no simple samples in 1D light maps. We can't walk RL's tagged
properties without its name table, so we try every start offset and keep the one whose parse ends exactly at the
export's last byte (LOD count 1..4, sane array counts, light map type 0/1/2, sizes that match).
"""
import math
import struct


def _bulk(b, p, end):
    if p + 12 > end:
        raise ValueError
    flags, count, size = struct.unpack_from('<Iii', b, p)
    if count < 0 or size < 0 or p + 12 + size > end:
        raise ValueError
    return {'flags': flags, 'count': count, 'size': size, 'data': b[p + 12:p + 12 + size]}, p + 12 + size


def _vec(b, p, n=3):
    v = struct.unpack_from(f'<{n}f', b, p)
    if not all(math.isfinite(x) and abs(x) < 1e6 for x in v):
        raise ValueError
    return v


def _lightmap(b, p, end):
    typ = struct.unpack_from('<I', b, p)[0]
    p += 4
    if typ == 0:
        return {'type': 0}, p
    if typ not in (1, 2):
        raise ValueError
    n = struct.unpack_from('<i', b, p)[0]
    if not 0 <= n <= 16:
        raise ValueError
    lm = {'type': typ, 'guids': [b[p + 4 + 16 * i:p + 20 + 16 * i] for i in range(n)]}
    p += 4 + 16 * n
    if typ == 1:
        lm['owner'] = struct.unpack_from('<i', b, p)[0]
        p += 4
        lm['directional'], p = _bulk(b, p, end)
        lm['scale'] = [_vec(b, p + 12 * i) for i in range(3)]
        p += 36
        lm['simple'], p = _bulk(b, p, end)
    else:
        lm['textures'], lm['scale'] = [], []
        for _ in range(3):
            lm['textures'].append(struct.unpack_from('<i', b, p)[0])
            lm['scale'].append(_vec(b, p + 4))
            p += 16
        lm['coord_scale'] = _vec(b, p, 2)
        lm['coord_bias'] = _vec(b, p + 8, 2)
        p += 16
    return lm, p


def _parse_from(b, p, end):
    n = struct.unpack_from('<i', b, p)[0]
    if not 0 <= n <= 4:
        raise ValueError
    p += 4
    lods = []
    for _ in range(n):
        lod = {}
        for key in ('shadowmaps', 'shadowvbs'):
            c = struct.unpack_from('<i', b, p)[0]
            if not 0 <= c <= 8:
                raise ValueError
            lod[key] = list(struct.unpack_from(f'<{c}i', b, p + 4))
            p += 4 + 4 * c
        lod['lightmap'], p = _lightmap(b, p, end)
        if p >= end:
            raise ValueError
        load = b[p]
        if load not in (0, 1):
            raise ValueError
        p += 1
        lod['colors'] = None
        if load:
            stride, nv = struct.unpack_from('<ii', b, p)
            if stride != 4 or nv < 0:
                raise ValueError
            p += 8
            if nv > 0:
                es, cnt = struct.unpack_from('<ii', b, p)
                if es != 4 or cnt != nv:
                    raise ValueError
                lod['colors'] = b[p + 8:p + 8 + 4 * cnt]
                p += 8 + 4 * cnt
        c = struct.unpack_from('<i', b, p)[0]
        if c != 0:
            raise ValueError  # RL cooks drop painted-vertex records
        p += 4
        lods.append(lod)
    return lods, p


def parse(b):
    """Returns (lods, start) for the LODData that ends exactly at len(b)."""
    # The last 4 bytes alone also read as "LOD count 0", so prefer a layout that holds LODs; fall back to count 0.
    end = len(b)
    empty = None
    for start in range(end - 4, 15, -1):
        try:
            lods, p = _parse_from(b, start, end)
        except (ValueError, struct.error):
            continue
        if p != end:
            continue
        if lods:
            return lods, start
        if empty is None:
            empty = (lods, start)
    if empty is not None:
        return empty
    raise ValueError('no LODData layout ends at the export end')
