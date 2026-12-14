"""Building models for 深城 (credits: Assets/Resources/Shenzhen/ATTRIBUTION.txt).

Shipped inputs:
  free__atlanta_corperate_office_building/  [FREE] Atlanta, Corperate Office Building (99.Miles, CC BY 4.0),
                                            Sketchfab glTF "converted" zip unzipped into <raw>/<dir>/scene.gltf
  tevy.dev Korean Apartment Tower / Korean Villa Block / Mixed Tenant Block (CC0) -> prep_tevy.py
NOT shipped any more (build_houses / build_monster below are kept for reference only and are not
called; the textures they wrote were removed): LOW POLY - ASIAN TOWER BLOCK, Hong Kong monster
building 1/2/3. Village houses are procedural real geometry (ShenzhenVillage.cs).

usage: python3 prep_buildings.py <raw> <out> [<sz_layout.txt>]
Needs numpy, pillow, trimesh, scipy, fast_simplification, numba (szraster bake).

How the models are fitted to the layout's building slots (no visible stretching):
  * Each model is cut into pieces by axis-aligned planes ("27-slice"). A repeatable middle
    bay (x / z) and the typical floor (y) can be repeated or dropped, so one model covers
    many footprints and heights. The residual non-uniform scale is kept <= 15 %; slots the
    model cannot fit that way keep their procedural building.
  * Real-world scale comes from the model's own floor pitch, not from the slot box:
      house  Asian Tower Block: 3.475 model-m floors -> 2.8-3.2 m (village house 农民房);
             its ground-floor door (2.5 model-m) ends up ~2.1-2.3 m, ground floor ~3.6 m.
      tower  Atlanta office: 6.17-unit floors -> 3.9-4.2 m office floors, 18.8-unit bays
             -> ~12 m; lobby ~13 m. Only the podium (lobby + 1.5 floors) and the crown are
             geometry; the shaft between them is a box textured with the tower's own curtain
             wall baked into a facade tile (sz_bld_tw_shaft), so a 600 m tower costs the same
             as a 100 m one.
      monster  the three "monster building" models are near-flat photo reliefs (+-0.13 m),
             so they ship as residential facade tiles (sz_fac_m1..m3), not geometry.
  * The fitting is solved here, per slot id of sz_layout.txt, and stored as placements, so
    the runtime only instantiates (houses: shared variant meshes, one renderer per house)
    or merges (towers) without repeating the math. Re-run this script after
    gen_layout.py changes the slots (ShenzhenBuilder falls back to the procedural building
    for any slot without a placement).

Writes into <out>:
  sz_buildings.bytes        Resources TextAsset read by ShenzhenBuilder.LoadBuildings()
  sz_bld_tw_frame|glass|lobby|shaft _a/_p.jpg   office tower materials
  sz_bld_rs_a/_p, sz_bld_rsf_a/_p (prep_tevy.py)  residential / village atlas, tower far panels

Binary layout (little endian), 'SZB2':
  int32 meshCount
    per mesh: string name, int32 subCount, per sub: byte mat, int32 nv, int32 ni,
              nv*(px py pz nx ny nz u v float32), ni*uint16
              mat: 0 house atlas, 1 tower frame, 2 tower glass, 3 tower lobby, 4 tower shaft,
                   5 tower shaft far-LOD stand-in (podium/crown boxes shown only beyond the model LOD range)
  int32 placementCount
    per placement: int32 slotId, byte kind (0 house = one renderer per slot with a shared
                   mesh, 1 tower = merged into the city chunks), float32 visualHeight,
                   int32 partCount, per part: int32 mesh, float32 ox oy oz, float32 sx sy sz
  Mesh coordinates are slot-local (Unity: x = slot right, z = slot forward, y up from the
  slot base, street front = -z); a part is placed as offset + (scale * v).
"""
import sys, os, struct, math
import numpy as np
import trimesh
from PIL import Image, ImageFilter

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import meshcut as mc

RAW = sys.argv[1] if len(sys.argv) > 1 else '/workspace/work/szb/raw'
OUT = sys.argv[2] if len(sys.argv) > 2 else '/workspace/work/szb/out'
LAYOUT = sys.argv[3] if len(sys.argv) > 3 else os.path.join(HERE, '../../Assets/Resources/Shenzhen/sz_layout.txt')
os.makedirs(OUT, exist_ok=True)

