"""Build the Shenzhen (深城) material textures from CC0 photo-scanned sources.

Every output material is two JPGs (both 1024 px unless noted):
  <name>_a.jpg  albedo (sRGB), ambient occlusion multiplied in
  <name>_p.jpg  pack (linear): R,G = tangent-space normal XY (OpenGL, 0..1), B = roughness
Custom/SZSurface reconstructs normal Z and derives a little metalness from smoothness
(glass reads as glass without a fourth channel).

Sources (all CC0; fetched by Tools/shenzhen/fetch_assets.sh, see ASSETS.md):
  ambientCG : Asphalt031 Concrete031 Concrete034 TactilePaving001 Grass004
              Facade006 Facade021A Facade022A Facade023A Facade024A Facade025B
  Poly Haven: concrete_pavement square_concrete_pavers concrete_floor_01 painted_concrete
              beige_wall_001 rectangular_facade_tiles asphalt_04 rollershutter_door (model texture)
Composites made here from those sources (still photo texels, nothing hand painted):
  sz_fac_r2  Facade006 with its white spandrels re-surfaced as beige ceramic tile
  sz_fac_h   village-house wall: plaster + aluminium windows (glass from Facade006),
             security grilles, AC units, rain streaks
  sz_store   two shopfronts, 12 m x 6 m: glass with interiors (from Facade023A),
             granite base, signboards lettered with Noto Sans SC (SIL OFL)

Usage: python3 prep_textures.py <raw_dir> <out_dir> [font.otf]
"""
import sys, os, math
import numpy as np
from PIL import Image, ImageDraw, ImageFont, ImageFilter

RAW = sys.argv[1] if len(sys.argv) > 1 else '/workspace/work/szassets/raw'
OUT = sys.argv[2] if len(sys.argv) > 2 else '/workspace/work/szassets/out'
FONT = sys.argv[3] if len(sys.argv) > 3 else '/workspace/work/fonts/NotoSansSC-Bold.otf'
os.makedirs(OUT, exist_ok=True)
S = 1024
rng = np.random.default_rng(20261212)


def img(path, size=S, mode='RGB'):
    im = Image.open(path).convert(mode)
    if size and im.size != (size, size):
        im = im.resize((size, size), Image.LANCZOS)
    return np.asarray(im, np.float32) / 255.0


def gray(path, size=S):
    return img(path, size, 'L')


def acg(id_, size=S):
    d = f'{RAW}/acg/{id_}'
    p = lambda k: f'{d}/{id_}_1K-JPG_{k}.jpg'
    col = img(p('Color'), size)
    nrm = img(p('NormalGL'), size)
    rough = gray(p('Roughness'), size) if os.path.exists(p('Roughness')) else np.full((size, size), 0.8, np.float32)
    ao = gray(p('AmbientOcclusion'), size) if os.path.exists(p('AmbientOcclusion')) else None
    return col, nrm, rough, ao


def ph(id_, size=S):
    d = f'{RAW}/ph/{id_}'
    col = img(f'{d}/{id_}_diff_1k.jpg', size)
    nrm = img(f'{d}/{id_}_nor_gl_1k.jpg', size)
    arm = img(f'{d}/{id_}_arm_1k.jpg', size)
    return col, nrm, arm[..., 1], arm[..., 0]


def lum(c):
    return c[..., 0] * 0.299 + c[..., 1] * 0.587 + c[..., 2] * 0.114


def save(name, alb, nrm, rough, ao=None, ao_amt=0.6, q=88):
    alb = np.clip(alb, 0, 1)
    if ao is not None:
        alb = alb * (1 - ao_amt + ao_amt * ao)[..., None]
    pack = np.stack([nrm[..., 0], nrm[..., 1], np.clip(rough, 0.02, 1)], -1)
    Image.fromarray((alb * 255 + 0.5).astype(np.uint8)).save(f'{OUT}/{name}_a.jpg', quality=q, optimize=True)
    Image.fromarray((np.clip(pack, 0, 1) * 255 + 0.5).astype(np.uint8)).save(f'{OUT}/{name}_p.jpg', quality=92, optimize=True)
    print('wrote', name, 'albedo mean %.3f' % lum(alb).mean(), 'rough mean %.2f' % rough.mean())


