"""Tiny offline PBR rasterizer (numba) for the Shenzhen map tooling.

Used for two jobs:
  * baking tree billboard (impostor) textures from Poly Haven CC0 tree models
  * rendering preview PNGs of the C#-emitted city meshes with the real textures

It approximates the in-game look of Custom/SZSurface (Built-in RP, Gamma colour
space, Trilight ambient, one directional sun with shadow map, skybox reflection,
linear fog, filmic ACES tonemap applied in the shader's finalcolor). It is a
preview tool, not a reference renderer.
"""
import math
import numpy as np
from numba import njit, prange

# --------------------------------------------------------------------- textures
class TexBank:
    """All textures in one flat float32 array with full mip chains."""
    def __init__(self):
        self.levels = []      # per texture: list of (offset, w, h)
        self.chunks = []
        self.size = 0

    def add(self, img):
        """img: float32 HxWxC (C=4), values 0..1. Returns texture index."""
        img = np.ascontiguousarray(img, np.float32)
        if img.shape[2] == 3:
            img = np.concatenate([img, np.ones(img.shape[:2] + (1,), np.float32)], 2)
        lv = []
        cur = img
        while True:
            h, w = cur.shape[:2]
            lv.append((self.size, w, h))
            self.chunks.append(cur.reshape(-1))
            self.size += cur.size
            if w == 1 and h == 1:
                break
            nh, nw = max(1, h // 2), max(1, w // 2)
            c2 = cur[:nh * 2 if h > 1 else 1, :nw * 2 if w > 1 else 1]
            if h > 1 and w > 1:
                cur = 0.25 * (c2[0::2, 0::2] + c2[1::2, 0::2] + c2[0::2, 1::2] + c2[1::2, 1::2])
            elif h > 1:
                cur = 0.5 * (c2[0::2] + c2[1::2])
            else:
                cur = 0.5 * (c2[:, 0::2] + c2[:, 1::2])
        self.levels.append(lv)
        return len(self.levels) - 1

    def finalize(self):
        self.data = np.concatenate(self.chunks).astype(np.float32)
        n = len(self.levels)
        maxl = max(len(l) for l in self.levels)
        self.lv_off = np.zeros((n, maxl), np.int64)
        self.lv_w = np.ones((n, maxl), np.int32)
        self.lv_h = np.ones((n, maxl), np.int32)
        self.nlv = np.zeros(n, np.int32)
        for i, l in enumerate(self.levels):
            self.nlv[i] = len(l)
            for j, (o, w, h) in enumerate(l):
                self.lv_off[i, j] = o; self.lv_w[i, j] = w; self.lv_h[i, j] = h
        self.chunks = None
        return self


@njit(cache=True, fastmath=True)
def _fetch(data, off, w, h, x, y, out):
    x = x % w; y = y % h
    if x < 0: x += w
    if y < 0: y += h
    b = off + (y * w + x) * 4
    out[0] += data[b]; out[1] += data[b + 1]; out[2] += data[b + 2]; out[3] += data[b + 3]


@njit(cache=True, fastmath=True)
def sample(data, lv_off, lv_w, lv_h, nlv, t, u, v, lod, out):
    """Bilinear sample with nearest mip; v=0 is the image BOTTOM (Unity convention)."""
    out[0] = 0.0; out[1] = 0.0; out[2] = 0.0; out[3] = 0.0
    if t < 0:
        out[0] = 1.0; out[1] = 1.0; out[2] = 1.0; out[3] = 1.0
        return
    l = int(lod + 0.5)
    if l < 0: l = 0
    if l > nlv[t] - 1: l = nlv[t] - 1
    w = lv_w[t, l]; h = lv_h[t, l]; off = lv_off[t, l]
    fx = (u - math.floor(u)) * w - 0.5
    fy = (1.0 - (v - math.floor(v))) * h - 0.5
    x0 = int(math.floor(fx)); y0 = int(math.floor(fy))
    ax = fx - x0; ay = fy - y0
    tmp = np.zeros(4, np.float32)
    acc = np.zeros(4, np.float32)
    for k in range(4):
        tmp[:] = 0.0
        dx = k & 1; dy = k >> 1
        _fetch(data, off, w, h, x0 + dx, y0 + dy, tmp)
        wgt = (ax if dx else 1.0 - ax) * (ay if dy else 1.0 - ay)
        for c in range(4):
            acc[c] += tmp[c] * wgt
    for c in range(4):
        out[c] = acc[c]


# --------------------------------------------------------------------- raster
@njit(cache=True, fastmath=True)
def raster(cx, cy, ck, ciw, cuv, ctri, alpha_tex, data, lv_off, lv_w, lv_h, nlv,
           zbuf, tid, bb1, bb2, W, H):
    """cx,cy: (T,3) pixel coords; ck: depth key (bigger = nearer, linear in screen);
    ciw: 1/w per corner (1 for ortho); cuv: (T,3,2) uv for alpha test;
    ctri: (T,) original triangle id; alpha_tex: (T,) texture index or -1.
    Writes original-triangle barycentrics (perspective correct) into bb1/bb2."""
    T = cx.shape[0]
    tmp = np.zeros(4, np.float32)
    for i in range(T):
        x0 = cx[i, 0]; y0 = cy[i, 0]; x1 = cx[i, 1]; y1 = cy[i, 1]; x2 = cx[i, 2]; y2 = cy[i, 2]
        area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0)
        if abs(area) < 1e-9:
            continue
        minx = int(max(0.0, math.floor(min(x0, min(x1, x2)))))
        maxx = int(min(W - 1.0, math.ceil(max(x0, max(x1, x2)))))
        miny = int(max(0.0, math.floor(min(y0, min(y1, y2)))))
        maxy = int(min(H - 1.0, math.ceil(max(y0, max(y1, y2)))))
        if minx > maxx or miny > maxy:
            continue
        inv = 1.0 / area
        at = alpha_tex[i]
        for py in range(miny, maxy + 1):
            fy = py + 0.5
            for px in range(minx, maxx + 1):
                fx = px + 0.5
                w0 = ((x1 - fx) * (y2 - fy) - (x2 - fx) * (y1 - fy)) * inv
                w1 = ((x2 - fx) * (y0 - fy) - (x0 - fx) * (y2 - fy)) * inv
                w2 = 1.0 - w0 - w1
                if w0 < -1e-6 or w1 < -1e-6 or w2 < -1e-6:
                    continue
                k = w0 * ck[i, 0] + w1 * ck[i, 1] + w2 * ck[i, 2]
                idx = py * W + px
                if k <= zbuf[idx]:
                    continue
                q0 = w0 * ciw[i, 0]; q1 = w1 * ciw[i, 1]; q2 = w2 * ciw[i, 2]
                s = q0 + q1 + q2
                q0 /= s; q1 /= s; q2 /= s
                if at >= 0:
                    u = q0 * cuv[i, 0, 0] + q1 * cuv[i, 1, 0] + q2 * cuv[i, 2, 0]
                    v = q0 * cuv[i, 0, 1] + q1 * cuv[i, 1, 1] + q2 * cuv[i, 2, 1]
                    sample(data, lv_off, lv_w, lv_h, nlv, at, u, v, 0.0, tmp)
                    if tmp[3] < 0.5:
                        continue
                zbuf[idx] = k
                tid[idx] = ctri[i]
                bb1[idx] = q1
                bb2[idx] = q2