MAT_HOUSE, MAT_TW_FRAME, MAT_TW_GLASS, MAT_TW_LOBBY, MAT_TW_SHAFT, MAT_TW_SHAFT_FAR = 0, 1, 2, 3, 4, 5


# ------------------------------------------------------------------ loading
def load(dirname):
    sc = trimesh.load(f'{RAW}/{dirname}/scene.gltf', force='scene')
    out = []
    for node in sc.graph.nodes_geometry:
        T, gn = sc.graph[node]
        g = sc.geometry[gn]
        if not hasattr(g, 'faces'):
            continue
        v = trimesh.transform_points(g.vertices, T)
        n = trimesh.transform_points(g.vertex_normals, T, translate=False)
        n /= np.linalg.norm(n, axis=1, keepdims=True) + 1e-12
        uv = getattr(g.visual, 'uv', None)
        uv = np.zeros((len(v), 2)) if uv is None else np.asarray(uv, np.float64)
        f = np.asarray(g.faces, np.int64)
        # glTF -> Unity: mirror x, flip winding, v' = 1 - v (same as prep_props.py)
        v = v.copy(); v[:, 0] *= -1; n = n.copy(); n[:, 0] *= -1
        f = f[:, ::-1].copy()
        uv = uv.copy(); uv[:, 1] = 1.0 - uv[:, 1]
        out.append(dict(name=gn, v=v, n=n, uv=uv, f=f, mat=getattr(g.visual, 'material', None)))
    return out


def decimate(v, n, uv, f, target, border, drop_small=0.0):
    import prep_props
    return prep_props.decimate(v, n, f, uv, target, border, drop_small)


# ------------------------------------------------------------------ textures
def img(t, size):
    if t is None:
        return None
    t = t.convert('RGB')
    if isinstance(size, int):
        size = (size, size)
    if t.size != size:
        t = t.resize(size, Image.LANCZOS)
    return np.asarray(t, np.float32) / 255.0


def pack_from(mat, size, rough_default=0.7):
    nm = img(getattr(mat, 'normalTexture', None), size)
    mr = img(getattr(mat, 'metallicRoughnessTexture', None), size)
    shp = (size, size) if isinstance(size, int) else (size[1], size[0])
    p = np.zeros(shp + (3,), np.float32)
    if nm is not None:
        p[..., 0] = nm[..., 0]; p[..., 1] = nm[..., 1]      # same convention as prep_props.py
    else:
        p[..., 0] = 0.5; p[..., 1] = 0.5
    p[..., 2] = mr[..., 1] if mr is not None else rough_default
    return p


def save_pair(name, alb, pack, q=88):
    Image.fromarray((np.clip(alb, 0, 1) * 255 + .5).astype(np.uint8)).save(f'{OUT}/{name}_a.jpg', quality=q, optimize=True)
    Image.fromarray((np.clip(pack, 0, 1) * 255 + .5).astype(np.uint8)).save(f'{OUT}/{name}_p.jpg', quality=92, optimize=True)


def height_pack(h, rough, strength):
    """h: HxW height map (image rows downward); returns pack (normal x, normal y, roughness)."""
    gx = (np.roll(h, -1, 1) - np.roll(h, 1, 1)) * 0.5 * strength
    gy = (np.roll(h, -1, 0) - np.roll(h, 1, 0)) * 0.5 * strength
    nx = -gx; ny = gy
    l = np.sqrt(nx * nx + ny * ny + 1.0)
    return np.stack([nx / l * 0.5 + 0.5, ny / l * 0.5 + 0.5, rough], -1).astype(np.float32)


# ------------------------------------------------------------------ composition
def axis_pieces(soup, axis, intervals):
    """cut soup into the given (lo, hi) intervals along axis (None = open)."""
    return [mc.slab(soup, axis, lo, hi) for lo, hi in intervals]


def place_seq(intervals, seq):
    """intervals: [(lo, hi)] of the pieces; seq: list of piece indices laid out contiguously.
    Returns per-entry shift and the total extent (lo, hi) of the composed run."""
    shifts = []
    cur = intervals[seq[0]][0]
    for i in seq:
        lo, hi = intervals[i]
        shifts.append(cur - lo)
        cur += hi - lo
    return shifts, (intervals[seq[0]][0], cur)


