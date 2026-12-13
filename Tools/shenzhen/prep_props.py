"""Street-furniture meshes for 深城 from the Grab3D Urban Street Kit (CC0, grab3d.com).

GLB -> Unity coordinates (mirror X, flip winding, v' = 1 - v), true metres (the kit is
authored in metres), decimated for phones, UVs remapped into one 2048 texture atlas.
Writes:
  sz_props.bytes        Resources TextAsset read by ShenzhenBuilder.LoadProps()
  sz_props_a.jpg/_p.jpg atlas albedo / pack (normal XY + roughness), 2048 px

Binary layout (little endian), version 1:
  'SZP1' int32 propCount
  per prop: string name (7-bit length prefix, C# BinaryWriter style) int32 subCount
    per sub: byte kind (0 atlas-textured, 1 flat colour, 2 emissive colour) byte r,g,b
             int32 nv int32 ni  nv*(px py pz nx ny nz u v as float32)  ni*uint16
Prop origins (all in metres, +Z = facing direction):
  lamp_pole  pole base at (0,0,0)                         (street-light body below 7.45 m)
  lamp_head  arm + LED luminaire, pole axis at x=z=0, arm along +Z, y as authored
  sig_head   signal housing centred at (0,0,0), lenses facing +Z
  shelter    bus shelter, centre of footprint at (0,0,0), open side facing +Z
  bollard    base at (0,0,0)
"""
import sys, os, struct, math
import numpy as np
import trimesh
import fast_simplification as fs
from PIL import Image

RAW = sys.argv[1] if len(sys.argv) > 1 else '/workspace/work/szassets/raw'
OUT = sys.argv[2] if len(sys.argv) > 2 else '/workspace/work/szassets/out'
AT = 2048

# atlas rects (x, y, w, h) in pixels, origin top-left
RECTS = {
    'street-light': (0, 0, 1024, 1024),
    'traffic-light': (1024, 0, 1024, 1024),
    'bus-stop-shelter': (0, 1024, 1024, 1024),
    'bollard': (1024, 1536, 512, 512),
    'bus-stop-shelter#bench': (1536, 1536, 512, 512),
}


def load(name):
    sc = trimesh.load(f'{RAW}/g3d/{name}.glb', force='scene')
    out = []
    for node in sc.graph.nodes_geometry:
        T, gn = sc.graph[node]
        g = sc.geometry[gn]
        v = trimesh.transform_points(g.vertices, T)
        n = trimesh.transform_points(g.vertex_normals, T, translate=False)
        uv = np.asarray(g.visual.uv, np.float64) if getattr(g.visual, 'uv', None) is not None else None
        out.append(dict(name=gn, v=v, n=n, uv=uv, f=np.asarray(g.faces, np.int64), mat=g.visual.material))
    return out


def to_unity(v, n, f, uv):
    v = v.copy(); n = n.copy(); v[:, 0] *= -1; n[:, 0] *= -1
    f = f[:, ::-1].copy()
    if uv is not None:
        uv = uv.copy(); uv[:, 1] = 1.0 - uv[:, 1]
    return v, n, f, uv


def decimate(v, n, f, uv, target, border=True, drop_small=0.0):
    """Quadric decimation on the position-welded mesh (borders preserved), then
    un-weld: every output corner takes the uv/normal of the original vertex at that
    spot whose normal best matches the output face, so UV seams and hard edges survive."""
    if uv is None:
        uv = np.zeros((len(v), 2))
    if len(f) <= target:
        return v, n, f, uv
    key = np.round(v / 1e-4).astype(np.int64)
    _, wid, inv = np.unique(key, axis=0, return_index=True, return_inverse=True)
    inv = inv.reshape(-1)
    wv = v[wid]
    wf = inv[f]
    good = (wf[:, 0] != wf[:, 1]) & (wf[:, 1] != wf[:, 2]) & (wf[:, 0] != wf[:, 2])
    wf = wf[good]
    if drop_small > 0:
        # remove tiny loose parts (bolt heads etc.): they block decimation and vanish at game distance
        from scipy.sparse import coo_matrix
        from scipy.sparse.csgraph import connected_components
        e = np.concatenate([wf[:, [0, 1]], wf[:, [1, 2]]])
        A = coo_matrix((np.ones(len(e)), (e[:, 0], e[:, 1])), shape=(len(wv), len(wv)))
        nc, lab = connected_components(A, directed=False)
        lo = np.full((nc, 3), np.inf); hi = np.full((nc, 3), -np.inf)
        np.minimum.at(lo, lab, wv); np.maximum.at(hi, lab, wv)
        big = (hi - lo).max(1) >= drop_small
        wf = wf[big[lab[wf[:, 0]]]]
    red = 1.0 - target / len(wf)
    if red <= 0:
        return v, n, f, uv
    _, _, coll = fs.simplify(wv.astype(np.float64), wf.astype(np.int32), target_reduction=red, agg=4.0,
                             return_collapses=True, preserve_border=border)
    p2, t2, mapping = fs.replay_simplification(wv.astype(np.float64), wf.astype(np.int32), coll)
    t2 = np.asarray(t2, np.int64)
    # candidates per output vertex: original vertices whose welded vertex maps to it
    out_of_orig = mapping[inv]
    order = np.argsort(out_of_orig)
    starts = np.searchsorted(out_of_orig[order], np.arange(len(p2) + 1))
    fn = np.cross(p2[t2[:, 1]] - p2[t2[:, 0]], p2[t2[:, 2]] - p2[t2[:, 0]])
    fn /= np.linalg.norm(fn, axis=1, keepdims=True) + 1e-12
    newv, newn, newuv, index = [], [], [], {}
    F = np.zeros_like(t2)
    for fi in range(len(t2)):
        for c in range(3):
            j = t2[fi, c]
            cand = order[starts[j]:starts[j + 1]]
            if len(cand) == 0:
                k = -1
            else:
                k = cand[np.argmax(n[cand] @ fn[fi])]
            kk = (j, k)
            if kk not in index:
                index[kk] = len(newv)
                newv.append(p2[j]); newn.append(n[k] if k >= 0 else fn[fi]); newuv.append(uv[k] if k >= 0 else (0, 0))
            F[fi, c] = index[kk]
    return np.array(newv), np.array(newn), F, np.array(newuv)


