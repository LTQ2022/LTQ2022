"""Bake cross-quad billboard textures for the Shenzhen street trees.

Sources (CC0, Poly Haven, downloaded with Tools/shenzhen/fetch_assets.sh):
  jacaranda_tree  (Rico Cilliers)  -> fine pinnate leaves, airy canopy (reads like the
                                      flame trees / rain trees on Shenzhen avenues)
  island_tree_02  (Poly Haven)     -> broad leaves, dense canopy (reads like a banyan/ficus)

Each tree is rendered orthographically from the front and from the side with the
real leaf/bark textures (leaf alpha from the black card background), giving an
albedo+alpha atlas and a matching normal/roughness pack:

  sz_trees_albedo.png  2048x1024 RGBA : [jac front | jac side | isl front | isl side]
  sz_trees_pack.png    2048x1024 RGB  : view-space normal xy (0..1) + roughness

Usage: python3 bake_trees.py <raw_dir> <out_dir>
"""
import sys, json, math, os
import numpy as np
from PIL import Image
import trimesh
sys.path.insert(0, os.path.dirname(__file__))
import szraster as R

RAW = sys.argv[1] if len(sys.argv) > 1 else '/workspace/work/szassets/raw'
OUT = sys.argv[2] if len(sys.argv) > 2 else '/workspace/work/szassets/out'
os.makedirs(OUT, exist_ok=True)
TILE = 512
SS = 2   # supersample


def load_tex(path, alpha_from_black=False):
    a = np.asarray(Image.open(path).convert('RGB'), np.float32) / 255.0
    if alpha_from_black:
        m = a.max(2)
        al = np.clip((m - 0.035) / 0.04, 0, 1)
    else:
        al = np.ones(a.shape[:2], np.float32)
    return np.concatenate([a, al[..., None]], 2)


def load_tree(name):
    d = f'{RAW}/ph_models/{name}'
    sc = trimesh.load(f'{d}/{name}.gltf', force='scene')
    parts = []
    for node in sc.graph.nodes_geometry:
        T, gn = sc.graph[node]
        g = sc.geometry[gn]
        v = trimesh.transform_points(g.vertices, T)
        n = trimesh.transform_points(g.vertex_normals, T, translate=False) if len(g.vertices) else None
        mat = g.visual.material
        mname = getattr(mat, 'name', '') or ''
        uv = np.asarray(g.visual.uv, np.float32) if getattr(g.visual, 'uv', None) is not None else np.zeros((len(v), 2), np.float32)
        parts.append((mname, v.astype(np.float64), n.astype(np.float32), uv, np.asarray(g.faces, np.int64)))
    return parts


