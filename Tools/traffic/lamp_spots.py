"""Fallback lamp positions for cars whose lamp lenses are baked into one body texture.
Reads Cars/*.bytes (v3), writes Resources/Traffic/lamps.txt: id  hx hy hz  tx ty tz (half x, car space)."""
import io, os, struct, sys, glob
import numpy as np

def body_verts(path):
    b = io.BytesIO(open(path, 'rb').read())
    rs = lambda: b.read(struct.unpack('<H', b.read(2))[0]).decode()
    assert b.read(4) == b'TCAR' and struct.unpack('<i', b.read(4))[0] == 3
    L, W, H, wr, wb = struct.unpack('<5f', b.read(20))
    for _ in range(struct.unpack('<i', b.read(4))[0]):
        rs(); b.read(1); rs(); b.read(2)
    out = []
    for _ in range(struct.unpack('<i', b.read(4))[0]):
        name = rs(); piv = np.array(struct.unpack('<3f', b.read(12)))
        lo = np.array(struct.unpack('<3f', b.read(12))); ext = np.array(struct.unpack('<3f', b.read(12)))
        for _ in range(struct.unpack('<i', b.read(4))[0]):
            mi, nv = struct.unpack('<ii', b.read(8))
            q = np.frombuffer(b.read(nv * 6), '<i2').reshape(-1, 3).astype(float)
            b.read(nv * 3); b.read(nv * 4)
            nf, wide = struct.unpack('<iB', b.read(5)); b.read(nf * (4 if wide else 2))
            if name == 'Body':
                out.append((q + 32768.0) / 65535.0 * ext + lo + piv)
    return L, W, H, np.concatenate(out)

repo = sys.argv[1]
lines = []
for p in sorted(glob.glob(os.path.join(repo, 'Assets/Resources/Traffic/Cars/*.bytes'))):
    cid = os.path.basename(p)[:-6]
    L, W, H, V = body_verts(p)
    res = []
    for front, ylo, yhi in ((True, 0.38, 0.62), (False, 0.45, 0.72)):
        y0 = V[:, 1].min(); hh = V[:, 1].max() - y0
        band = V[(np.abs(V[:, 0]) > 0.22 * W) & (np.abs(V[:, 0]) < 0.42 * W) & (V[:, 1] > y0 + ylo * hh) & (V[:, 1] < y0 + yhi * hh)]
        if len(band) < 10:
            res += [0.33 * W, y0 + 0.5 * hh, (0.5 if front else -0.5) * L]; continue
        z = band[:, 2]
        sel = band[z >= np.percentile(z, 97)] if front else band[z <= np.percentile(z, 3)]
        res += [float(np.median(np.abs(sel[:, 0]))), float(np.median(sel[:, 1])), float(np.median(sel[:, 2]))]
    lines.append(cid + ' ' + ' '.join('%.3f' % v for v in res))
open(os.path.join(repo, 'Assets/Resources/Traffic/lamps.txt'), 'w').write('\n'.join(lines) + '\n')
print('\n'.join(lines))