def tex_of(mat, key):
    t = getattr(mat, key, None)
    return t.convert('RGB') if t is not None else None


def pack_rect(atlas_a, atlas_p, rect, mat):
    x, y, w, h = rect
    a = tex_of(mat, 'baseColorTexture'); mr = tex_of(mat, 'metallicRoughnessTexture'); nm = tex_of(mat, 'normalTexture')
    a = np.asarray(a.resize((w, h), Image.LANCZOS), np.float32) / 255
    if mr is not None:
        mr = np.asarray(mr.resize((w, h), Image.LANCZOS), np.float32) / 255
        rough = mr[..., 1]
    else:
        rough = np.full((h, w), 0.6, np.float32)
    if nm is not None:
        nm = np.asarray(nm.resize((w, h), Image.LANCZOS), np.float32) / 255
    else:
        nm = np.zeros((h, w, 3), np.float32) + [0.5, 0.5, 1.0]
    atlas_a[y:y + h, x:x + w] = a
    atlas_p[y:y + h, x:x + w, 0] = nm[..., 0]
    atlas_p[y:y + h, x:x + w, 1] = nm[..., 1]
    atlas_p[y:y + h, x:x + w, 2] = rough


def remap_uv(uv, rect):
    x, y, w, h = rect
    # uv already in Unity convention (v up); atlas rect is top-left origin
    u = (x + uv[:, 0].clip(0, 1) * w) / AT
    v = 1.0 - (y + (1.0 - uv[:, 1].clip(0, 1)) * h) / AT
    return np.stack([u, v], 1)


def sub_of(parts, sel, rect, target, kind=0, color=(255, 255, 255), offset=(0, 0, 0), face_filter=None, border=True, drop_small=0.0):
    V, N, F, UV = [], [], [], []
    base = 0
    for p in parts:
        if not sel(p['name']):
            continue
        v, n, f, uv = to_unity(p['v'], p['n'], p['f'], p['uv'])
        if face_filter is not None:
            keep = face_filter(v[f])
            f = f[keep]
            used = np.unique(f)
            remap = -np.ones(len(v), np.int64); remap[used] = np.arange(len(used))
            v, n, f = v[used], n[used], remap[f]
            uv = uv[used] if uv is not None else None
        V.append(v); N.append(n); F.append(f + base); UV.append(uv if uv is not None else np.zeros((len(v), 2)))
        base += len(v)
    if not V:
        return None
    v = np.concatenate(V); n = np.concatenate(N); f = np.concatenate(F); uv = np.concatenate(UV)
    n0 = len(f)
    v, n, f, uv = decimate(v, n, f, uv, target, border, drop_small)
    v = v + np.asarray(offset)
    n = n / (np.linalg.norm(n, axis=1, keepdims=True) + 1e-9)
    uv2 = remap_uv(uv, rect) if kind == 0 else np.zeros((len(v), 2))
    print('   sub kind=%d tris %d -> %d verts %d' % (kind, n0, len(f), len(v)))
    assert len(v) < 65535
    return dict(kind=kind, color=color, v=v.astype(np.float32), n=n.astype(np.float32), uv=uv2.astype(np.float32), f=f.astype(np.uint16))


def wstr(b, s):
    e = s.encode('utf-8'); assert len(e) < 128
    b += bytes([len(e)]) + e