def shift(s, d):
    return dict(P=s['P'] + np.asarray(d, np.float64), N=s['N'], U=s['U'])


class MeshOut:
    def __init__(self):
        self.meshes = []      # (name, [(mat, v, n, uv, f)])
        self.index = {}

    def add(self, name, subs):
        if name in self.index:
            return self.index[name]
        packed = []
        for mat, s in subs:
            if mc.tris(s) == 0:
                continue
            v, n, uv, f = mc.to_indexed(s)
            assert len(v) < 65535, (name, len(v))
            packed.append((mat, v, n, uv, f))
        self.index[name] = len(self.meshes)
        self.meshes.append((name, packed))
        return self.index[name]

    def tris(self, i):
        return sum(len(p[4]) for p in self.meshes[i][1])


def wstr(b, s):
    e = s.encode('utf-8'); assert len(e) < 128
    b += bytes([len(e)]) + e


# ------------------------------------------------------------------ layout
def read_slots():
    slots = []
    for line in open(LAYOUT):
        p = line.split()
        if not p or p[0] != 'S':
            continue
        slots.append(dict(id=int(p[1]), type=p[2], cx=float(p[3]), cz=float(p[4]), w=float(p[5]), d=float(p[6]),
                          yaw=float(p[7]), h=float(p[8]), by=float(p[9])))
    return slots


def hash01(x):
    # same integer hash as ShenzhenBuilder.Hash01 is NOT required here (offline choice only)
    x = (x * 0x9E3779B1) & 0xFFFFFFFF
    x ^= x >> 15
    x = (x * 0x85EBCA77) & 0xFFFFFFFF
    x ^= x >> 13
    return (x & 0xFFFFFF) / float(0x1000000)


# ================================================================== village house
HS_FLOORS = [4.30, 7.80, 11.30, 14.73, 18.23, 21.73, 25.15]   # model floor lines (ground 0-4.3, roof 25.15)
HS_PITCH = 3.475
# repeatable strips, clear of the roof stair house (x 1.8..5.7, z -1..1.6): a 2.8 m wall bay left
# of the front windows (x) and a 3 m side bay (z)
HS_XA, HS_XB, HS_ZA, HS_ZB = -6.2, -3.4, 2.0, 5.0


def house_model():
    parts = load('low_poly_-_asian_tower_block')
    mat = parts[0]['mat']
    pk = pack_from(mat, 1024)
    pk[..., 2] = np.clip(pk[..., 2], 0.55, 1.0)     # plaster/tiles: never mirror-smooth (shader has no metal map)
    save_pair('sz_bld_hs', img(mat.baseColorTexture, 2048), pk)
    shell, detail = [], []
    for p in parts:
        v, n, uv, f = p['v'], p['n'], p['uv'], p['f']
        # turn the windowed face with the entrance door (glTF +x) to the street (-Z): (x, z) -> (-z, x)
        v = np.stack([-v[:, 2], v[:, 1], v[:, 0]], 1); n = np.stack([-n[:, 2], n[:, 1], n[:, 0]], 1)
        if p['name'].startswith('BUILDING'):
            shell.append(mc.soup(v, n, uv, f))
        elif p['name'].startswith('AIR_CON'):
            v, n, f, uv = decimate(v, n, uv, f, 1100, True)
            detail.append(mc.soup(v, n, uv, f))
        else:      # SIGNS: 2-triangle cards
            detail.append(mc.soup(v, n, uv, f))
    soup = mc.cat(*(shell + detail))
    P = mc.cat(*shell)['P'].reshape(-1, 3)
    lo, hi = P.min(0), P.max(0)
    return soup, lo, hi


