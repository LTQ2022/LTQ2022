"""深城 residential buildings from tevy.dev CC0 models (https://tevy.dev, CC0 1.0):
  korean-apartment-tower  (LOD1 near / LOD2 far)  -> residential towers (slot type 'residential')
  korean-villa-block      (LOD1)                  -> urban-village house upper floors (re-tiled walls)
  mixed-tenant-block      (LOD1)                  -> urban-village house ground floor shops + a second house type

The GLBs ship meshopt/KTX2 compressed; Tools/shenzhen/tevy_decode.mjs (gltf-transform + three's
basis transcoder) turns them into plain GLBs first. This script cuts the models into floors and
bays (meshcut.py), recombines them to each slot's real size (floors ~2.95-3.0 m), packs the three
models' texture rows into one atlas (sz_bld_rs) so every house and tower draws with one material,
and appends the meshes/placements to sz_buildings.bytes (written by prep_buildings.py, see there
for the format; mats 6 = sz_bld_rs, 7 = sz_bld_rs dark-tinted 'lit' windows, 8 = tower far LOD
(sz_bld_rsf, merged into the far chunks)).

usage: imported by prep_buildings.py (build_res_towers / build_tevy_houses)
"""
import os, sys, math
import numpy as np
import trimesh
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import meshcut as mc

TEVY = os.environ.get('TEVY_DIR', '/workspace/work/tevy/dec')
MAT_RS, MAT_RS_DARK, MAT_RS_FAR = 6, 7, 8

# atlas rows (Unity v, bottom origin) each model's used texture band is moved to
ATLAS = {'villa': 0.0, 'tenant': 0.225, 'tower': 0.565}
BAND = {'villa': 0.2175, 'tenant': 0.3345, 'tower': 0.327}


def load_glb(path, rot180=False, vofs=None):
    """-> (soup normal, soup lit) in Unity axes (x mirrored), uv moved into the shared atlas."""
    sc = trimesh.load(path, force='scene')
    outs = {False: [], True: []}
    for node in sc.graph.nodes_geometry:
        T, gn = sc.graph[node]
        g = sc.geometry[gn]
        v = trimesh.transform_points(g.vertices, T)
        n = trimesh.transform_points(g.vertex_normals, T, translate=False)
        n /= np.linalg.norm(n, axis=1, keepdims=True) + 1e-12
        uv = np.asarray(g.visual.uv, np.float64).copy()       # trimesh: v up (bottom origin) like Unity
        f = np.asarray(g.faces, np.int64)
        v = v.copy(); v[:, 0] *= -1; n = n.copy(); n[:, 0] *= -1
        f = f[:, ::-1].copy()
        if rot180:
            v[:, 0] *= -1; v[:, 2] *= -1; n[:, 0] *= -1; n[:, 2] *= -1
        if vofs is not None:
            uv[:, 1] += vofs
            uv[:, 0] *= 0.5                                   # left half of the 2048 x 1024 atlas
        lit = 'lit' in gn
        outs[lit].append(mc.soup(v, n, uv, f))
    return mc.cat(*outs[False]), mc.cat(*outs[True])


def tex_layers(path):
    sc = trimesh.load(path, force='scene')
    m = list(sc.geometry.values())[0].visual.material
    col = np.asarray(m.baseColorTexture.convert('RGB'), np.float32) / 255
    nrm = np.asarray(m.normalTexture.convert('RGB'), np.float32) / 255
    orm = np.asarray(m.metallicRoughnessTexture.convert('RGB'), np.float32) / 255
    return col, nrm, orm