def retone(c, mean=None, sat=1.0, tint=None):
    l = lum(c)[..., None]
    c = l + (c - l) * sat
    if tint is not None:
        c = c * np.asarray(tint, np.float32)
    if mean is not None:
        c = c * (mean / max(1e-4, lum(c).mean()))
    return np.clip(c, 0, 1)


def flat_normal(shape):
    n = np.zeros(shape + (3,), np.float32); n[..., 0] = 0.5; n[..., 1] = 0.5; n[..., 2] = 1.0
    return n


def normal_from_height(h, strength, px_per_m):
    gy, gx = np.gradient(h * px_per_m * strength)
    n = np.stack([-gx, gy, np.ones_like(h)], -1)    # image y down -> +v up
    n /= np.linalg.norm(n, axis=-1, keepdims=True)
    return n * 0.5 + 0.5


def blend_normals(a, b):
    """Whiteout blend of two 0..1 encoded normal maps."""
    A = a * 2 - 1; B = b * 2 - 1
    n = np.stack([A[..., 0] + B[..., 0], A[..., 1] + B[..., 1], A[..., 2] * B[..., 2]], -1)
    n /= np.linalg.norm(n, axis=-1, keepdims=True)
    return n * 0.5 + 0.5


def tile_to(arr, px, out):
    """Resize arr to px x px and tile it to out x out."""
    if arr.ndim == 2:
        t = np.asarray(Image.fromarray((arr * 255).astype(np.uint8)).resize((px, px), Image.LANCZOS), np.float32) / 255
    else:
        t = np.asarray(Image.fromarray((np.clip(arr, 0, 1) * 255).astype(np.uint8)).resize((px, px), Image.LANCZOS), np.float32) / 255
    reps = (out + px - 1) // px
    t = np.tile(t, (reps, reps) + ((1,) if t.ndim == 3 else ()))
    return t[:out, :out]