def house_variant(soup, lo, hi, kx, kz, floors):
    """compose a house of 1 + floors + roof in model metres, centred on x/z, y from 0."""
    yint = [(None, HS_FLOORS[0])] + [(HS_FLOORS[i], HS_FLOORS[i + 1]) for i in range(6)] + [(HS_FLOORS[6], None)]
    ylen = [(HS_FLOORS[0] - 0.0)] + [HS_FLOORS[i + 1] - HS_FLOORS[i] for i in range(6)]
    ys = [0] + [1 + min(i, 5) for i in range(floors)] + [7]
    out = []
    y = 0.0
    for iy in ys:
        piece = mc.slab(soup, 1, *yint[iy])
        y0 = 0.0 if iy == 0 else HS_FLOORS[iy - 1]
        out.append(shift(piece, (0, y - y0, 0)))
        if iy < 7:
            y += (HS_FLOORS[0] if iy == 0 else HS_FLOORS[iy] - HS_FLOORS[iy - 1])
    s = mc.cat(*out)
    top = y + (hi[1] - HS_FLOORS[6])
    for axis, (A, B), k, (L, H) in ((0, (HS_XA, HS_XB), kx, (lo[0], hi[0])), (2, (HS_ZA, HS_ZB), kz, (lo[2], hi[2]))):
        if k == 1:
            c = (L + H) * 0.5
            s = shift(s, [(-c if a == axis else 0) for a in range(3)])
            continue
        ints = [(None, A), (A, B), (B, None)]
        pieces = axis_pieces(s, axis, ints)
        ext = [(L, A), (A, B), (B, H)]
        seq = [0] + [1] * k + [2]
        sh, (a0, a1) = place_seq(ext, seq)
        c = (a0 + a1) * 0.5
        s = mc.cat(*[shift(pieces[i], [(d - c if a == axis else 0) for a in range(3)]) for i, d in zip(seq, sh)])
    return s, top


def build_houses(slots, MO, placements):
    soup, lo, hi = house_model()
    W0, D0 = hi[0] - lo[0], hi[2] - lo[2]
    mx, mz = HS_XB - HS_XA, HS_ZB - HS_ZA
    cache = {}
    fitted = 0; skipped = 0; stretch = []
    for sl in slots:
        if sl['type'] != 'house':
            continue
        best = None
        for kx in (0, 1, 2):
            for kz in (0, 1, 2):
                wx, wz = W0 + (kx - 1) * mx, D0 + (kz - 1) * mz
                for i in range(12):
                    s = 0.81 + i * 0.01           # 3.475 m model floor -> 2.81 .. 3.20 m
                    fx = sl['w'] / (s * wx); fz = sl['d'] / (s * wz)
                    e = max(abs(math.log(fx)), abs(math.log(fz))) + 0.02 * (abs(kx - 1) + abs(kz - 1))
                    if best is None or e < best[0]:
                        best = (e, kx, kz, s, fx, fz)
        e, kx, kz, s, fx, fz = best
        if max(abs(math.log(fx)), abs(math.log(fz))) > math.log(1.15):
            skipped += 1
            continue
        nF = max(1, int(round((sl['h'] - 0.9) / 3.0)))
        floors = max(1, min(6, nF - 1))
        key = (kx, kz, floors)
        if key not in cache:
            sv, top = house_variant(soup, lo, hi, kx, kz, floors)
            v, n, uv, f = mc.to_indexed(sv)
            t0 = len(f)
            v, n, f, uv = decimate(v, n, uv, f, int(t0 * 0.75), True)   # keep UV seams/borders (no smearing)
            idx = MO.add('house_%d%d_%d' % key, [(MAT_HOUSE, mc.soup(v, n, uv, f))])
            cache[key] = (idx, top)
            print('  house variant', key, 'tris', t0, '->', MO.tris(idx))
        idx, top = cache[key]
        placements.append((sl['id'], 0, top * s, [(idx, (0.0, 0.0, 0.0), (s * fx, s, s * fz))]))
        fitted += 1
        stretch.append(max(abs(math.log(fx)), abs(math.log(fz))))
    print('houses fitted', fitted, 'procedural', skipped, 'variants', len(cache),
          'stretch median %.3f max %.3f' % (math.exp(np.median(stretch)), math.exp(max(stretch))))


# ================================================================== office tower
# Atlanta tower in Unity coords: x -57.84..3.0 (glTF mirrored), z -95.23..1.62, ground y 8.13.
TW_GROUND = 8.13
TW_PITCH = 6.17          # floor pitch (model units)
TW_BAY = 18.8            # bay pitch (model units)
TW_BASE_TOP = 30.20      # podium cut: mid-floor above the lobby (shaft tile phase: mid-floor)
TW_CROWN = 202.7         # crown cut: mid-floor below the roof band
TW_X = [(-57.84, -45.45), (-26.65, -7.85), (-7.85, 3.0)]      # x pieces: left edge, repeat bay, right edge
TW_Z = [(-95.23, -84.4), (-28.05, -9.25), (-9.25, 1.62)]       # z pieces: front edge, repeat bay, back edge
TW_COL_X = -17.25        # a column centre (Unity x) inside the repeat bay
TW_COL_Z = -18.65


