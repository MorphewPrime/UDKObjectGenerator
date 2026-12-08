"""Copy Rocket League's baked lighting (Lightmass light maps) into a UDK map pasted with UDKObjectGenerator.

RL's cooked maps are Lightmass-built: meshes carry 1D vertex light maps or 2D texture light maps (RLUpkSuite's Core
shows every light map as type "None"). A pasted map has none, so in game its static scenery gets no light (the sun
only lights movable things). This writes a new .udk with:
  - each matched StaticMeshComponent's LODData light map = RL's (1D samples / 2D texture refs), in UDK 868 layout
  - RL's LightMapTexture2D objects as private exports of the map (taken from RLDummyTools' converted <Map>.upk, which
    holds RL's mip data in UDK layout; rebuilt in the exact form UDK writes)
  - the sun / up-fill light components: RL's LightGuid + LightmapGuid and bHasLightEverBeenBuiltIntoLightMap=True
Nothing else changes. Inputs:
  --map        the pasted map (.udk, uncompressed, UDK 868 licensee 0)
  --rl-lods    pickle from rl_lod.parse over `RlDummy rawdump <Map> class:StaticMeshComponent` (key: Core full name)
  --t3d        the UDKObjectGenerator output the map was pasted from (for // Reference: component paths)
  --textures   RLDummyTools' converted <Map>.upk (has the LightMapTexture2D exports)
  --rl-tex     RL export index -> converted export name, e.g. 2486=DirectionalMaxComponent0_1 (Core shows _2)
  --light      RLColorBGR=LightGuid,LightmapGuid (hex, 16 bytes each, RL raw order), one per light to patch
"""
import argparse
import math
import os
import pickle
import re
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import udk_lod  # noqa: E402
import udk_pkg  # noqa: E402

TAG = struct.Struct('<iiii')
VEC_TYPES = {'Vector': '<3f', 'Rotator': '<3i'}