def bake(name):
    d = f'{RAW}/ph_models/{name}/textures'
    parts = load_tree(name)
    bank = R.TexBank()
    texid = {}
    for mname, v, n, uv, f in parts:
        key = 'leaves' if 'leaves' in mname else ('branches' if 'branches' in mname else 'trunk')
        fn = {'leaves': f'{name}_leaves_diff_1k.jpg', 'branches': f'{name}_branches_diff_1k.jpg',
              'trunk': f'{name}_trunk_diff_1k.jpg' if os.path.exists(f'{d}/{name}_trunk_diff_1k.jpg') else f'{name}_diff_1k.jpg'}[key]
        if key not in texid:
            texid[key] = bank.add(load_tex(f'{d}/{fn}', alpha_from_black=(key == 'leaves')))
    bank.finalize()
    V = np.concatenate([p[1] for p in parts]); N = np.concatenate([p[2] for p in parts])
    UV = np.concatenate([p[3] for p in parts]).copy()
    UV[:, 1] = 1.0 - UV[:, 1]          # glTF v-down -> our sampler's v-up
    F, TT, ISLEAF = [], [], []
    off = 0
    for mname, v, n, uv, f in parts:
        key = 'leaves' if 'leaves' in mname else ('branches' if 'branches' in mname else 'trunk')
        F.append(f + off); TT.append(np.full(len(f), texid[key], np.int32)); ISLEAF.append(np.full(len(f), key == 'leaves'))
        off += len(v)
    F = np.concatenate(F); TT = np.concatenate(TT); ISLEAF = np.concatenate(ISLEAF)
    # glTF is right-handed; mirror x for Unity's left-handed convention (cosmetic here)
    V[:, 0] *= -1; N[:, 0] *= -1
    lo, hi = V.min(0), V.max(0)
    height = hi[1] - lo[1]
    cx, cz = (lo[0] + hi[0]) / 2, (lo[2] + hi[2]) / 2
    # trunk base centre: mean of verts in the lowest 3 % of height
    base = V[V[:, 1] < lo[1] + 0.03 * height]
    bx, bz = base[:, 0].mean(), base[:, 2].mean()
    out = []
    W = TILE * SS
    # one tile scale for both views, so both cross-quads have the same size
    hw = 0.0
    for dv in [(0, 0, 1), (1, 0, 0)]:
        rr = np.cross([0, 1, 0], np.array(dv, float))
        hw = max(hw, np.abs((V[:, [0, 2]] - [bx, bz]) @ rr[[0, 2]]).max())
    half = max(height, 2 * hw) / 2 * 1.02
    for view_i, (dirv) in enumerate([(0, 0, 1), (1, 0, 0)]):
        dirv = np.array(dirv, float)
        eye = np.array([bx, lo[1] + height / 2, bz]) - dirv * 200
        view = R.look_at(eye, eye + dirv)
        # half extents: fit the larger of width/height, base at the bottom edge
        right = np.cross([0, 1, 0], dirv)
        wid = np.abs((V[:, [0, 2]] - [bx, bz]) @ right[[0, 2]]).max() * 2
        # shift so the trunk base sits at the bottom of the tile
        view2 = view.copy(); view2[1, 3] += -(half - height / 2)
        proj = R.ortho_fn(W, W, half, half)
        tid, b1, b2, z = R.rasterize(V, F, UV, np.where(ISLEAF, TT, -1), bank, view2, proj, W, W, near=-1e9)
        m = tid >= 0
        t = tid[m]; q1 = b1[m]; q2 = b2[m]; q0 = 1 - q1 - q2
        tri = F[t]
        uvp = q0[:, None] * UV[tri[:, 0]] + q1[:, None] * UV[tri[:, 1]] + q2[:, None] * UV[tri[:, 2]]
        nw = q0[:, None] * N[tri[:, 0]] + q1[:, None] * N[tri[:, 1]] + q2[:, None] * N[tri[:, 2]]
        nw /= np.linalg.norm(nw, axis=1, keepdims=True) + 1e-9
        # view-space normal, facing the viewer (leaf cards are double sided)
        nv = (view[:3, :3] @ nw.T).T
        nv[:, 2] = -nv[:, 2]                      # +z toward the viewer
        flip = nv[:, 2] < 0
        nv[flip] *= -1
        # bend toward a spherical canopy normal for volume
        pix = np.argwhere(m)
        cyx = np.array([W * (1 - (height / 2) / (2 * half)) , W / 2])
        sph = np.zeros_like(nv)
        sph[:, 0] = (pix[:, 1] - W / 2) / (W / 2)
        sph[:, 1] = -(pix[:, 0] - (W - height / (2 * half) * W * 0.62)) / (W / 2)
        sph[:, 2] = 0.6
        sph /= np.linalg.norm(sph, axis=1, keepdims=True)
        leaf = ISLEAF[t]
        nv[leaf] = nv[leaf] * 0.45 + sph[leaf] * 0.55
        nv /= np.linalg.norm(nv, axis=1, keepdims=True)
        col = np.zeros((len(t), 4), np.float32)
        tmp = np.zeros(4, np.float32)
        tex = TT[t]
        for i in range(len(t)):
            R.sample(bank.data, bank.lv_off, bank.lv_w, bank.lv_h, bank.nlv, tex[i], uvp[i, 0], uvp[i, 1], 1.0, tmp)
            col[i] = tmp
        # depth AO: interior of the crown darker (z key = -depth; bigger = nearer)
        zz = z[m]
        front = np.percentile(zz[leaf], 95) if leaf.any() else zz.max()
        depth = np.clip((front - zz) / (wid * 0.6 + 1e-6), 0, 1)
        ao = 1.0 - 0.55 * depth ** 0.8
        alb = np.zeros((W, W, 4), np.float32)
        alb[m, :3] = col[:, :3] * ao[:, None]
        alb[m, 3] = 1.0
        nrm = np.zeros((W, W, 3), np.float32)
        nrm[..., 0] = 0.5; nrm[..., 1] = 0.5; nrm[..., 2] = 0.6
        nrm[m, 0] = nv[:, 0] * 0.5 + 0.5
        nrm[m, 1] = nv[:, 1] * 0.5 + 0.5
        nrm[m, 2] = np.where(leaf, 0.62, 0.8)    # roughness
        # downsample (box) and dilate colour into the transparent area
        a = alb.reshape(TILE, SS, TILE, SS, 4).mean((1, 3))
        nn = nrm.reshape(TILE, SS, TILE, SS, 3).mean((1, 3))
        cov = a[..., 3:4]
        a[..., :3] = np.where(cov > 0, a[..., :3] / np.maximum(cov, 1e-6), 0)
        a = dilate(a)
        out.append((a, nn))
        print(name, 'view', view_i, 'height %.2f width %.2f half %.2f coverage %.3f' % (height, wid, half, (a[..., 3] > 0.5).mean()))
    return out, height, half


def dilate(a, it=24):
    rgb = a[..., :3].copy(); have = a[..., 3] > 0.01
    for _ in range(it):
        acc = np.zeros_like(rgb); cnt = np.zeros(have.shape, np.float32)
        for dy, dx in ((1, 0), (-1, 0), (0, 1), (0, -1)):
            sh = np.roll(np.roll(have, dy, 0), dx, 1)
            acc += np.roll(np.roll(rgb, dy, 0), dx, 1) * sh[..., None]
            cnt += sh
        new = (~have) & (cnt > 0)
        rgb[new] = acc[new] / cnt[new][:, None]
        have = have | new
    out = a.copy(); out[..., :3] = rgb
    return out


if __name__ == '__main__':
    atlas = np.zeros((TILE, TILE * 4, 4), np.float32)
    pack = np.zeros((TILE, TILE * 4, 3), np.float32)
    meta = {}
    for k, name in enumerate(['jacaranda_tree', 'island_tree_02']):
        views, h, half = bake(name)
        for j, (a, n) in enumerate(views):
            atlas[:, (2 * k + j) * TILE:(2 * k + j + 1) * TILE] = a
            pack[:, (2 * k + j) * TILE:(2 * k + j + 1) * TILE] = n
        meta[name] = {'height_m': round(float(h), 3), 'tile_half_m': round(float(half), 3),
                      'note': 'tile spans x in [-half,+half] around the trunk, y in [0, 2*half] from the trunk base'}
    Image.fromarray((np.clip(atlas, 0, 1) * 255 + 0.5).astype(np.uint8), 'RGBA').save(f'{OUT}/sz_trees_albedo.png', optimize=True)
    Image.fromarray((np.clip(pack, 0, 1) * 255 + 0.5).astype(np.uint8), 'RGB').save(f'{OUT}/sz_trees_pack.png', optimize=True)
    json.dump(meta, open(f'{OUT}/trees_meta.json', 'w'), indent=1)
    print(meta)