def tower_model():
    parts = load('free__atlanta_corperate_office_building')
    keep = {'Cube.002': MAT_TW_FRAME, 'Cube.005': MAT_TW_GLASS, 'Cube.007': MAT_TW_LOBBY}
    soups = {}
    for p in parts:
        k = p['name'][:8]
        if k not in keep:
            continue      # interior (lobby, blinds, parallax rooms), bulbs, billboard, emissive band
        m = keep[k]
        soups[m] = mc.soup(p['v'], p['n'], p['uv'], p['f'])
        if m == MAT_TW_FRAME:
            save_pair('sz_bld_tw_frame', img(p['mat'].baseColorTexture, 1024), pack_from(p['mat'], 1024, 0.6))
        elif m == MAT_TW_GLASS:
            a = img(p['mat'].baseColorTexture, 512)
            pk = pack_from(p['mat'], 512, 0.12)
            pk[..., 2] = np.minimum(pk[..., 2], 0.25)
            save_pair('sz_bld_tw_glass', a, pk)
        else:
            a = img(p['mat'].baseColorTexture, 512)
            pk = np.zeros((512, 512, 3), np.float32) + [0.5, 0.5, 0.15]
            save_pair('sz_bld_tw_lobby', a, pk)
    return parts, soups


def bake_shaft(parts):
    """Orthographic bake of one bay x 3 floors of the curtain wall (front face, +z side in glTF =
    +z in Unity), column centred: albedo + pack (normal from depth, roughness glass/frame)."""
    import szraster as R
    W = H = 1024
    x0, x1 = TW_COL_X - TW_BAY * 0.5, TW_COL_X + TW_BAY * 0.5
    y0 = 128.8; y1 = y0 + 3 * TW_PITCH
    srcs = []
    for p in parts:
        k = p['name'][:8]
        if k not in ('Cube.002', 'Cube.005'):
            continue
        srcs.append(p)
    P, T, UV, TEXI, ROUGH = [], [], [], [], []
    base = 0
    texs = []
    for i, p in enumerate(srcs):
        P.append(p['v']); T.append(p['f'] + base); UV.append(p['uv']); base += len(p['v'])
        TEXI += [i] * len(p['f'])
        t = p['mat'].baseColorTexture.convert('RGB')
        texs.append(np.asarray(t, np.float32) / 255.0)
        ROUGH.append(0.6 if p['name'].startswith('Cube.002') else 0.1)
    P = np.concatenate(P); T = np.concatenate(T); UV = np.concatenate(UV); TEXI = np.array(TEXI)
    bank = R.TexBank(); bank.add(np.ones((2, 2, 3), np.float32)); bank.finalize()
    eye = np.array([(x0 + x1) / 2, (y0 + y1) / 2, 50.0]); tgt = eye - np.array([0, 0, 1.0])
    view = R.look_at(eye, tgt)
    proj = R.ortho_fn(W, H, (x1 - x0) / 2, (y1 - y0) / 2)
    tid, b1, b2, z = R.rasterize(P, T, UV.astype(np.float32), np.full(len(T), -1), bank, view, proj, W, H)
    m = tid >= 0
    t = tid[m]; q1 = b1[m]; q2 = b2[m]; q0 = 1 - q1 - q2
    uv = q0[:, None] * UV[T[t, 0]] + q1[:, None] * UV[T[t, 1]] + q2[:, None] * UV[T[t, 2]]
    alb = np.zeros((H, W, 3), np.float32) + 0.1
    rough = np.zeros((H, W), np.float32) + 0.6
    col = np.zeros((len(t), 3), np.float32)
    rr = np.zeros(len(t), np.float32)
    for i, tex in enumerate(texs):
        sel = TEXI[t] == i
        h_, w_ = tex.shape[:2]
        u = np.mod(uv[sel, 0], 1.0); v = np.mod(uv[sel, 1], 1.0)       # Unity v (up)
        xx = (u * w_).astype(int).clip(0, w_ - 1); yy = ((1 - v) * h_).astype(int).clip(0, h_ - 1)
        col[sel] = tex[yy, xx]; rr[sel] = ROUGH[i]
    alb[m] = col; rough[m] = rr
    # the camera looks along -z from +z: screen right = -x (left-handed look_at), mirror back so
    # the tile reads with u increasing toward +x on this face
    # depth key from the ortho raster is -z_cam (bigger = nearer); use it as height
    hmap = np.where(m, z, z[m].min() if m.any() else 0).astype(np.float32)
    hmap = (hmap - hmap.min())
    pk = height_pack(hmap * (W / (x1 - x0)) * 0.6, rough, 1.0)
    alb = alb[:, ::-1]; pk = pk[:, ::-1].copy(); pk[..., 0] = 1.0 - pk[..., 0]
    save_pair('sz_bld_tw_shaft', alb, pk)


