"""Read a StaticMeshComponent's native LODData (what follows the tagged properties) in a UDK 868 / licensee 0 package.

UE3 layout per LOD (FStaticMeshComponentLODInfo):
  ShadowMaps          TArray<UShadowMap2D*>   int32 count + count x int32
  ShadowVertexBuffers TArray<UShadowMap1D*>   int32 count + count x int32
  LightMap            DWORD type (0 none, 1 = 1D vertex, 2 = 2D texture) + FLightMap1D / FLightMap2D
  bLoadVertexColorData BYTE, then FColorVertexBuffer when 1 (Stride, NumVertices, BulkSerialize: elem size, count, data)
  PaintedVertices     TArray<FPaintedVertex> (BulkSerialize? plain: count + 20 bytes each)
Light map bodies:
  FLightMap   : LightGuids TArray<FGuid>
  FLightMap1D : FLightMap, Owner (int32 object ref), DirectionalSamples (FUntypedBulkData), 3 x FVector ScaleVectors,
                SimpleSamples (FUntypedBulkData)
  FLightMap2D : FLightMap, 3 x (Texture ref int32 + FVector ScaleVector), CoordinateScale FVector2D, CoordinateBias FVector2D
FUntypedBulkData (868): Flags DWORD, ElementCount int32, SizeOnDisk int32, OffsetInFile int32, then SizeOnDisk bytes
"""
import struct

TAG_TYPES = {'FloatProperty', 'IntProperty', 'ObjectProperty', 'ComponentProperty', 'StructProperty', 'BoolProperty',
             'ByteProperty', 'NameProperty', 'StrProperty', 'ArrayProperty', 'ClassProperty', 'InterfaceProperty'}


def props_end(b, names, start, end):
    """Offset just after the 'None' that ends the tagged properties starting at `start` (UDK 868 tags)."""
    p = start
    while p + 8 <= end:
        i, k = struct.unpack_from('<ii', b, p)
        if not 0 <= i < len(names):
            return None
        if names[i] == 'None':
            return p + 8
        t = struct.unpack_from('<i', b, p + 8)[0]
        if not 0 <= t < len(names) or names[t] not in TAG_TYPES:
            return None
        size = struct.unpack_from('<i', b, p + 16)[0]
        q = p + 24
        tn = names[t]
        if tn == 'StructProperty' or tn == 'ByteProperty':
            q += 8
        if tn == 'BoolProperty':
            p = q + 1
            continue
        p = q + size
    return None


def find_props_end(b, names, off, size):
    for start in range(0, 48):
        e = props_end(b, names, off + start, off + size)
        if e is not None:
            return e
    return None


def bulk(b, p):
    flags, count, size, at = struct.unpack_from('<IiiI', b, p)
    return {'flags': flags, 'count': count, 'size': size, 'offset_in_file': at, 'data_at': p + 16}, p + 16 + size


def read_lightmap(b, p):
    """Returns (dict, end) for a serialized FLightMapRef at p (UDK 868)."""
    typ = struct.unpack_from('<I', b, p)[0]
    p += 4
    lm = {'type': typ, 'start': p - 4}
    if typ == 0:
        return lm, p
    n = struct.unpack_from('<i', b, p)[0]
    lm['guids'] = [b[p + 4 + 16 * i:p + 20 + 16 * i] for i in range(n)]
    p += 4 + 16 * n
    if typ == 1:
        lm['owner'] = struct.unpack_from('<i', b, p)[0]
        p += 4
        lm['directional'], p = bulk(b, p)
        lm['scale'] = [struct.unpack_from('<3f', b, p + 12 * i) for i in range(3)]
        p += 36
        lm['simple'], p = bulk(b, p)
    elif typ == 2:
        lm['textures'] = []
        lm['scale'] = []
        for _ in range(3):
            lm['textures'].append(struct.unpack_from('<i', b, p)[0])
            lm['scale'].append(struct.unpack_from('<3f', b, p + 4))
            p += 16
        lm['coord_scale'] = struct.unpack_from('<2f', b, p)
        lm['coord_bias'] = struct.unpack_from('<2f', b, p + 8)
        p += 16
    else:
        raise ValueError(f'unknown light map type {typ} at {p - 4}')
    lm['end'] = p
    return lm, p


def read_lods(b, names, off, size):
    """Parse LODData of the component export at [off, off+size). Returns (lods, props_end, end)."""
    p = find_props_end(b, names, off, size)
    if p is None:
        raise ValueError('no tagged property stream')
    pe = p
    n = struct.unpack_from('<i', b, p)[0]
    p += 4
    lods = []
    for _ in range(n):
        lod = {'start': p}
        c = struct.unpack_from('<i', b, p)[0]
        lod['shadowmaps'] = list(struct.unpack_from(f'<{c}i', b, p + 4))
        p += 4 + 4 * c
        c = struct.unpack_from('<i', b, p)[0]
        lod['shadowvbs'] = list(struct.unpack_from(f'<{c}i', b, p + 4))
        p += 4 + 4 * c
        lod['lightmap'], p = read_lightmap(b, p)
        load = b[p]
        p += 1
        lod['colors'] = None
        if load:
            stride, nv = struct.unpack_from('<ii', b, p)
            p += 8
            if nv > 0:
                es, cnt = struct.unpack_from('<ii', b, p)
                lod['colors'] = (p + 8, cnt)
                p += 8 + es * cnt
        c = struct.unpack_from('<i', b, p)[0]
        lod['painted'] = c
        p += 4 + 20 * c
        lod['end'] = p
        lods.append(lod)
    return lods, pe, p