def blur(a, r):
    if a.ndim == 2:
        return np.asarray(Image.fromarray((np.clip(a, 0, 1) * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(r)), np.float32) / 255
    return np.asarray(Image.fromarray((np.clip(a, 0, 1) * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(r)), np.float32) / 255


# ============================================================ ground / structure
def ground():
    c, n, r, ao = acg('Asphalt031')
    save('sz_asphalt', retone(c, mean=0.30, sat=0.6), n, np.clip(r * 1.05, 0, 1), ao, 0.5)

    # road paint: white thermoplastic with the asphalt's grain showing through
    g = lum(c); g = (g - g.mean()) / (g.std() + 1e-6)
    paint = np.clip(0.86 + 0.05 * g, 0, 1)
    nn = n.copy(); nn[..., :2] = 0.5 + (n[..., :2] - 0.5) * 0.45
    save('sz_paint', np.repeat(paint[..., None], 3, -1), nn, np.clip(0.55 + 0.1 * g * 0.3, 0, 1))

    c, n, r, ao = ph('concrete_pavement')
    save('sz_paving', retone(c, mean=0.47, sat=0.45, tint=(1.0, 0.99, 0.97)), n, r, ao, 0.6)
    c, n, r, ao = ph('square_concrete_pavers')
    save('sz_plaza', retone(c, mean=0.45, sat=0.8), n, r, ao, 0.6)
    c, n, r, ao = acg('TactilePaving001')
    save('sz_tactile', retone(c, mean=0.55, sat=0.85), n, r, ao, 0.5)
    c, n, r, ao = ph('concrete_floor_01')
    save('sz_curb', retone(c, mean=0.55, sat=0.25), n, r, ao, 0.5)
    c, n, r, ao = acg('Grass004')
    save('sz_grass', retone(c, mean=0.26, sat=0.85), n, np.clip(0.75 + 0.25 * r, 0, 1), ao, 0.6)
    c, n, r, ao = acg('Concrete034')
    save('sz_yard', retone(c, mean=0.50, sat=0.3), n, r, ao, 0.5)
    c, n, r, ao = acg('Concrete031')
    save('sz_concrete', retone(c, mean=0.52, sat=0.25, tint=(1.0, 1.0, 0.98)), n, r, ao, 0.5)
    c, n, r, ao = ph('painted_concrete')
    save('sz_roof', retone(c, mean=0.42, sat=0.35), n, r, ao, 0.5)
    # galvanised / painted steel: brushed grain from asphalt_04 luminance, very low contrast
    c, n, r, ao = ph('asphalt_04')
    l = lum(c); l = (l - l.mean()) / (l.std() + 1e-6)
    streak = blur(np.clip(0.5 + 0.15 * l, 0, 1), 1.5)
    streak = np.asarray(Image.fromarray((streak * 255).astype(np.uint8)).resize((S, S // 16)).resize((S, S), Image.BILINEAR), np.float32) / 255
    base = 0.60 + 0.06 * (streak - 0.5)
    nn = n.copy(); nn[..., :2] = 0.5 + (n[..., :2] - 0.5) * 0.15
    save('sz_metal', np.repeat(base[..., None], 3, -1) * np.array([0.98, 1.0, 1.02]), nn, 0.38 + 0.1 * (streak - 0.5))


# ============================================================ facades
def facades():
    for name, id_, mean in [('sz_fac_t1', 'Facade024A', None), ('sz_fac_t2', 'Facade022A', None), ('sz_fac_t3', 'Facade025B', None),
                            ('sz_fac_o1', 'Facade021A', None), ('sz_fac_o2', 'Facade023A', None), ('sz_fac_r1', 'Facade006', None)]:
        c, n, r, ao = acg(id_)
        save(name, retone(c, mean=mean, sat=0.9) if mean else c, n, r, ao, 0.4)
    # r2: Facade006, white spandrels -> beige ceramic tile (rectangular_facade_tiles relief)
    c, n, r, ao = acg('Facade006')
    l = lum(c)
    sat = c.max(-1) - c.min(-1)
    wall = blur(((l > 0.62) & (sat < 0.08)).astype(np.float32), 1.0)
    tc, tn, tr, tao = ph('rectangular_facade_tiles')
    tile_px = int(2.0 / (4 * 2.95 / 1.0) * S * 1.0)            # tile texture is 2 m; Facade006 tile ~ 8 floors x 2.95 m
    tile_px = max(64, int(S * 2.0 / (8 * 2.95)))
    tl = tile_to(lum(tc), tile_px, S); tl = (tl - tl.mean()) / (tl.std() + 1e-6)
    tnn = tile_to(tn, tile_px, S)
    beige = np.stack([0.80 + 0.03 * tl, 0.74 + 0.03 * tl, 0.64 + 0.03 * tl], -1)
    alb = c * (1 - wall[..., None]) + beige * wall[..., None]
    nrm = n * (1 - wall[..., None]) + blend_normals(n, tnn) * wall[..., None]
    rough = r * (1 - wall) + 0.45 * wall
    save('sz_fac_r2', alb, nrm, rough, ao, 0.4)


def glass_crop():
    """A single green-glass pane from Facade006 (photo texels) for windows."""
    c, n, r, ao = acg('Facade006')
    # Facade006 bay ~73 px, floor 128 px; pane interior near (x 8..62, y 18..112) of a bay
    pane = c[16:112, 6:64]
    return pane


def house():
    """Village house wall: 4 floors x 3 bays, floor 3.0 m, bay 4.0 m -> 12 m square."""
    pxm = S / 12.0
    bc, bn, br, bao = ph('beige_wall_001')
    wall = tile_to(retone(bc, mean=0.80, sat=0.25), int(3.0 * pxm), S)
    wn = tile_to(bn, int(3.0 * pxm), S)
    alb = wall.copy()
    h = np.zeros((S, S), np.float32)
    rough = np.full((S, S), 0.88, np.float32)
    pane = glass_crop()
    yy, xx = np.mgrid[0:S, 0:S]
    grime = np.zeros((S, S), np.float32)
    for f in range(4):
        y_floor = S - int(f * 3.0 * pxm)                  # image row of this floor's slab (bottom-up)
        # slab band 0.22 m
        b0 = y_floor - int(0.22 * pxm)
        alb[max(0, b0):y_floor] *= 0.93
        h[max(0, b0):y_floor] += 0.02
        for b in range(3):
            cx = int((b + 0.5) * 4.0 * pxm)
            ww, wh = int(1.8 * pxm), int(1.45 * pxm)
            x0, x1 = cx - ww // 2, cx + ww // 2
            y1 = y_floor - int(0.95 * pxm); y0 = y1 - wh
            fr = max(3, int(0.07 * pxm))
            # recess + frame
            h[y0:y1, x0:x1] = -0.10
            alb[y0:y1, x0:x1] = np.array([0.74, 0.75, 0.75])
            rough[y0:y1, x0:x1] = 0.35
            g = np.asarray(Image.fromarray((pane * 255).astype(np.uint8)).resize((x1 - x0 - 2 * fr, y1 - y0 - 2 * fr), Image.BICUBIC), np.float32) / 255
            # sky reflection gradient on the glass
            grad = np.linspace(1.18, 0.85, g.shape[0])[:, None, None]
            g = np.clip(g * grad * (0.9 + 0.2 * rng.random()), 0, 1)
            alb[y0 + fr:y1 - fr, x0 + fr:x1 - fr] = g
            rough[y0 + fr:y1 - fr, x0 + fr:x1 - fr] = 0.06
            h[y0 + fr:y1 - fr, x0 + fr:x1 - fr] = -0.14
            # sliding-window mullion
            mx = (x0 + x1) // 2
            alb[y0:y1, mx - fr // 2:mx + fr // 2 + 1] = np.array([0.72, 0.73, 0.73]); h[y0:y1, mx - fr // 2:mx + fr // 2 + 1] = -0.10
            # sill
            alb[y1:y1 + fr, x0 - fr:x1 + fr] = np.array([0.70, 0.69, 0.66]); h[y1:y1 + fr, x0 - fr:x1 + fr] = 0.05
            # rain streaks under the sill corners
            for sx in (x0 + 2, x1 - 2):
                L = int(pxm * (0.6 + 1.6 * rng.random()))
                col = np.exp(-((xx[y1:min(S, y1 + L), :] - sx) / (0.18 * pxm)) ** 2) * np.linspace(1, 0, min(S, y1 + L) - y1)[:, None]
                grime[y1:min(S, y1 + L)] = np.maximum(grime[y1:min(S, y1 + L)], col * 0.25)
            # security grille (防盗网) on ~half the windows
            if rng.random() < 0.55 and f > 0:
                gx0, gx1, gy0, gy1 = x0 - fr, x1 + fr, y0 - fr, y1 + 2 * fr
                for bx in range(gx0, gx1, max(4, int(0.12 * pxm))):
                    alb[gy0:gy1, bx:bx + 2] = np.array([0.80, 0.81, 0.82]); h[gy0:gy1, bx:bx + 2] = 0.12; rough[gy0:gy1, bx:bx + 2] = 0.3
                for by in (gy0, (gy0 + gy1) // 2, gy1 - 3):
                    alb[by:by + 3, gx0:gx1] = np.array([0.78, 0.79, 0.80]); h[by:by + 3, gx0:gx1] = 0.12
            # AC unit beside ~half the windows
            if rng.random() < 0.5:
                aw, ah = int(0.80 * pxm), int(0.55 * pxm)
                side = 1 if rng.random() < 0.5 else -1
                ax0 = (x1 + int(0.2 * pxm)) if side > 0 else (x0 - int(0.2 * pxm) - aw)
                ay1 = y1 + int(0.1 * pxm); ay0 = ay1 - ah
                if 0 <= ax0 and ax0 + aw < S:
                    shade = 0.80 + 0.06 * rng.random()
                    alb[ay0:ay1, ax0:ax0 + aw] = shade
                    h[ay0:ay1, ax0:ax0 + aw] = 0.30
                    rough[ay0:ay1, ax0:ax0 + aw] = 0.6
                    fcx, fcy, rr = ax0 + int(aw * 0.62), (ay0 + ay1) // 2, int(ah * 0.36)
                    dm = (xx[ay0:ay1, ax0:ax0 + aw] - fcx) ** 2 + (yy[ay0:ay1, ax0:ax0 + aw] - fcy) ** 2 < rr * rr
                    sub = alb[ay0:ay1, ax0:ax0 + aw]; sub[dm] *= 0.55
                    for gy in range(ay0 + 3, ay1 - 2, 4):
                        alb[gy, ax0 + 3:ax0 + int(aw * 0.35)] *= 0.8
                    grime[ay1:min(S, ay1 + int(0.8 * pxm)), ax0:ax0 + aw] = np.maximum(grime[ay1:min(S, ay1 + int(0.8 * pxm)), ax0:ax0 + aw], 0.18)
    grime = blur(grime, 3)
    alb = alb * (1 - grime[..., None] * 0.9)
    nrm = blend_normals(wn, normal_from_height(blur(h, 0.7), 0.6, pxm / 1.0 * 0.05))
    save('sz_fac_h', alb, nrm, rough)


STORES = {
    'sz_store': [('便利店', (0.80, 0.10, 0.10), (1, 1, 1), '24小时营业'), ('茶餐厅', (0.95, 0.93, 0.88), (0.10, 0.25, 0.55), '港式 · 早茶 · 烧腊')],
    'sz_store2': [('大药房', (0.10, 0.45, 0.28), (1, 1, 1), '医保定点 · 便民药店'), ('五金电器', (0.12, 0.20, 0.42), (1.0, 0.85, 0.25), '水电 · 灯具 · 工具')],
}


def storefront():
    for k, v in STORES.items():
        storefront_one(k, v)


def storefront_one(outname, shops):
    """Two shopfronts side by side: 12 m wide x 6 m tall, 2048 x 1024 (170 px/m)."""
    W, H = 2048, 1024
    pxm = W / 12.0
    alb = np.zeros((H, W, 3), np.float32)
    h = np.zeros((H, W), np.float32)
    rough = np.full((H, W), 0.5, np.float32)
    # interior source: Facade023A windows (people/furniture silhouettes)
    ic = img(f'{RAW}/acg/Facade023A/Facade023A_1K-JPG_Color.jpg', 1024)
    gc, gn, gr, gao = acg('Concrete031')
    granite = tile_to(retone(gc, mean=0.22, sat=0.1), int(1.5 * pxm), max(W, H))[:H, :W]
    font = ImageFont.truetype(FONT, int(0.95 * pxm))
    small = ImageFont.truetype(FONT, int(0.32 * pxm))
    def Y(m):  # metres above ground -> image row
        return int(H - m * pxm)
    for k, (name, bg, fg, sub) in enumerate(shops):
        x0, x1 = int(k * 6 * pxm), int((k + 1) * 6 * pxm)
        # granite base 0..0.35 m and pilasters
        alb[Y(0.35):, x0:x1] = granite[Y(0.35):, x0:x1]
        rough[Y(0.35):, x0:x1] = 0.4
        # glass zone 0.35..4.0 m
        gy0, gy1 = Y(4.0), Y(0.35)
        crop = ic[300:300 + 240, ((k + len(outname)) * 380) % 600:((k + len(outname)) * 380) % 600 + 420]
        inter = np.asarray(Image.fromarray((crop * 255).astype(np.uint8)).resize((x1 - x0, gy1 - gy0), Image.BICUBIC), np.float32) / 255
        inter = blur(inter, 7)
        inter = retone(inter, mean=0.17, sat=0.6)
        inter = inter * np.linspace(1.6, 0.7, gy1 - gy0)[:, None, None]
        # warm ceiling-light glow and a soft sky reflection band across the glass
        t = np.linspace(0, 1, gy1 - gy0)[:, None, None]
        inter = inter + np.array([0.10, 0.08, 0.05]) * np.exp(-((t - 0.08) / 0.08) ** 2)
        inter = inter + np.array([0.06, 0.07, 0.08]) * np.exp(-((t - 0.45) / 0.18) ** 2)
        alb[gy0:gy1, x0:x1] = np.clip(inter, 0, 1)
        rough[gy0:gy1, x0:x1] = 0.05
        h[gy0:gy1, x0:x1] = -0.12
        # mullions every 1.5 m + transom at 3.0 m
        fr = int(0.07 * pxm)
        for mx in np.arange(0, 6.01, 1.5):
            c = x0 + int(mx * pxm)
            alb[gy0:gy1, max(x0, c - fr):min(x1, c + fr)] = (0.20, 0.21, 0.22); h[gy0:gy1, max(x0, c - fr):min(x1, c + fr)] = 0.0; rough[gy0:gy1, max(x0, c - fr):min(x1, c + fr)] = 0.35
        for my in (3.0, 4.0 - 0.07):
            r = Y(my)
            alb[r - fr:r + fr, x0:x1] = (0.20, 0.21, 0.22); h[r - fr:r + fr, x0:x1] = 0.0; rough[r - fr:r + fr, x0:x1] = 0.35
        # door (bay 2): darker glass + push bar
        dx0, dx1 = x0 + int(1.5 * pxm) + fr, x0 + int(3.0 * pxm) - fr
        alb[Y(2.4):gy1, dx0:dx1] *= 0.8
        alb[Y(1.15):Y(1.05), dx0 + 10:dx1 - 10] = (0.75, 0.76, 0.77)
        # signboard 4.2..5.8 m
        sy0, sy1 = Y(5.8), Y(4.2)
        alb[Y(6.0):sy0, x0:x1] = (0.55, 0.55, 0.54); alb[sy1:Y(4.0), x0:x1] = (0.25, 0.25, 0.26)
        board = Image.new('RGB', (x1 - x0 - int(0.3 * pxm), sy1 - sy0), tuple(int(v * 255) for v in bg))
        d = ImageDraw.Draw(board)
        bw, bh = board.size
        tb = d.textbbox((0, 0), name, font=font)
        d.text(((bw - (tb[2] - tb[0])) // 2 - tb[0], int(bh * 0.08) - tb[1] + 4), name, font=font, fill=tuple(int(v * 255) for v in fg))
        sb = d.textbbox((0, 0), sub, font=small)
        d.text(((bw - (sb[2] - sb[0])) // 2 - sb[0], int(bh * 0.72) - sb[1]), sub, font=small, fill=tuple(int(v * 255) for v in fg))
        bd = np.asarray(board, np.float32) / 255
        # weathering: slight grime gradient + photo grain from the concrete
        bd = bd * (0.92 + 0.08 * np.linspace(1, 0.85, bh)[:, None, None]) * (0.95 + 0.05 * granite[:bh, :bw] / max(1e-3, granite.mean()))
        bx0 = x0 + int(0.15 * pxm)
        alb[sy0:sy1, bx0:bx0 + bw] = np.clip(bd, 0, 1)
        rough[sy0:sy1, x0:x1] = 0.45
        h[sy0:sy1, x0:x1] = 0.08
        # pilasters at both ends (granite)
        pw = int(0.15 * pxm)
        for px0 in (x0, x1 - pw):
            alb[Y(6.0):, px0:px0 + pw] = granite[Y(6.0):, px0:px0 + pw] * 1.6
            h[Y(6.0):, px0:px0 + pw] = 0.10
            rough[Y(6.0):, px0:px0 + pw] = 0.4
    nrm = normal_from_height(blur(h, 0.8), 0.6, pxm * 0.05)
    Image.fromarray((np.clip(alb, 0, 1) * 255 + 0.5).astype(np.uint8)).save(f'{OUT}/{outname}_a.jpg', quality=90, optimize=True)
    pack = np.stack([nrm[..., 0], nrm[..., 1], rough], -1)
    Image.fromarray((np.clip(pack, 0, 1) * 255 + 0.5).astype(np.uint8)).save(f'{OUT}/{outname}_p.jpg', quality=92, optimize=True)
    print('wrote', outname)


def shutter():
    d = f'{RAW}/ph_models/rollershutter_door/textures'
    c = np.asarray(Image.open(f'{d}/rollershutter_door_diff_1k.jpg').convert('RGB'), np.float32) / 255
    n = np.asarray(Image.open(f'{d}/rollershutter_door_nor_gl_1k.jpg').convert('RGB'), np.float32) / 255
    a = np.asarray(Image.open(f'{d}/rollershutter_door_arm_1k.jpg').convert('RGB'), np.float32) / 255
    # the corrugated curtain occupies roughly x 0..0.70, y 0.25..1.0 of the atlas (checked visually)
    y0, y1, x0, x1 = int(0.25 * 1024), 1024, 0, int(0.70 * 1024)
    cr = lambda m: np.asarray(Image.fromarray((m[y0:y1, x0:x1] * 255).astype(np.uint8)).resize((512, 512), Image.LANCZOS), np.float32) / 255
    c2, n2, a2 = cr(c), cr(n), cr(a)
    Image.fromarray((retone(c2, mean=0.55, sat=0.6) * 255).astype(np.uint8)).save(f'{OUT}/sz_shutter_a.jpg', quality=88)
    Image.fromarray((np.stack([n2[..., 0], n2[..., 1], a2[..., 1]], -1) * 255).astype(np.uint8)).save(f'{OUT}/sz_shutter_p.jpg', quality=92)
    print('wrote sz_shutter')


if __name__ == '__main__':
    which = sys.argv[4:] or ['ground', 'facades', 'house', 'storefront', 'shutter']
    for w in which:
        globals()[w]()