# ----------------------------------------------------------------------------------------------- package model
class Package:
    def __init__(self, path, strict=True):
        """strict: the package will be rewritten, so its layout must be the simple one write() assumes."""
        self.path = path
        self.b = open(path, 'rb').read()
        b = self.b
        assert struct.unpack_from('<I', b, 0)[0] == 0x9E2A83C1
        ver = struct.unpack_from('<I', b, 4)[0]
        assert ver & 0xFFFF == 868 and ver >> 16 == 0, 'expects a UDK 868 / licensee 0 package'
        n = struct.unpack_from('<i', b, 12)[0]
        assert n > 0
        p = 16 + n                                   # after FolderName
        self.f = {}                                  # summary field -> byte position
        for k in ('flags', 'name_count', 'name_off', 'export_count', 'export_off', 'import_count', 'import_off',
                  'depends_off', 'ieguids_off', 'iguids_count', 'eguids_count', 'thumb_off'):
            self.f[k] = p
            p += 4
        p += 16                                      # package guid
        gens = struct.unpack_from('<i', b, p)[0]
        assert gens >= 1
        self.f['last_gen'] = p + 4 + 12 * (gens - 1)  # (ExportCount, NameCount, NetObjectCount)
        p += 4 + 12 * gens
        p += 12                                      # engine, cooker, compression flags
        assert struct.unpack_from('<i', b, p)[0] == 0, 'compressed packages are not supported'
        g = lambda k: struct.unpack_from('<i', b, self.f[k])[0]
        self.name_off, self.import_off, self.export_off, self.depends_off = (
            g('name_off'), g('import_off'), g('export_off'), g('depends_off'))
        self.ieguids_off = g('ieguids_off')
        self.total_header = struct.unpack_from('<i', b, 8)[0]
        if strict:
            assert g('iguids_count') == 0 and g('eguids_count') == 0 and g('thumb_off') == 0
            assert self.ieguids_off == self.total_header
        # names
        self.names, p = [], self.name_off
        for _ in range(g('name_count')):
            ln = struct.unpack_from('<i', b, p)[0]
            assert ln > 0
            self.names.append(b[p + 4:p + 3 + ln].decode('latin-1'))
            p += 4 + ln + 8
        assert p == self.import_off
        self.name_flags = struct.unpack_from('<Q', b, self.import_off - 8)[0]
        self.name_index = {n: i for i, n in enumerate(self.names)}
        # imports (raw 28-byte entries)
        self.imports_raw = [b[self.import_off + 28 * i:self.import_off + 28 * (i + 1)] for i in range(g('import_count'))]
        assert self.import_off + 28 * len(self.imports_raw) == self.export_off
        # export table entries: keep raw bytes, remember field positions
        self.exports, p = [], self.export_off
        for _ in range(g('export_count')):
            nnet = struct.unpack_from('<i', b, p + 44)[0]
            ln = 68 + 4 * nnet
            e = {'raw': bytearray(b[p:p + ln])}
            e['cls'], e['sup'], e['outer'], e['oname'], e['onum'], e['arch'] = struct.unpack_from('<6i', b, p)
            e['size'], e['off'] = struct.unpack_from('<ii', b, p + 32)
            self.exports.append(e)
            p += ln
        assert p == self.depends_off
        self.depends_raw = b[self.depends_off:self.ieguids_off]
        # data must be contiguous after the header
        if strict:
            pos = self.total_header
            for e in sorted((e for e in self.exports if e['size'] > 0), key=lambda e: e['off']):
                assert e['off'] == pos, 'export data is not contiguous'
                pos += e['size']
            assert pos == len(b)
        self.new_names, self.new_imports, self.new_exports = [], [], []
        self.data = {}                               # export index (1-based) -> (bytes, [(field_rel, data_rel)])

    # -- helpers
    def name(self, idx, num=0):
        return self.names[idx] + (f'_{num - 1}' if num else '')

    def obj_path(self, i):
        parts = []
        while i:
            if i < 0:
                raw = self.imports_raw[-i - 1]
                parts.append(self.name(*struct.unpack_from('<ii', raw, 20)))
                i = struct.unpack_from('<i', raw, 16)[0]
            else:
                e = self.exports[i - 1]
                parts.append(self.name(e['oname'], e['onum']))
                i = e['outer']
        return '.'.join(reversed(parts))

    def class_name(self, i):
        c = self.exports[i - 1]['cls']
        if c < 0:
            return self.name(*struct.unpack_from('<ii', self.imports_raw[-c - 1], 20))
        return self.name(self.exports[c - 1]['oname'], self.exports[c - 1]['onum']) if c else 'Class'

    def export_bytes(self, i):
        e = self.exports[i - 1]
        return self.b[e['off']:e['off'] + e['size']]

    def nidx(self, s):
        if s not in self.name_index:
            self.name_index[s] = len(self.names) + len(self.new_names)
            self.new_names.append(s)
        return self.name_index[s]

    def add_import(self, class_package, class_name, outer, object_name, number=0):
        raw = struct.pack('<iiiiiii', self.nidx(class_package), 0, self.nidx(class_name), 0, outer,
                          self.nidx(object_name), number)
        self.new_imports.append(raw)
        return -(len(self.imports_raw) + len(self.new_imports))

    def find_import(self, class_name, object_name):  # noqa: D401 - (ClassName, ObjectName) lookup
        for i, raw in enumerate(self.imports_raw):
            _, _, cn, _, _, on, onum = struct.unpack_from('<7i', raw)   # ClassPackage, ClassName, Outer, ObjectName
            if self.names[cn] == class_name and self.name(on, onum) == object_name:
                return -i - 1
        return None

    def add_export(self, template_raw, cls, oname, onum, flags, data, fixups):
        raw = bytearray(68)                          # no NetObjects
        struct.pack_into('<iiiiii', raw, 0, cls, 0, 0, oname, onum, 0)
        struct.pack_into('<Q', raw, 24, flags)       # size/offset filled by write(); ExportFlags, guid, flags 0
        self.new_exports.append({'raw': raw})
        idx = len(self.exports) + len(self.new_exports)
        self.data[idx] = (data, fixups)
        return idx

    # -- write
    def write(self, out_path):
        names_bytes = b''.join(struct.pack('<i', len(n) + 1) + n.encode('latin-1') + b'\0' +
                               struct.pack('<Q', self.name_flags) for n in self.new_names)
        d_names = len(names_bytes)
        d_imports = 28 * len(self.new_imports)
        all_exports = self.exports + self.new_exports
        d_entries = sum(len(e['raw']) for e in self.new_exports)
        depends = self.depends_raw + b'\0\0\0\0' * len(self.new_exports)
        import_off = self.import_off + d_names
        export_off = self.export_off + d_names + d_imports
        depends_off = self.depends_off + d_names + d_imports + d_entries
        header_end = depends_off + len(depends)
        # export data, old order first, then new exports
        order = sorted((i for i in range(1, len(self.exports) + 1) if self.exports[i - 1]['size'] > 0),
                       key=lambda i: self.exports[i - 1]['off'])
        order += list(range(len(self.exports) + 1, len(all_exports) + 1))
        chunks, pos = [], header_end
        for i in order:
            if i in self.data:
                data, fixups = self.data[i]
                data = bytearray(data)
                for field_rel, data_rel in fixups:
                    struct.pack_into('<I', data, field_rel, pos + data_rel)
            else:
                data = self.export_bytes(i)
            e = all_exports[i - 1]
            struct.pack_into('<ii', e['raw'], 32, len(data), pos)
            chunks.append(bytes(data))
            pos += len(data)
        # summary
        head = bytearray(self.b[:self.import_off])
        for k, v in (('name_count', len(self.names) + len(self.new_names)), ('import_count',
                     len(self.imports_raw) + len(self.new_imports)), ('import_off', import_off),
                     ('export_count', len(all_exports)), ('export_off', export_off),
                     ('depends_off', depends_off), ('ieguids_off', header_end)):
            struct.pack_into('<i', head, self.f[k], v)
        struct.pack_into('<i', head, 8, header_end)
        struct.pack_into('<ii', head, self.f['last_gen'], len(all_exports), len(self.names) + len(self.new_names))
        out = bytearray(head) + names_bytes + b''.join(self.imports_raw) + b''.join(self.new_imports)
        out += b''.join(bytes(e['raw']) for e in all_exports) + depends
        assert len(out) == header_end
        out += b''.join(chunks)
        with open(out_path, 'wb') as fh:
            fh.write(out)
        return len(out)