def tower_piece(soups, ix, iz, yrange):
    out = []
    for m, s in soups.items():
        if mc.tris(s) == 0:
            continue
        s = mc.slab(s, 1, *yrange)
        s = mc.slab(s, 0, *[None if np.isinf(q) else q for q in (TW_X[ix][0] if ix != 0 else -np.inf, TW_X[ix][1] if ix != 2 else np.inf)])
        s = mc.slab(s, 2, *[None if np.isinf(q) else q for q in (TW_Z[iz][0] if iz != 0 else -np.inf, TW_Z[iz][1] if iz != 2 else np.inf)])
        out.append((m, s))
    return out


def build_towers(slots, MO, placements):
    parts, soups = tower_model()
    bake_shaft(parts)
    base_y = (None, TW_BASE_TOP); crown_y = (TW_CROWN, None)
    grid_base = {(ix, iz): tower_piece(soups, ix, iz, base_y) for ix in range(3) for iz in range(3)}
    grid_crown = {(ix, iz): tower_piece(soups, ix, iz, crown_y) for ix in range(3) for iz in range(3)}
    crown_top = 220.13
    ext_x = [(a, b) for a, b in TW_X]; ext_z = [(a, b) for a, b in TW_Z]
    cache = {}

    def variant(kind, kx, kz):
        key = (kind, kx, kz)
        if key in cache:
            return cache[key]
        grid = grid_base if kind == 'base' else grid_crown
        seqx = [0] + [1] * kx + [2]; seqz = [0] + [1] * kz + [2]
        shx, (ax0, ax1) = place_seq(ext_x, seqx); shz, (az0, az1) = place_seq(ext_z, seqz)
        cx_, cz_ = (ax0 + ax1) * 0.5, (az0 + az1) * 0.5
        y0 = TW_GROUND if kind == 'base' else TW_CROWN
        bymat = {}
        for jz, (iz, dz) in enumerate(zip(seqz, shz)):
            for jx, (ix, dx) in enumerate(zip(seqx, shx)):
                for m, s in grid[(ix, iz)]:
                    bymat.setdefault(m, []).append(shift(s, (dx - cx_, -y0, dz - cz_)))
        subs = []
        for m, L in sorted(bymat.items()):
            s = mc.cat(*L)
            v, n, uv, f = mc.to_indexed(s)
            t0 = len(f)
            if t0 > 400:
                v, n, f, uv = decimate(v, n, uv, f, max(400, int(t0 * (0.3 if m == MAT_TW_FRAME else 0.5))), True, 1.5 if m == MAT_TW_FRAME else 0.0)
            print('    mat', m, t0, '->', len(f))
            subs.append((m, mc.soup(v, n, uv, f)))
        idx = MO.add('tower_%s_%d%d' % key, subs)
        # composed column positions (for the shaft UVs): a repeat-bay column after shifting
        colx = TW_COL_X + shx[1] - cx_ if kx > 0 else None
        colz = TW_COL_Z + shz[1] - cz_ if kz > 0 else None
        cache[key] = (idx, ax1 - ax0, az1 - az0, colx, colz)
        print('  tower variant', key, 'tris', MO.tris(idx))
        return cache[key]

    shops = [q for q in slots if q['type'] == 'shop']

    def in_podium(sl):
        # Futian-style towers standing in a 15.5 m shop podium: the lobby would be hidden inside
        # the podium, so those get no podium model (the shaft starts at the ground)
        for q in shops:
            if (abs(sl['cx'] - q['cx']) + sl['w'] / 2 <= q['w'] / 2 + 0.5 and abs(sl['cz'] - q['cz']) + sl['d'] / 2 <= q['d'] / 2 + 0.5
                    and q['h'] >= 12.0):
                return True
        return False

    n_t = 0; n_pod = 0
    for sl in slots:
        if sl['type'] not in ('highrise', 'office'):
            continue
        podium = in_podium(sl)
        n_pod += podium
        fh = 3.9 + hash01(sl['id'] * 7 + 3) * 0.3            # office floor 3.9-4.2 m
        s0 = fh / TW_PITCH
        best = None
        for kx in range(1, 5):
            for kz in range(1, 5):
                wx = sum(b - a for a, b in [ext_x[0], ext_x[2]]) + kx * TW_BAY
                wz = sum(b - a for a, b in [ext_z[0], ext_z[2]]) + kz * TW_BAY
                fx = sl['w'] / (s0 * wx); fz = sl['d'] / (s0 * wz)
                e = max(abs(math.log(fx)), abs(math.log(fz)))
                if best is None or e < best[0]:
                    best = (e, kx, kz, fx, fz)
        e, kx, kz, fx, fz = best
        bidx, wxm, wzm, colx, colz = variant('base', kx, kz)
        cidx, _, _, _, _ = variant('crown', kx, kz)
        base_h = TW_BASE_TOP - TW_GROUND
        crown_h = crown_top - TW_CROWN
        n = max(1, int(round((sl['h'] / s0 - base_h - crown_h) / TW_PITCH)))
        sy = sl['h'] / (base_h + crown_h + n * TW_PITCH)            # vertical scale: floors 3.7-4.4 m
        sx, sz = s0 * fx, s0 * fz
        # shaft: 4 quads between the podium cut and the crown cut, at the frame's outer planes
        hx, hz = wxm * 0.5, wzm * 0.5
        def shaft_box(ya, yb, va):
            P, N, U, F = [], [], [], []
            def quad(p0, p1, p2, p3, nrm, u0, u1):
                i = len(P)
                P.extend([p0, p1, p2, p3]); N.extend([nrm] * 4)
                v0, v1 = va, va + (yb - ya) / (3 * TW_PITCH)                  # 3 floors per tile
                U.extend([(u0, v0), (u1, v0), (u1, v1), (u0, v1)])
                F.extend([(i, i + 1, i + 2), (i, i + 2, i + 3)])
            cxr = colx if colx is not None else 0.0
            czr = colz if colz is not None else 0.0
            # u = (coordinate - column)/bay + 0.5, running toward the viewer's right on each face
            quad((-hx, ya, -hz), (hx, ya, -hz), (hx, yb, -hz), (-hx, yb, -hz), (0, 0, -1),
                 (-hx - cxr) / TW_BAY + 0.5, (hx - cxr) / TW_BAY + 0.5)                        # front (-z)
            quad((hx, ya, hz), (-hx, ya, hz), (-hx, yb, hz), (hx, yb, hz), (0, 0, 1),
                 -(hx - cxr) / TW_BAY + 0.5, -(-hx - cxr) / TW_BAY + 0.5)                      # back (+z)
            quad((hx, ya, -hz), (hx, ya, hz), (hx, yb, hz), (hx, yb, -hz), (1, 0, 0),
                 (-hz - czr) / TW_BAY + 0.5, (hz - czr) / TW_BAY + 0.5)                        # right (+x)
            quad((-hx, ya, hz), (-hx, ya, -hz), (-hx, yb, -hz), (-hx, yb, hz), (-1, 0, 0),
                 -(hz - czr) / TW_BAY + 0.5, -(-hz - czr) / TW_BAY + 0.5)                      # left (-x)
            P = np.array(P, np.float64); N = np.array(N, np.float64); U = np.array(U, np.float64); F = np.array(F, np.int64)
            # front face in this data (as in every converted model and ShenzhenBuilder.QuadUV):
            # cross(b - a, c - a) points along the outward normal
            fn = np.cross(P[F[:, 1]] - P[F[:, 0]], P[F[:, 2]] - P[F[:, 0]])
            bad = (fn * N[F[:, 0]]).sum(1) < 0
            F[bad] = F[bad][:, ::-1]
            return mc.soup(P, N, U, F)
        ya, yb = base_h, base_h + n * TW_PITCH
        # always-on shaft + far-LOD stand-ins for the podium and crown (shown beyond the model LOD range)
        if podium:
            sidx = MO.add('tower_shaft_%d' % sl['id'], [(MAT_TW_SHAFT, shaft_box(0.0, yb, -ya / (3 * TW_PITCH))),
                                                        (MAT_TW_SHAFT_FAR, shaft_box(yb, yb + crown_h, n / 3.0))])
            parts_ = [(sidx, (0.0, 0.0, 0.0), (sx, sy, sz)),
                      (cidx, (0.0, (base_h + n * TW_PITCH) * sy, 0.0), (sx, sy, sz))]
        else:
            sidx = MO.add('tower_shaft_%d' % sl['id'], [(MAT_TW_SHAFT, shaft_box(ya, yb, 0.0)),
                                                        (MAT_TW_SHAFT_FAR, shaft_box(0.0, ya, -ya / (3 * TW_PITCH))),
                                                        (MAT_TW_SHAFT_FAR, shaft_box(yb, yb + crown_h, n / 3.0))])
            parts_ = [(bidx, (0.0, 0.0, 0.0), (sx, sy, sz)),
                      (sidx, (0.0, 0.0, 0.0), (sx, sy, sz)),
                      (cidx, (0.0, (base_h + n * TW_PITCH) * sy, 0.0), (sx, sy, sz))]
        placements.append((sl['id'], 1, sl['h'], parts_))
        n_t += 1
    print('towers', n_t, 'in podiums (no podium model)', n_pod, 'variants', len(cache))