def project_and_clip(P, tris, view, proj_fn, near):
    """P: (V,3) world verts, tris: (T,3) int. view: 4x4 world->camera (camera looks -Z... we use +Z forward).
    proj_fn maps camera-space (N,3) -> (sx, sy, key, iw). Returns corner arrays after near clipping
    plus per-corner original barycentrics (T',3,3) and original tri ids."""
    Pc = (np.c_[P, np.ones(len(P))] @ view.T)[:, :3]
    C = Pc[tris]                                   # (T,3,3)
    z = C[:, :, 2]
    inside = z > near
    nin = inside.sum(1)
    keep_all = nin == 3
    tri_ids = [np.nonzero(keep_all)[0]]
    corners = [C[keep_all]]
    bary = [np.broadcast_to(np.eye(3, dtype=np.float32), (keep_all.sum(), 3, 3))]
    part = np.nonzero((nin > 0) & (nin < 3))[0]
    if len(part):
        newC, newB, newT = [], [], []
        E = np.eye(3)
        for t in part:
            poly, pb = [], []
            for a in range(3):
                b = (a + 1) % 3
                za, zb = z[t, a], z[t, b]
                if za > near:
                    poly.append(C[t, a]); pb.append(E[a])
                if (za > near) != (zb > near):
                    s = (near - za) / (zb - za)
                    poly.append(C[t, a] + (C[t, b] - C[t, a]) * s); pb.append(E[a] + (E[b] - E[a]) * s)
            for k in range(1, len(poly) - 1):
                newC.append([poly[0], poly[k], poly[k + 1]]); newB.append([pb[0], pb[k], pb[k + 1]]); newT.append(t)
        if newC:
            corners.append(np.array(newC)); bary.append(np.array(newB, np.float32)); tri_ids.append(np.array(newT))
    C2 = np.concatenate(corners).astype(np.float64)
    B2 = np.concatenate(bary).astype(np.float32)
    T2 = np.concatenate(tri_ids).astype(np.int64)
    sx, sy, key, iw = proj_fn(C2.reshape(-1, 3))
    n = len(C2)
    return (sx.reshape(n, 3), sy.reshape(n, 3), key.reshape(n, 3), iw.reshape(n, 3), B2, T2)