# ----------------------------------------------------------------------------------------------- tagged properties
def read_props(pkg, data, start):
    """{name: (type, value_pos, size, struct_or_enum)} for the tagged properties starting at data[start]."""
    out, p = {}, start
    while True:
        i, k = struct.unpack_from('<ii', data, p)
        if not 0 <= i < len(pkg.names):
            raise ValueError('bad name index')
        name = pkg.names[i]
        if name == 'None':
            return out, p                            # p = position of the None FName
        ti = struct.unpack_from('<i', data, p + 8)[0]
        if not 0 <= ti < len(pkg.names) or pkg.names[ti] not in udk_lod.TAG_TYPES:
            raise ValueError('bad property type')
        t = pkg.names[ti]
        size, _ = struct.unpack_from('<ii', data, p + 16)
        q, extra = p + 24, None
        if t in ('StructProperty', 'ByteProperty'):
            extra = pkg.names[struct.unpack_from('<i', data, q)[0]]
            q += 8
        if t == 'BoolProperty':
            out[name] = (t, q, 1, None)
            p = q + 1
            continue
        out[name] = (t, q, size, extra)
        p = q + size


def props_start(pkg, data):
    for s in range(0, 48):
        try:
            props, none_at = read_props(pkg, data, s)
            if none_at + 8 <= len(data):
                return s
        except (ValueError, KeyError, IndexError, struct.error):
            continue
    raise ValueError('no property stream')


# ----------------------------------------------------------------------------------------------- light maps
def lightmap_udk(rl_lm, owner, tex_map):
    """UDK 868 bytes for an RL light map + bulk fixups (field_rel, data_rel) relative to the returned bytes."""
    out, fix = bytearray(), []
    typ = rl_lm['type']
    out += struct.pack('<I', typ)
    if typ == 0:
        return out, fix
    out += struct.pack('<i', len(rl_lm['guids'])) + b''.join(rl_lm['guids'])
    if typ == 1:
        d = rl_lm['directional']
        out += struct.pack('<i', owner)
        out += struct.pack('<Iii', 0, d['count'], d['size'])
        fix.append((len(out), len(out) + 4))
        out += b'\0\0\0\0' + d['data']
        for v in rl_lm['scale']:
            out += struct.pack('<3f', *v)
        s = rl_lm['simple']
        assert s['count'] == 0 and s['size'] == 0
        out += struct.pack('<Iii', 0, 0, 0)
        fix.append((len(out), len(out) + 4))
        out += b'\0\0\0\0'
    else:
        for t, v in zip(rl_lm['textures'], rl_lm['scale']):
            out += struct.pack('<i', tex_map[t] if t else 0) + struct.pack('<3f', *v)
        out += struct.pack('<2f', *rl_lm['coord_scale']) + struct.pack('<2f', *rl_lm['coord_bias'])
    return out, fix