# ================================================================== monster facades
def build_monster():
    """facade tiles for ShenzhenBuilder Bucket.FacM1..3 (see FacSpecM there):
       m1 = monster building 1 (green/white estate, 1024x512 = 7 floors x 5 bays)
       m2 = monster building 2 (grey tenement, 1024x1024, ~4.65 floors x 4 bays)
       m3 = monster building 3 (balconies + laundry, 1024x512, 6 floors x 4 bays)"""
    import glob
    for tag, d in (('m1', 'hong_kong_monster_building'), ('m2', 'hong_kong_monster_building_2'), ('m3', 'hong_kong_monster_building_3')):
        f = glob.glob(f'{RAW}/{d}/textures/*')[0]
        im = Image.open(f).convert('RGB')
        w, h = im.size
        a = np.asarray(im, np.float32) / 255.0
        lum = a @ np.array([0.299, 0.587, 0.114], np.float32)
        hm = np.asarray(Image.fromarray((lum * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(1.2)), np.float32) / 255.0
        # bright sills/slabs stand out, dark window holes recede; glass a bit smoother
        rough = np.clip(0.85 - 0.35 * (a[..., 2] - a[..., 0]).clip(0, 1) * 3, 0.45, 0.9)
        pk = height_pack(hm, rough, 2.5)
        save_pair('sz_fac_' + tag, a, pk)
        print('monster', tag, w, h)


def main():
    slots = read_slots()
    MO = MeshOut()
    placements = []
    # village houses are procedural real-geometry modules in ShenzhenBuilder (ShenzhenVillage.cs) since
    # the residential rework; the Asian Tower Block house variants and the monster-building facade
    # tiles are no longer built (build_houses / build_monster kept for reference only)
    build_towers(slots, MO, placements)
    import prep_tevy
    prep_tevy.build_res_towers(slots, MO, placements, OUT)
    b = bytearray(b'SZB2') + struct.pack('<i', len(MO.meshes))
    tot = 0
    for name, subs in MO.meshes:
        wstr(b, name)
        b += struct.pack('<i', len(subs))
        for mat, v, n, uv, f in subs:
            b += bytes([mat]) + struct.pack('<ii', len(v), f.size)
            b += np.concatenate([v, n, uv], 1).astype('<f4').tobytes()
            b += f.reshape(-1).astype('<u2').tobytes()
            tot += len(f)
    b += struct.pack('<i', len(placements))
    for sid, kind, vh, parts in placements:
        b += struct.pack('<ibfi', sid, kind, vh, len(parts))
        for mi, o, sc in parts:
            b += struct.pack('<i3f3f', mi, *o, *sc)
    open(f'{OUT}/sz_buildings.bytes', 'wb').write(bytes(b))
    print('meshes', len(MO.meshes), 'mesh tris', tot, 'placements', len(placements), 'bytes', len(b))


if __name__ == '__main__':
    main()