def look_at(eye, target, up=(0, 1, 0)):
    eye = np.asarray(eye, float); target = np.asarray(target, float)
    f = target - eye; f /= np.linalg.norm(f)
    r = np.cross(np.asarray(up, float), f); r /= np.linalg.norm(r)     # left-handed: x right, y up, z fwd
    u = np.cross(f, r)
    M = np.eye(4)
    M[0, :3] = r; M[1, :3] = u; M[2, :3] = f
    M[:3, 3] = -M[:3, :3] @ eye
    return M


def persp_fn(W, H, fov_deg):
    t = math.tan(math.radians(fov_deg) / 2)
    asp = W / H
    def f(Pc):
        z = Pc[:, 2]
        sx = (Pc[:, 0] / (z * t * asp) * 0.5 + 0.5) * W
        sy = (0.5 - Pc[:, 1] / (z * t) * 0.5) * H
        return sx, sy, 1.0 / z, 1.0 / z
    return f


def ortho_fn(W, H, half_w, half_h):
    def f(Pc):
        sx = (Pc[:, 0] / half_w * 0.5 + 0.5) * W
        sy = (0.5 - Pc[:, 1] / half_h * 0.5) * H
        return sx, sy, -Pc[:, 2], np.ones(len(Pc))
    return f


def rasterize(P, tris, uv, alpha_tex_per_tri, bank, view, proj, W, H, near=0.3):
    sx, sy, key, iw, B2, T2 = project_and_clip(P, tris, view, proj, near)
    # uv per corner for alpha test (from original-tri barycentrics)
    UVt = uv[tris[T2]]                                   # (n,3,2)
    cuv = np.einsum('nij,njk->nik', B2, UVt).astype(np.float32)
    at = alpha_tex_per_tri[T2].astype(np.int32)
    zbuf = np.full(W * H, -1e30, np.float64)
    tid = np.full(W * H, -1, np.int64)
    b1 = np.zeros(W * H, np.float32); b2 = np.zeros(W * H, np.float32)
    # reorder so the raster writes original barycentrics: rasterize clipped corners,
    # then map clipped barycentrics -> original via B2 (done after)
    ctri = np.arange(len(T2), dtype=np.int64)
    raster(sx, sy, key, iw, cuv, ctri, at, bank.data, bank.lv_off, bank.lv_w, bank.lv_h, bank.nlv,
           zbuf, tid, b1, b2, W, H)
    m = tid >= 0
    q1 = b1[m]; q2 = b2[m]; q0 = 1 - q1 - q2
    Bm = B2[tid[m]]                                       # (k,3,3) corners x orig-bary
    ob = q0[:, None] * Bm[:, 0] + q1[:, None] * Bm[:, 1] + q2[:, None] * Bm[:, 2]
    otid = np.full(W * H, -1, np.int64); otid[m] = T2[tid[m]]
    ob1 = np.zeros(W * H, np.float32); ob2 = np.zeros(W * H, np.float32)
    ob1[m] = ob[:, 1]; ob2[m] = ob[:, 2]
    return otid.reshape(H, W), ob1.reshape(H, W), ob2.reshape(H, W), zbuf.reshape(H, W)


# --------------------------------------------------------------------- tonemap (same as shader)
def aces(x):
    return np.clip((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14), 0, 1)


def tonemap_gamma(c, exposure=0.85):
    lin = np.power(np.clip(c, 0, None), 2.2)
    return np.power(aces(lin * exposure), 1 / 2.2)