def component_with_lightmaps(pkg, idx, rl_lods, tex_map):
    data = pkg.export_bytes(idx)
    e = pkg.exports[idx - 1]
    lods, pe, end = udk_lod.read_lods(pkg.b, pkg.names, e['off'], e['size'])
    assert end == e['off'] + e['size']
    base = e['off']
    out = bytearray(pkg.b[base:pe])
    fixups = []
    n = max(len(lods), len(rl_lods))
    out += struct.pack('<i', n)
    for i in range(n):
        ours = lods[i] if i < len(lods) else None
        rl = rl_lods[i] if i < len(rl_lods) else None
        if ours:
            lm = ours['lightmap']
            assert lm['type'] == 0, 'map already has light maps'
            out += pkg.b[ours['start']:lm['start']]          # shadow map arrays
        else:
            out += struct.pack('<ii', 0, 0)
        if rl and rl['lightmap']['type']:
            assert not rl['shadowmaps'] and not rl['shadowvbs']
            lm_bytes, fx = lightmap_udk(rl['lightmap'], idx, tex_map)
            fixups += [(len(out) + a, len(out) + c) for a, c in fx]
            out += lm_bytes
        else:
            out += struct.pack('<I', 0)
        if ours:
            out += pkg.b[ours['lightmap']['start'] + 4:ours['end']]  # bLoadVertexColorData .. PaintedVertices
        else:
            out += b'\0' + struct.pack('<i', 0)
    return bytes(out), fixups


# ----------------------------------------------------------------------------------------------- textures
def lightmap_texture(src, sidx, pkg):
    """Rebuild a converted LightMapTexture2D export (RLUpkSuite output) in the exact form UDK writes, names remapped."""
    data = src.export_bytes(sidx)
    start = props_start(src, data)
    props, none_at = read_props(src, data, start)
    out = bytearray(data[:start])                    # NetIndex
    p = start
    while p < none_at:                               # copy tags, remapping FNames
        i, k, t, tk = struct.unpack_from('<iiii', data, p)
        tname = src.names[t]
        size = struct.unpack_from('<i', data, p + 16)[0]
        out += struct.pack('<iiii', pkg.nidx(src.names[i]), k, pkg.nidx(tname), tk) + data[p + 16:p + 24]
        q = p + 24
        if tname in ('StructProperty', 'ByteProperty'):
            si, sk = struct.unpack_from('<ii', data, q)
            out += struct.pack('<ii', pkg.nidx(src.names[si]), sk)
            q += 8
        if tname == 'BoolProperty':
            out += data[q:q + 1]
            p = q + 1
            continue
        if tname == 'ByteProperty' and size == 8:
            vi, vk = struct.unpack_from('<ii', data, q)
            out += struct.pack('<ii', pkg.nidx(src.names[vi]), vk)
        elif tname in ('NameProperty',):
            vi, vk = struct.unpack_from('<ii', data, q)
            out += struct.pack('<ii', pkg.nidx(src.names[vi]), vk)
        elif tname in ('ObjectProperty', 'StructProperty', 'ArrayProperty', 'ComponentProperty', 'ClassProperty'):
            raise ValueError(f'unexpected {tname} {src.names[i]} in a light map texture')
        else:
            out += data[q:q + size]
        p = q + size
    out += struct.pack('<ii', pkg.nidx('None'), 0)
    # native: SourceArt (empty), mips, TextureFileCacheGuid, then UDK's tail (3 counts, empty bulk, 0, LightmapFlags)
    p = none_at + 8
    fix = []

    def bulk_out(count, payload):
        out.extend(struct.pack('<Iii', 0, count, len(payload)))
        fix.append((len(out), len(out) + 4))
        out.extend(b'\0\0\0\0')
        out.extend(payload)

    def bulk_in(p):
        flags, count, size, _ = struct.unpack_from('<IiiI', data, p)
        return count, data[p + 16:p + 16 + size], p + 16 + size

    count, payload, p = bulk_in(p)
    assert count == 0
    bulk_out(0, b'')
    nmips = struct.unpack_from('<i', data, p)[0]
    out += struct.pack('<i', nmips)
    p += 4
    for _ in range(nmips):
        count, payload, p = bulk_in(p)
        bulk_out(count, payload)
        out += data[p:p + 8]                          # SizeX, SizeY
        p += 8
    out += data[p:p + 16]                             # TextureFileCacheGuid
    out += struct.pack('<iii', 0, 0, 0)
    bulk_out(0, b'')
    out += struct.pack('<iI', 0, 0)                   # last array count, LightmapFlags (NeverStream textures)
    return bytes(out), fix