def main():
    os.makedirs(OUT, exist_ok=True)
    atlas_a = np.zeros((AT, AT, 3), np.float32) + 0.5
    atlas_p = np.zeros((AT, AT, 3), np.float32) + [0.5, 0.5, 0.6]
    props = []

    sl = load('street-light')
    body = [p for p in sl if p['name'].endswith('_body')][0]
    pack_rect(atlas_a, atlas_p, RECTS['street-light'], body['mat'])
    POLE_Z = 0.90     # authored pole axis at z = -0.9 (glTF); Unity mirrors only x
    props.append(('lamp_pole', [sub_of(sl, lambda n: n.endswith('_body'), RECTS['street-light'], 420, offset=(0, 0, POLE_Z),
                                       face_filter=lambda c: c[:, :, 1].min(1) < 7.40)]))
    props.append(('lamp_head', [sub_of(sl, lambda n: n.endswith('_body'), RECTS['street-light'], 360, offset=(0, 0, POLE_Z), border=False, drop_small=0.03,
                                       face_filter=lambda c: c[:, :, 1].min(1) >= 7.40),
                                sub_of(sl, lambda n: 'led' in n, None, 40, kind=2, color=(255, 246, 225), offset=(0, 0, POLE_Z))]))

    tl = load('traffic-light')
    tbody = [p for p in tl if p['name'].endswith('_body')][0]
    pack_rect(atlas_a, atlas_p, RECTS['traffic-light'], tbody['mat'])
    HC = (0.0, -2.75, -0.03)
    props.append(('sig_head', [sub_of(tl, lambda n: n.endswith('_body'), RECTS['traffic-light'], 420, offset=HC, border=False, drop_small=0.03, face_filter=lambda c: c[:, :, 1].min(1) > 1.90),
                               sub_of(tl, lambda n: 'lens_red' in n, None, 48, kind=1, color=(120, 14, 10), offset=HC),
                               sub_of(tl, lambda n: 'lens_yellow' in n, None, 48, kind=1, color=(120, 70, 8), offset=HC),
                               sub_of(tl, lambda n: 'lens_green' in n, None, 48, kind=2, color=(40, 235, 120), offset=HC)]))

    bs = load('bus-stop-shelter')
    sbody = [p for p in bs if p['name'].endswith('_body')][0]
    bench = [p for p in bs if p['name'].endswith('_bench')][0]
    pack_rect(atlas_a, atlas_p, RECTS['bus-stop-shelter'], sbody['mat'])
    pack_rect(atlas_a, atlas_p, RECTS['bus-stop-shelter#bench'], bench['mat'])
    props.append(('shelter', [sub_of(bs, lambda n: n.endswith('_body'), RECTS['bus-stop-shelter'], 1400, drop_small=0.04),
                              sub_of(bs, lambda n: n.endswith('_bench'), RECTS['bus-stop-shelter#bench'], 220),
                              sub_of(bs, lambda n: 'info_light' in n, None, 12, kind=2, color=(235, 240, 230))]))

    # guard-rail / metal-railing were tried too: their bolt-heavy meshes stop decimating at
    # ~1.4k tris per 4 m segment, too heavy for km-long runs on a phone, so continuous runs
    # stay extruded in ShenzhenBuilder (W-beam / median fence) with the PBR steel material.
    for nm, key, tgt in [('bollard', 'bollard', 160)]:
        pp = load(key)
        pack_rect(atlas_a, atlas_p, RECTS[key], pp[0]['mat'])
        props.append((nm, [sub_of(pp, lambda n: True, RECTS[key], tgt, border=(nm == 'bollard'), drop_small=(0.06 if nm != 'bollard' else 0.0))]))

    b = bytearray(b'SZP1') + struct.pack('<i', len(props))
    for name, subs in props:
        subs = [s for s in subs if s is not None]
        wstr(b, name); b += struct.pack('<i', len(subs))
        for s in subs:
            b += bytes([s['kind']]) + bytes(s['color'])
            b += struct.pack('<ii', len(s['v']), s['f'].size)
            inter = np.concatenate([s['v'], s['n'], s['uv']], 1).astype('<f4')
            b += inter.tobytes()
            b += s['f'].reshape(-1).astype('<u2').tobytes()
        print(name, 'tris', sum(s['f'].shape[0] for s in subs),
              'bounds', np.round(np.concatenate([s['v'] for s in subs]).min(0), 2), np.round(np.concatenate([s['v'] for s in subs]).max(0), 2))
    open(f'{OUT}/sz_props.bytes', 'wb').write(bytes(b))
    Image.fromarray((np.clip(atlas_a, 0, 1) * 255 + .5).astype(np.uint8)).save(f'{OUT}/sz_props_a.jpg', quality=88, optimize=True)
    Image.fromarray((np.clip(atlas_p, 0, 1) * 255 + .5).astype(np.uint8)).save(f'{OUT}/sz_props_p.jpg', quality=92, optimize=True)
    print('props bytes', len(b))


if __name__ == '__main__':
    main()
