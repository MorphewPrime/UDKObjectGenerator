"""Copy an uncompressed UDK map, swapping red and blue in every StaticMeshComponent's painted vertex colours.

The generator's paint patch wrote R and B swapped (RLUpkSuite Core reads the colour buffer as RGBA; UE3 stores BGRA).
Layout found in UDK 868 saves, after the component's tagged properties:
  ... bLoadVertexColorData(1 byte)=1, Stride=4, NumVertices=N, ElementSize=4, Count=N, N x FColor(B,G,R,A),
  PaintedVertices: Count=N, N x (Position 12, Normal 4, Color 4)
usage: swap_paint_rb.py <udk_pkg dir> <in.udk> <out.udk>
"""
import struct
import sys

sys.path.insert(0, sys.argv[1])
import udk_pkg  # noqa: E402

src, dst = sys.argv[2], sys.argv[3]
data = bytearray(open(src, 'rb').read())
b, h, names, imports, exports = udk_pkg.load(src)
assert not h['compression'] and bytes(data) == b, 'package must be uncompressed'

patched = 0
for i, (cls, outer, name, off, size) in enumerate(exports):
    if udk_pkg.cname(imports, exports, cls) != 'StaticMeshComponent':
        continue
    end = off + size
    p = off
    hits = 0
    while p + 16 <= end:
        stride, n, elem, cnt = struct.unpack_from('<iiii', data, p)
        if stride == 4 and elem == 4 and n == cnt and 0 < n < 10_000_000 and data[p - 1] == 1:
            colours = p + 16
            pv = colours + 4 * n
            if pv + 4 <= end and struct.unpack_from('<i', data, pv)[0] == n and pv + 4 + 20 * n <= end:
                for k in range(n):
                    c = colours + 4 * k
                    data[c], data[c + 2] = data[c + 2], data[c]
                    c = pv + 4 + 20 * k + 16
                    data[c], data[c + 2] = data[c + 2], data[c]
                hits += 1
                print(f'  {udk_pkg.path(imports, exports, i + 1)}: {n} colours')
                p = pv + 4 + 20 * n
                continue
        p += 1
    patched += hits
print(f'patched {patched} colour buffers')
open(dst, 'wb').write(data)
print('wrote', dst)