# ----------------------------------------------------------------------------------------------- matching
def core_paths(t3d_ref):
    """UELib/T3D object path -> candidate RLUpkSuite Core displays (Core shows the raw FName number, one higher;
    UELib also prints raw number 1 as no suffix, e.g. DynamicMeshActor_TA = Core DynamicMeshActor_TA_1)."""
    options = []
    for seg in t3d_ref.split('.'):
        m = re.fullmatch(r'(.*)_(0|[1-9]\d*)', seg)          # UE3 splits "_N" (no leading zero) into a number
        options.append([f'{m.group(1)}_{int(m.group(2)) + 1}'] if m else [seg, seg + '_1'])
    paths = ['Park_P']
    for opts in options:
        paths = [f'{p}.{o}' for p in paths for o in opts]
    return paths


def t3d_index(path):
    text = open(path, encoding='latin-1').read()
    out = {}
    for block in re.findall(r'Begin Actor.*?End Actor', text, re.S):
        ref = re.search(r"// Reference: StaticMeshComponent'([^']+)'", block)
        mesh = re.search(r"StaticMesh=StaticMesh'([^']+)'", block)
        if not ref or not mesh:
            continue
        actor = block[block.rfind('End Object'):]      # actor-level lines (after the component block)
        loc = re.search(r'\n\s*Location=\(X=([-\d.e]+),Y=([-\d.e]+),Z=([-\d.e]+)\)', actor)
        rot = re.search(r'\n\s*Rotation=\(Pitch=(-?\d+),Yaw=(-?\d+),Roll=(-?\d+)\)', actor)
        s3 = re.search(r'\n\s*DrawScale3D=\(X=([-\d.e]+),Y=([-\d.e]+),Z=([-\d.e]+)\)', actor)
        ds = re.search(r'\n\s*DrawScale=([-\d.e]+)', actor)
        xyz = tuple(float(v) for v in loc.groups()) if loc else (0.0, 0.0, 0.0)
        pyr = tuple(int(v) for v in rot.groups()) if rot else (0, 0, 0)
        scale = tuple(float(v) for v in s3.groups()) if s3 else (1.0, 1.0, 1.0)
        out.setdefault(placement_key(mesh.group(1), xyz, pyr, scale, float(ds.group(1)) if ds else 1.0),
                       []).append(ref.group(1))
    return out


def placement_key(mesh, xyz, pyr, scale, draw_scale):
    return ((mesh.split('.')[-1].lower(),) + tuple(round(v) for v in xyz) + tuple(v & 0xFFFF for v in pyr)
            + tuple(round(v * draw_scale, 3) for v in scale))


def our_key(pkg, idx):
    """(mesh, x, y, z) for a StaticMeshComponent export, from its actor's saved Location."""
    data = pkg.export_bytes(idx)
    props, _ = read_props(pkg, data, props_start(pkg, data))
    if 'StaticMesh' not in props:
        return None
    _, q, _, _ = props['StaticMesh']
    mesh = pkg.obj_path(struct.unpack_from('<i', data, q)[0]).split('.')[-1].lower()
    outer = pkg.exports[idx - 1]['outer']
    if outer <= 0:
        return None
    adata = pkg.export_bytes(outer)
    aprops, _ = read_props(pkg, adata, props_start(pkg, adata))
    get = lambda n, fmt, default: struct.unpack_from(fmt, adata, aprops[n][1]) if n in aprops else default
    return placement_key(mesh, get('Location', '<3f', (0.0, 0.0, 0.0)), get('Rotation', '<3i', (0, 0, 0)),
                         get('DrawScale3D', '<3f', (1.0, 1.0, 1.0)), get('DrawScale', '<f', (1.0,))[0])


