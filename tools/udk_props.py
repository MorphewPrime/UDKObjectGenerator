"""Dump UE3 tagged properties of exports in a plain UDK package.
usage: udk_props.py <dir with udk_pkg.py> <package> <Class[,Class]> [name~Text]
"""
import struct
import sys

sys.path.insert(0, sys.argv[1])
import udk_pkg  # noqa: E402

b, h, names, imports, exports = udk_pkg.load(sys.argv[2])
want = set(sys.argv[3].split(','))
filt = sys.argv[4][5:] if len(sys.argv) > 4 and sys.argv[4].startswith('name~') else None
TYPES = {'FloatProperty', 'IntProperty', 'ObjectProperty', 'ComponentProperty', 'StructProperty', 'BoolProperty',
         'ByteProperty', 'NameProperty', 'StrProperty', 'ArrayProperty', 'ClassProperty', 'InterfaceProperty'}


def fname(p):
    i, k = struct.unpack_from('<ii', b, p)
    if not 0 <= i < len(names):
        return None
    return names[i] + (f'_{k - 1}' if k else '')


def obj(i):
    return 'None' if i == 0 else udk_pkg.path(imports, exports, i)


def parse(p, end):
    out = []
    while p < end:
        n = fname(p)
        if n is None:
            return None
        if n == 'None':
            return out, p + 8
        t = fname(p + 8)
        if t not in TYPES:
            return None
        size, idx = struct.unpack_from('<ii', b, p + 16)
        q = p + 24
        extra = ''
        if t == 'StructProperty':
            extra = fname(q); q += 8
        elif t == 'BoolProperty':
            val = b[q]; q += 1
            out.append((n, idx, t, str(bool(val)))); p = q; continue
        elif t == 'ByteProperty':
            extra = fname(q); q += 8
        raw = b[q:q + size]
        if t == 'FloatProperty':
            v = f'{struct.unpack("<f", raw)[0]:.7g}'
        elif t == 'IntProperty':
            v = str(struct.unpack('<i', raw)[0])
        elif t in ('ObjectProperty', 'ComponentProperty', 'ClassProperty', 'InterfaceProperty'):
            v = obj(struct.unpack('<i', raw)[0])
        elif t == 'NameProperty':
            v = fname(q)
        elif t == 'ByteProperty':
            v = (fname(q) if size == 8 else str(raw[0])) + f' ({extra})'
        elif t == 'StrProperty':
            v = repr(raw[4:].rstrip(b'\0').decode('latin-1'))
        elif t == 'StructProperty' and extra == 'Color':
            v = 'B=%d,G=%d,R=%d,A=%d' % tuple(raw)
        elif t == 'StructProperty' and extra == 'Vector':
            v = '(%.3f, %.3f, %.3f)' % struct.unpack('<fff', raw)
        elif t == 'StructProperty' and extra == 'Rotator':
            v = 'P=%d Y=%d R=%d' % struct.unpack('<iii', raw)
        elif t == 'StructProperty' and parse(q, q + size):
            v = extra + '{' + ', '.join(f'{a}={d}' for a, _, _, d in parse(q, q + size)[0]) + '}'
        elif t == 'ArrayProperty':
            cnt = struct.unpack_from('<i', raw)[0]
            if size == 4 + 4 * cnt:
                v = f'[{cnt}] ' + ', '.join(obj(struct.unpack_from("<i", raw, 4 + 4 * j)[0]) for j in range(cnt))
            else:
                v = f'[{cnt}] raw {raw[4:40].hex()}'
        else:
            v = f'{extra} raw {raw[:48].hex()}'
        out.append((n, idx, t, v))
        p = q + size
    return None


for i, (cls, outer, n, off, size) in enumerate(exports):
    cn = udk_pkg.cname(imports, exports, cls)
    full = udk_pkg.path(imports, exports, i + 1)
    if cn not in want or (filt and filt.lower() not in full.lower()):
        continue
    arch = None
    print(f'== {full}  ({cn}) size={size} off={off}')
    for start in range(0, 48):
        r = parse(off + start, off + size)
        if r:
            props, endp = r
            print(f'   (props start at +{start}; {off + size - endp} bytes after None)')
            for pn, idx, t, v in props:
                print(f'   {pn}{"(%d)" % idx if idx else ""} = {v}')
            break
    else:
        print('   could not find a property stream')