def make_atlas(out_dir):
    """sz_bld_rs_a/_p (2048 x 1024).
    left half (u 0-0.5): the used bottom band of each tevy model texture, stacked (tower texture
      for the residential towers; villa/tenant swatches - windows, AC units, shutters, shop interiors,
      signs, doors - used by ShenzhenBuilder's procedural urban-village houses, R_* rects there).
    u 0.50-0.75: ceramic facade tile, 4 m x 8 m, wraps vertically (house walls)
    u 0.75-1.00: painted plaster, 4 m x 8 m, wraps vertically (house walls)"""
    A = np.zeros((1024, 2048, 3), np.float32); P = np.zeros((1024, 2048, 3), np.float32)
    P[..., 0] = 0.5; P[..., 1] = 0.5; P[..., 2] = 0.8
    for key, fn in (('villa', 'korean-villa-block_lod1.glb'), ('tenant', 'mixed-tenant-block_lod1.glb'), ('tower', 'korean-apartment-tower_lod1.glb')):
        col, nrm, orm = tex_layers(f'{TEVY}/{fn}')
        h = int(math.ceil(BAND[key] * 1024))
        src_rows = slice(1024 - h, 1024)
        o = int(round(ATLAS[key] * 1024))
        dst = slice(1024 - o - h, 1024 - o)
        A[dst, :1024] = col[src_rows]
        P[dst, :1024, 0] = nrm[src_rows, :, 0]; P[dst, :1024, 1] = nrm[src_rows, :, 1]
        P[dst, :1024, 2] = np.clip(orm[src_rows, :, 1], 0.05, 1.0)
    raw = os.environ.get('SZ_RAW', '/workspace/work/szassets/raw')
    for k, (name, mean, tint) in enumerate((('rectangular_facade_tiles', 0.84, (1.0, 0.99, 0.97)), ('beige_wall_001', 0.80, (1.0, 0.98, 0.95)))):
        d = f'{raw}/ph/{name}/{name}'
        c = np.asarray(Image.open(d + '_diff_1k.jpg').convert('RGB').resize((128, 128) if k == 0 else (256, 256), Image.LANCZOS), np.float32) / 255
        nn = np.asarray(Image.open(d + '_nor_gl_1k.jpg').convert('RGB').resize(c.shape[:2][::-1], Image.LANCZOS), np.float32) / 255
        rr = np.asarray(Image.open(d + '_arm_1k.jpg').convert('RGB').resize(c.shape[:2][::-1], Image.LANCZOS), np.float32) / 255
        l = c @ np.array([0.299, 0.587, 0.114], np.float32)
        l = (l - l.mean()) / (l.std() + 1e-4)
        g = mean * (1 + (0.035 if k == 0 else 0.05) * np.clip(l, -2.5, 2.5))
        reps = (1024 // c.shape[0], 512 // c.shape[1])
        g = np.tile(g, reps); nn = np.tile(nn, reps + (1,)); rr = np.tile(rr[..., 1], reps)
        # rain streaks under sills (periodic in v so the column wraps)
        rng = np.random.default_rng(7 + k)
        yy = np.arange(1024)[:, None] / 1024.0
        for _ in range(30):
            x = rng.integers(0, 512); w = rng.integers(2, 10); y0 = rng.uniform(0, 1); ln = rng.uniform(0.04, 0.2)
            dy = (y0 - yy) % 1.0
            g[:, max(0, x - w):x + w] -= 0.05 * (np.clip(1 - dy / ln, 0, 1) * (dy < ln))
        x0 = 1024 + 512 * k
        A[:, x0:x0 + 512] = np.clip(g[..., None] * np.array(tint), 0, 1)
        P[:, x0:x0 + 512, 0] = 0.5 + (nn[..., 0] - 0.5) * 0.7; P[:, x0:x0 + 512, 1] = 0.5 + (nn[..., 1] - 0.5) * 0.7
        P[:, x0:x0 + 512, 2] = np.clip(0.55 + 0.35 * rr, 0.4, 0.95)
    Image.fromarray((np.clip(A, 0, 1) * 255 + .5).astype(np.uint8)).save(f'{out_dir}/sz_bld_rs_a.png')
    Image.fromarray((np.clip(P, 0, 1) * 255 + .5).astype(np.uint8)).save(f'{out_dir}/sz_bld_rs_p.png')
    return A, P


def retile_brick(col):
    """the villa's red-brick swatch (bottom-left of its texture) -> off-white ceramic facade tile,
    the usual Shenzhen urban-village finish (Poly Haven rectangular_facade_tiles, CC0, re-toned)."""
    out = col.copy()
    mask = np.zeros(col.shape[:2], bool)
    mask[897:1024, 0:207] = True          # the brick swatch (image rows/cols of the 1024 texture)
    raw = os.environ.get('SZ_RAW', '/workspace/work/szassets/raw')
    t = Image.open(f'{raw}/ph/rectangular_facade_tiles/rectangular_facade_tiles_diff_1k.jpg').convert('L').resize((120, 120), Image.LANCZOS)
    t = np.asarray(t, np.float32) / 255
    t = (t - t.mean()) / (t.std() + 1e-4)
    tile = np.tile(t, (12, 12))[:1024, :1024]
    base = np.array([0.86, 0.84, 0.80], np.float32)
    rep = base[None, None, :] * (1.0 + 0.04 * np.clip(tile, -2.5, 2.5))[..., None]
    out[mask] = rep[mask]
    return out


# ------------------------------------------------------------------ composition helpers
def shift(s, d):
    return dict(P=s['P'] + np.asarray(d, np.float64), N=s['N'], U=s['U'])


def scale(s, k):
    k = np.asarray(k, np.float64)
    N = s['N'] / k; N /= np.linalg.norm(N, axis=2, keepdims=True) + 1e-12
    return dict(P=s['P'] * k, N=N, U=s['U'])


def stack_axis(s, axis, cuts, seq):
    """cuts: sorted interior cut positions c0<c1<..; pieces i = [c_{i-1}, c_i] (open at the ends).
    seq: piece indices laid out contiguously from the start of piece seq[0]. Returns soup, (start, end)."""
    edges = [None] + list(cuts) + [None]
    P = s['P'][:, :, axis]
    lo_all, hi_all = float(P.min()), float(P.max())
    ext = [(lo_all if edges[i] is None else edges[i], hi_all if edges[i + 1] is None else edges[i + 1]) for i in range(len(edges) - 1)]
    pieces = {}
    out = []
    cur = ext[seq[0]][0]
    for i in seq:
        if i not in pieces:
            pieces[i] = mc.slab(s, axis, edges[i], edges[i + 1])
        lo, hi = ext[i]
        d = [0.0, 0.0, 0.0]; d[axis] = cur - lo
        out.append(shift(pieces[i], d))
        cur += hi - lo
    return mc.cat(*out), (ext[seq[0]][0], cur)


def centre_xz(s):
    P = s['P'].reshape(-1, 3)
    lo, hi = P.min(0), P.max(0)
    return shift(s, (-(lo[0] + hi[0]) / 2, -lo[1], -(lo[2] + hi[2]) / 2))


def view(out, soups, atlas_png):
    """debug render (glbview) of soups textured with the atlas."""
    sys.path.insert(0, '/workspace/work/tools')
    import glbview as G
    tex = np.asarray(Image.open(atlas_png).convert('RGB'), np.float32) / 255
    parts = []
    for s in soups:
        v, n, uv, f = mc.to_indexed(s)
        parts.append((v, f, uv, tex, None))
    allv = np.concatenate([p[0] for p in parts]); lo, hi = allv.min(0), allv.max(0)
    cx, cz = (lo[0] + hi[0]) / 2, (lo[2] + hi[2]) / 2; hgt = hi[1] - lo[1]
    car = (cx - 3.5, lo[2] - 4)
    a = G.render(parts, np.array([cx + 6, 1.4, lo[2] - 12]), np.array([cx - 2, min(hgt * 0.35, 25), lo[2]]), 640, 480, 70, car)
    d = max(hgt, hi[0] - lo[0]) * 1.4
    b = G.render(parts, np.array([cx + d * 0.6, hgt * 0.6, lo[2] - d * 0.8]), np.array([cx, hgt * 0.45, cz]), 640, 480, 50, car)
    c = G.render(parts, np.array([cx - d * 0.6, hgt * 0.5, hi[2] + d * 0.8]), np.array([cx, hgt * 0.45, cz]), 640, 480, 50, car)
    Image.fromarray((np.concatenate([a, b, c], 1) * 255).astype(np.uint8)).save(out)


# ================================================================== residential towers
TW_YB, TW_P, TW_YT = 6.9, 2.8, 54.5          # bottom cut (lobby + half floor), floor pitch, crown cut (model m)
TW_XCUT = (-9.0, -3.0, 3.0, 9.0)             # two 6 m (2-bay) strips either side of the entrance bay are dropped: 42.2 -> 30.2 m
TW_XSEQ = [0, 2, 4]
TW_NTYP = int(round((TW_YT - TW_YB) / TW_P))  # 17 typical floor pieces in the model
MID_CHUNK = 8


def tower_soups(lod):
    fn = f'{TEVY}/korean-apartment-tower_{lod}.glb'
    if lod == 'lod2':
        s, l = load_glb(fn, rot180=True)
        return mc.cat(s, l), None
    return load_glb(fn, rot180=True, vofs=ATLAS['tower'])


def narrow(s):
    out, _ = stack_axis(s, 0, TW_XCUT, TW_XSEQ)
    P = out['P'][:, :, 0]
    return shift(out, (-(P.min() + P.max()) / 2, 0, 0))


def floor_seq(k):
    """typical-floor piece indices (1..17) for a tower of k typical floors: the model's own
    sequence with a low floor repeated, so the side graphics stay near the top."""
    if k <= TW_NTYP:
        return list(range(1, k + 1))
    return [1, 2, 3, 4] + [5] * (k - TW_NTYP + 1) + list(range(6, TW_NTYP + 1))


def y_pieces(s):
    cuts = [TW_YB + TW_P * j for j in range(TW_NTYP + 1)]
    edges = [None] + cuts + [None]
    return {i: mc.slab(s, 1, edges[i], edges[i + 1]) for i in range(len(edges) - 1)}, cuts


def piece_y0(i, cuts):
    return 0.0 if i == 0 else cuts[i - 1]


def compose(pieces, cuts, seq, y_start):
    out = []; y = y_start
    for i in seq:
        y0 = piece_y0(i, cuts)
        y1 = cuts[i] if i < len(cuts) else None
        out.append(shift(pieces[i], (0, y - y0, 0)))
        y += (y1 - y0) if y1 is not None else 0.0
    return mc.cat(*out), y


def build_res_towers(slots, MO, placements, out_dir):
    import prep_props
    make_atlas(out_dir)
    # far atlas = the LOD2 model's own baked texture
    sc = trimesh.load(f'{TEVY}/korean-apartment-tower_lod2.glb', force='scene')
    m = list(sc.geometry.values())[0].visual.material
    col = np.asarray(m.baseColorTexture.convert('RGB'), np.float32) / 255
    nrm = np.asarray(m.normalTexture.convert('RGB'), np.float32) / 255 if m.normalTexture is not None else None
    orm = np.asarray(m.metallicRoughnessTexture.convert('RGB'), np.float32) / 255 if m.metallicRoughnessTexture is not None else None
    pk = np.zeros(col.shape, np.float32); pk[..., 0] = 0.5; pk[..., 1] = 0.5; pk[..., 2] = 0.8
    if nrm is not None and nrm.shape == col.shape:
        pk[..., 0] = nrm[..., 0]; pk[..., 1] = nrm[..., 1]
    if orm is not None and orm.shape[:2] == col.shape[:2]:
        pk[..., 2] = np.clip(orm[..., 1], 0.05, 1)
    Image.fromarray((col * 255 + .5).astype(np.uint8)).save(f'{out_dir}/sz_bld_rsf_a.png')
    Image.fromarray((pk * 255 + .5).astype(np.uint8)).save(f'{out_dir}/sz_bld_rsf_p.png')

    near_s, near_l = tower_soups('lod1')
    near_s, near_l = narrow(near_s), narrow(near_l)
    pn, cuts = y_pieces(near_s)
    pl, _ = y_pieces(near_l)

    P = near_s['P'].reshape(-1, 3)
    W0, D0, H0 = np.ptp(P[:, 0]), np.ptp(P[:, 2]), P[:, 1].max()
    zc = 0.0                                      # slab centred (the entrance canopy sticks out in front)
    D0 = 2 * 6.68
    print('res tower model (narrowed)', round(W0, 2), round(D0, 2), round(H0, 2), 'typical pieces', TW_NTYP)
    TOP = TW_NTYP + 1
    crown_h = H0 - TW_YT

    def near_mesh(name, seq, y_start):
        if name in MO.index:
            return MO.index[name]
        a, _ = compose(pn, cuts, seq, y_start)
        b, _ = compose(pl, cuts, seq, y_start)
        a = shift(a, (0, 0, -zc)); b = shift(b, (0, 0, -zc))
        return MO.add(name, [(MAT_RS, a), (MAT_RS_DARK, b)])

    cache_far = {}
    n = 0
    for sl in slots:
        if sl['type'] != 'residential':
            continue
        sy = 2.95 / TW_P
        k = int(round((sl['h'] / sy - TW_YB - crown_h) / TW_P))
        k = max(TW_NTYP, k)
        sx = sl['w'] / W0; sz = sy                     # slab keeps its real depth (~14 m) inside the 18 m plot
        seq = floor_seq(k)
        # near: base (bottom + first 4 floors), shared mid chunks of MID_CHUNK floors, top (rest + crown)
        parts = []
        base_seq = [0] + seq[:4]
        rest = seq[4:]
        parts.append((near_mesh('rs_base', base_seq, 0.0), (0.0, 0.0, 0.0), (sx, sy, sz)))
        y = TW_YB + 4 * TW_P
        # the repeated low floor (5) fills the middle: chunks of identical floors share one mesh
        lead = 0
        while lead < len(rest) and rest[lead] == 5:
            lead += 1
        for _ in range(lead // MID_CHUNK):
            parts.append((near_mesh('rs_mid%d' % MID_CHUNK, [5] * MID_CHUNK, 0.0), (0.0, y * sy, 0.0), (sx, sy, sz)))
            rest = rest[MID_CHUNK:]; y += MID_CHUNK * TW_P
        top_seq = rest + [TOP]
        parts.append((near_mesh('rs_top%d' % len(rest), top_seq, 0.0), (0.0, y * sy, 0.0), (sx, sy, sz)))
        # far: per-floor quads on the shell planes, textured from the LOD2 model's baked face images
        if k not in cache_far:
            cache_far[k] = MO.add('rs_far%d' % k, [(MAT_RS_FAR, far_box(seq, zc))])
        parts.append((cache_far[k], (0.0, 0.0, 0.0), (sx, sy, sz)))
        top = (TW_YB + k * TW_P + crown_h) * sy
        placements.append((sl['id'], 2, top, parts))
        n += 1
    tn = sum(MO.tris(MO.index[nm]) for nm in MO.index if nm.startswith('rs_') and not nm.startswith('rs_far'))
    print('res towers', n, 'near meshes', [(nm, MO.tris(MO.index[nm])) for nm in MO.index if nm.startswith('rs_')])


# LOD2 face images (uv = a * coord + b, v = c * y + d), measured on the model's full-face shell quads
FACE_UV = {'back': (0.00578, 0.12551), 'front': (-0.00578, 0.37655), 'sideL': (0.00576, 0.54103), 'sideR': (-0.00578, 0.61881)}
FACE_V = (-0.00578, 0.33806)
SHELL_Z, SHELL_X, SHELL_TOP = 6.0, 21.0, 57.8


def far_box(seq, zc):
    """far-LOD tower: shell planes split per floor band and x piece so each band maps the
    LOD2 face image of the model floor it stands for (the same floor sequence as the near model)."""
    P, U, F = [], [], []
    def quad(p0, p1, p2, p3, uv):
        i = len(P); P.extend([p0, p1, p2, p3]); U.extend(uv); F.extend([(i, i + 1, i + 2), (i, i + 2, i + 3)])
    # y bands: (world y0, world y1, model y0)
    bands = [(0.0, TW_YB, 0.0)]
    y = TW_YB
    for i in seq:
        bands.append((y, y + TW_P, TW_YB + TW_P * (i - 1))); y += TW_P
    bands.append((y, y + (SHELL_TOP - TW_YT), TW_YT)); ytop = y + (SHELL_TOP - TW_YT)
    # x pieces of the narrowed slab: (model x0, model x1, world x0)
    edges = [-SHELL_X] + list(TW_XCUT) + [SHELL_X]
    xs = []; cur = None
    for j in TW_XSEQ:
        x0, x1 = edges[j], edges[j + 1]
        if cur is None:
            cur = x0
        xs.append((x0, x1, cur)); cur += x1 - x0
    xoff = -(xs[0][2] + cur) / 2
    hw = (cur - xs[0][2]) / 2
    V = lambda my: FACE_V[0] * my + FACE_V[1]
    for (wy0, wy1, my0) in bands:
        my1 = my0 + (wy1 - wy0)
        for (mx0, mx1, wx0) in xs:
            wx1 = wx0 + (mx1 - mx0)
            ax, bx = wx0 + xoff, wx1 + xoff
            a, b = FACE_UV['front']
            quad((ax, wy0, -SHELL_Z), (bx, wy0, -SHELL_Z), (bx, wy1, -SHELL_Z), (ax, wy1, -SHELL_Z),
                 [(a * mx0 + b, V(my0)), (a * mx1 + b, V(my0)), (a * mx1 + b, V(my1)), (a * mx0 + b, V(my1))])
            a, b = FACE_UV['back']
            quad((bx, wy0, SHELL_Z), (ax, wy0, SHELL_Z), (ax, wy1, SHELL_Z), (bx, wy1, SHELL_Z),
                 [(a * mx1 + b, V(my0)), (a * mx0 + b, V(my0)), (a * mx0 + b, V(my1)), (a * mx1 + b, V(my1))])
        for side, xx, sgn in (('sideL', -hw, -1), ('sideR', hw, 1)):
            a, b = FACE_UV[side]
            z0, z1 = (SHELL_Z, -SHELL_Z) if sgn < 0 else (-SHELL_Z, SHELL_Z)
            quad((xx, wy0, z0), (xx, wy0, z1), (xx, wy1, z1), (xx, wy1, z0),
                 [(a * z0 + b, V(my0)), (a * z1 + b, V(my0)), (a * z1 + b, V(my1)), (a * z0 + b, V(my1))])
    # roof
    ru = (0.12, V(TW_YB * 0.5))
    quad((-hw, ytop, -SHELL_Z), (-hw, ytop, SHELL_Z), (hw, ytop, SHELL_Z), (hw, ytop, -SHELL_Z), [ru] * 4)
    P = np.array(P, np.float64); U = np.array(U, np.float64); F = np.array(F, np.int64)
    fn = np.cross(P[F[:, 1]] - P[F[:, 0]], P[F[:, 2]] - P[F[:, 0]])
    fn /= np.linalg.norm(fn, axis=1, keepdims=True) + 1e-12
    c = np.array([0.0, ytop * 0.5, 0.0])
    out = ((P[F].mean(1) - c) * fn).sum(1) < 0
    F[out] = F[out][:, ::-1]; fn[out] *= -1
    N = np.repeat(fn, 3, 0).reshape(-1, 3, 3)
    return dict(P=P[F], N=N, U=U[F])