# ----------------------------------------------------------------------------------------------- main
def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--map', required=True)
    ap.add_argument('--out', required=True)
    ap.add_argument('--rl-lods', required=True)
    ap.add_argument('--t3d', required=True)
    ap.add_argument('--textures', required=True)
    ap.add_argument('--rl-tex', action='append', default=[])
    ap.add_argument('--light', action='append', default=[])
    a = ap.parse_args()
    assert not os.path.exists(a.out), f'{a.out} exists'

    pkg = Package(a.map)
    src = Package(a.textures, strict=False)
    rl = pickle.load(open(a.rl_lods, 'rb'))
    t3d = t3d_index(a.t3d)

    # textures -> new private exports (same template / flags as UDK's own light map textures)
    cls = pkg.find_import('Class', 'LightMapTexture2D')
    if cls is None:
        engine = pkg.find_import('Package', 'Engine')
        cls = pkg.add_import('Core', 'Class', engine, 'LightMapTexture2D')
    template = None
    tex_map = {}
    for spec in a.rl_tex:
        rl_index, name = spec.split('=')
        sidx = next(i for i in range(1, len(src.exports) + 1)
                    if src.obj_path(i) == name and src.class_name(i) == 'LightMapTexture2D')
        data, fix = lightmap_texture(src, sidx, pkg)
        se = src.exports[sidx - 1]
        tex_map[int(rl_index)] = pkg.add_export(template, cls, pkg.nidx(src.names[se['oname']]), se['onum'],
                                                0x0007000000000000, data, fix)
        print(f'  texture {name}: RL export {rl_index} -> our export {tex_map[int(rl_index)]} ({len(data)} bytes)')

    # components
    stats = {'1D': 0, '2D': 0, 'no RL light map': 0, 'unmatched': 0}
    used = set()
    for idx in range(1, len(pkg.exports) + 1):
        if pkg.class_name(idx) != 'StaticMeshComponent':
            continue
        key = our_key(pkg, idx)
        refs = t3d.get(key) if key else None
        if not refs:
            stats['unmatched'] += 1
            continue
        if len(refs) != 1:
            raise ValueError(f'{pkg.obj_path(idx)}: {len(refs)} T3D components share {key}')
        found = [k for k in core_paths(refs[0]) if k in rl]
        if len(found) != 1:
            raise ValueError(f'{refs[0]} -> {found or core_paths(refs[0])}: expected exactly one RL component')
        rlkey = found[0]
        lods = rl[rlkey][0]
        if not any(l['lightmap']['type'] for l in lods):
            stats['no RL light map'] += 1
            continue
        assert rlkey not in used, rlkey
        used.add(rlkey)
        pkg.data[idx] = component_with_lightmaps(pkg, idx, lods, tex_map)
        for l in lods:
            if l['lightmap']['type']:
                stats['1D' if l['lightmap']['type'] == 1 else '2D'] += 1
    print('components:', stats)
    missing = [k for k, v in rl.items() if any(l['lightmap']['type'] for l in v[0]) and k not in used]
    print(f'RL components with light maps not placed: {len(missing)}', missing[:10])

    # lights
    for spec in a.light:
        color, guids = spec.split('=')
        light_guid, lightmap_guid = (bytes.fromhex(g) for g in guids.split(','))
        want = tuple(int(c) for c in color.split(','))   # B,G,R
        hits = 0
        for idx in range(1, len(pkg.exports) + 1):
            if pkg.class_name(idx) != 'DirectionalLightComponent':
                continue
            data = bytearray(pkg.export_bytes(idx))
            props, none_at = read_props(pkg, data, props_start(pkg, data))
            if tuple(data[props['LightColor'][1]:props['LightColor'][1] + 3]) != want:
                continue
            for name, g in (('LightGuid', light_guid), ('LightmapGuid', lightmap_guid)):
                t, q, size, extra = props[name]
                assert t == 'StructProperty' and size == 16
                data[q:q + 16] = g
            if 'bHasLightEverBeenBuiltIntoLightMap' not in props:
                tag = struct.pack('<iiiii', pkg.nidx('bHasLightEverBeenBuiltIntoLightMap'), 0,
                                  pkg.nidx('BoolProperty'), 0, 0) + struct.pack('<i', 0) + b'\x01'
                data[none_at:none_at] = tag
            pkg.data[idx] = (bytes(data), [])
            hits += 1
            print(f'  light {pkg.obj_path(idx)}: RL guids set, built-into-lightmap flag on')
        assert hits == 1, f'light {color}: {hits} matches'

    size = pkg.write(a.out)
    print(f'wrote {a.out} ({size} bytes; +{len(pkg.new_names)} names, +{len(pkg.new_imports)} imports, '
          f'+{len(pkg.new_exports)} exports)')


if __name__ == '__main__':
    main()
