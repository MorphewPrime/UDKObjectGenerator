"""Copy an uncompressed UDK map, moving given meshes' components from the Dynamic lighting channel back to Static.

Undoes the generator's old "no lightmap UVs -> Static=False, Dynamic=True" switch (removed 2026-11-20) in a map that
was already pasted. In the saved LightingChannels struct each channel is a tagged bool; the switched components hold
{bInitialized, Dynamic[, Cinematic_N...]}. Renaming the Dynamic tag to Static (same size) gives RL's own channels.
usage: channels_to_static.py <dir with udk_pkg.py> <in.udk> <out.udk> <MeshName[,MeshName...]>
"""
import struct
import sys

sys.path.insert(0, sys.argv[1])
import udk_pkg  # noqa: E402

src, dst, meshes = sys.argv[2], sys.argv[3], set(sys.argv[4].split(','))
data = bytearray(open(src, 'rb').read())
b, h, names, imports, exports = udk_pkg.load(src)
assert not h['compression'] and bytes(data) == b, 'package must be uncompressed'
idx = {n: i for i, n in enumerate(names)}
for n in ('StaticMesh', 'LightingChannels', 'Dynamic', 'Static', 'BoolProperty', 'StructProperty', 'ObjectProperty'):
    assert n in idx, n


def tag(name, typ):
    return struct.pack('<iiii', idx[name], 0, idx[typ], 0)


per_mesh = {}
for i, (cls, outer, name, off, size) in enumerate(exports):
    if udk_pkg.cname(imports, exports, cls) != 'StaticMeshComponent':
        continue
    blob = bytes(data[off:off + size])
    p = blob.find(tag('StaticMesh', 'ObjectProperty'))
    if p < 0:
        continue
    ref = struct.unpack_from('<i', blob, p + 24)[0]
    mesh = udk_pkg.path(imports, exports, ref).split('.')[-1] if ref else None
    if mesh not in meshes:
        continue
    c = blob.find(tag('LightingChannels', 'StructProperty'))
    assert c >= 0, f'{name}: no LightingChannels'
    csize = struct.unpack_from('<i', blob, c + 16)[0]
    body = c + 24 + 8                       # tag + struct name (LightingChannelContainer)
    d = blob.find(tag('Dynamic', 'BoolProperty'), body, body + csize)
    s = blob.find(tag('Static', 'BoolProperty'), body, body + csize)
    assert d >= 0 and s < 0, f'{name} ({mesh}): expected Dynamic and no Static in its channels'
    assert data[off + d + 24] == 1, f'{name}: Dynamic is not True'
    struct.pack_into('<i', data, off + d, idx['Static'])
    per_mesh[mesh] = per_mesh.get(mesh, 0) + 1

for m in sorted(per_mesh):
    print(f'  {per_mesh[m]:3}  {m}')
print('components moved to Static:', sum(per_mesh.values()))
missing = meshes - set(per_mesh)
if missing:
    print('NOT FOUND:', ', '.join(sorted(missing)))
open(dst, 'wb').write(data)
print('wrote', dst)
