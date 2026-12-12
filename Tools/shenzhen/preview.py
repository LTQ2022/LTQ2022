#!/usr/bin/env python3
"""Top-down + oblique previews of the Shenzhen layout (matplotlib)."""
import math, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import matplotlib
matplotlib.use('Agg')
import matplotlib.pyplot as plt
from matplotlib.patches import Polygon, Rectangle, FancyBboxPatch
from matplotlib.collections import PolyCollection, LineCollection
import gen_layout as G

OUTDIR = sys.argv[1] if len(sys.argv) > 1 else '/workspace/work'
P = G.PREV

TYPE_COL = {'highrise': '#5d7fa3', 'office': '#7a9cc0', 'shop': '#c9b48f', 'residential': '#d9cdb8', 'house': '#c98f6b'}

def deck_polys(d):
    polys, ys = [], []
    pts, fr = d['pts'], d['frame']
    for i in range(len(pts) - 1):
        a, b = pts[i], pts[i + 1]; ra, rb = fr[i][1], fr[i + 1][1]
        polys.append([(a[0] - ra[0] * a[3], a[1] - ra[1] * a[3]), (a[0] + ra[0] * a[4], a[1] + ra[1] * a[4]),
                      (b[0] + rb[0] * b[4], b[1] + rb[1] * b[4]), (b[0] - rb[0] * b[3], b[1] - rb[1] * b[3])])
        ys.append((a[2] + b[2]) / 2)
    return polys, ys

def draw_top(ax, window=None, detail=True):
    x0, z0, x1, z1 = P['bounds']
    ax.add_patch(Rectangle((x0 - 200, z0 - 200), x1 - x0 + 400, z1 - z0 + 400, color='#7f9a63', zorder=0))
    g = []
    for line in P['G']:
        v = list(map(float, line.split()[1:]))
        g.append([(v[0], v[1]), (v[2], v[3]), (v[4], v[5]), (v[6], v[7])])
    ax.add_collection(PolyCollection(g, facecolors='#3b3d40', edgecolors='none', zorder=1))
    for b in P['blocks']:
        col = {0: '#b9b5ac', 1: '#8fae6e', 2: '#a9a49a'}[b['kind']]
        ax.add_patch(Rectangle((b['x0'], b['z0']), b['x1'] - b['x0'], b['z1'] - b['z0'], facecolor='#cfcac0', edgecolor='#e8e4dc', lw=0.3, zorder=2))
        s = b['s']
        if s > 0 and b['x1'] - b['x0'] > 2 * s and b['z1'] - b['z0'] > 2 * s:
            ax.add_patch(Rectangle((b['x0'] + s, b['z0'] + s), b['x1'] - b['x0'] - 2 * s, b['z1'] - b['z0'] - 2 * s, facecolor=col, edgecolor='none', zorder=2.1))
    # markings
    if detail:
        segs, cols, lws = [], [], []
        for line in P['M']:
            v = line.split()
            c = int(v[1]); w = float(v[2]); a = (float(v[3]), float(v[5])); b = (float(v[6]), float(v[8]))
            segs.append([a, b]); cols.append('#f2f2f2' if c == 0 else '#f0c419'); lws.append(w)
        ax.add_collection(LineCollection(segs, colors=cols, linewidths=0.35, zorder=3))
    # decks, by height (later = higher drawn on top)
    allq = []
    for d in P['decks']:
        polys, ys = deck_polys(d)
        allq += list(zip(polys, ys))
    allq.sort(key=lambda t: t[1])
    cmap = plt.get_cmap('plasma')
    ax.add_collection(PolyCollection([q for q, y in allq], facecolors=[cmap(0.15 + 0.75 * y / 7.3) for q, y in allq],
                                     edgecolors='none', alpha=0.95, zorder=4))
    for d in P['decks']:
        pts, fr, fl = d['pts'], d['frame'], d['flags']
        for side, bit in ((-1, 1), (1, 2)):
            seg = []
            for i in range(len(pts) - 1):
                if fl[i] & bit and fl[i + 1] & bit:
                    a, b = pts[i], pts[i + 1]
                    wa = a[3] if side < 0 else a[4]; wb = b[3] if side < 0 else b[4]
                    seg.append([(a[0] + fr[i][1][0] * side * wa, a[1] + fr[i][1][1] * side * wa),
                                (b[0] + fr[i + 1][1][0] * side * wb, b[1] + fr[i + 1][1][1] * side * wb)])
            ax.add_collection(LineCollection(seg, colors='#ffffff', linewidths=0.9, zorder=4.5))
    for line in P['W']:
        v = line.split(); t = int(v[1])
        ax.plot([float(v[2]), float(v[5])], [float(v[4]), float(v[7])], color={0: '#e0e0e0', 1: '#9fb3c8', 2: '#6b6b6b', 3: '#3a6b4a', 4: '#3a6b4a'}[t],
                lw={0: 0.7, 1: 0.6, 2: 1.4, 3: 0.6, 4: 0.6}[t], zorder=4.4)
    for p in P['piers']:
        ax.add_patch(Rectangle((p[0] - 1.1, p[1] - 1.1), 2.2, 2.2, color='#202020', zorder=4.2))
    # buildings
    for s in P['slots']:
        hcol = TYPE_COL[s['type']]
        ax.add_patch(Rectangle((s['cx'] - s['w'] / 2, s['cz'] - s['d'] / 2), s['w'], s['d'], facecolor=hcol,
                               edgecolor='#333333', lw=0.25, zorder=5 + min(s['h'], 600) / 1000.0))
    if detail:
        ax.scatter([t[0] for t in P['trees']], [t[2] for t in P['trees']], s=1.2, c='#2f6b2f', zorder=6, linewidths=0)
        ax.scatter([l[0] for l in P['lamps']], [l[2] for l in P['lamps']], s=0.6, c='#ffe08a', zorder=6, linewidths=0)
    sp = P['spawn']
    ax.plot(sp['car'][0], sp['car'][2], marker='>', color='red', ms=6, zorder=9)
    ax.plot(sp['walker'][0], sp['walker'][2], marker='o', color='magenta', ms=3, zorder=9)
    ax.set_aspect('equal')
    if window:
        ax.set_xlim(window[0], window[2]); ax.set_ylim(window[1], window[3])
    else:
        ax.set_xlim(x0 - 20, x1 + 20); ax.set_ylim(z0 - 20, z1 + 20)

def save_top(path, window=None, size=(26, 22), dpi=150, title=None, detail=True):
    fig, ax = plt.subplots(figsize=size)
    draw_top(ax, window, detail)
    ax.set_title(title or 'Shenzhen (深城) layout - top-down, metres (x east, z north). Deck colour = height 0..7.3 m', fontsize=14)
    ax.grid(False)
    fig.tight_layout()
    fig.savefig(path, dpi=dpi)
    plt.close(fig)
    print('wrote', path)

# ---------------------------------------------------------------- oblique 3D (painter's algorithm)
def oblique(path, centre, radius, yaw_deg=35.0, pitch_deg=32.0, size=(22, 13), dpi=130, title=''):
    cx, cz = centre
    cyaw, syaw = math.cos(math.radians(yaw_deg)), math.sin(math.radians(yaw_deg))
    cp, spt = math.cos(math.radians(pitch_deg)), math.sin(math.radians(pitch_deg))
    def proj(x, y, z):
        dx, dz = x - cx, z - cz
        u = dx * cyaw - dz * syaw          # screen x
        v = dx * syaw + dz * cyaw          # depth (away)
        sy = v * spt + y * cp              # screen y
        depth = v * cp - y * spt
        return (u, sy, depth)
    faces = []   # (depth, poly2d, color)
    def add(poly3, color):
        pr = [proj(*p) for p in poly3]
        d = sum(p[2] for p in pr) / len(pr)
        faces.append((d, [(p[0], p[1]) for p in pr], color))
    def inwin(x, z, pad=0):
        return abs(x - cx) < radius + pad and abs(z - cz) < radius + pad
    def shade(col, k):
        import matplotlib.colors as mc
        r, g, b = mc.to_rgb(col)
        return (r * k, g * k, b * k)
    # ground
    add([(cx - radius, 0, cz - radius), (cx + radius, 0, cz - radius), (cx + radius, 0, cz + radius), (cx - radius, 0, cz + radius)], '#7f9a63')
    for line in P['G']:
        v = list(map(float, line.split()[1:]))
        if not any(inwin(v[i], v[i + 1], 50) for i in (0, 2, 4, 6)): continue
        add([(max(cx - radius, min(cx + radius, v[i])), 0.0, max(cz - radius, min(cz + radius, v[i + 1]))) for i in (0, 2, 4, 6)], '#3b3d40')
    for b in P['blocks']:
        if b['x1'] < cx - radius or b['x0'] > cx + radius or b['z1'] < cz - radius or b['z0'] > cz + radius: continue
        x0, x1 = max(b['x0'], cx - radius), min(b['x1'], cx + radius); z0, z1 = max(b['z0'], cz - radius), min(b['z1'], cz + radius)
        add([(x0, 0.15, z0), (x1, 0.15, z0), (x1, 0.15, z1), (x0, 0.15, z1)], {0: '#bdb8ae', 1: '#8fae6e', 2: '#aaa59b'}[b['kind']])
    for d in P['decks']:
        pts, fr, bot = d['pts'], d['frame'], d['bot']
        for i in range(len(pts) - 1):
            a, b = pts[i], pts[i + 1]
            if not inwin(a[0], a[1]): continue
            ra, rb = fr[i][1], fr[i + 1][1]
            La = (a[0] - ra[0] * a[3], a[1] - ra[1] * a[3]); Ra = (a[0] + ra[0] * a[4], a[1] + ra[1] * a[4])
            Lb = (b[0] - rb[0] * b[3], b[1] - rb[1] * b[3]); Rb = (b[0] + rb[0] * b[4], b[1] + rb[1] * b[4])
            add([(La[0], a[2], La[1]), (Ra[0], a[2], Ra[1]), (Rb[0], b[2], Rb[1]), (Lb[0], b[2], Lb[1])], '#45474b')
            for (A, B) in ((La, Lb), (Ra, Rb)):
                add([(A[0], a[2], A[1]), (B[0], b[2], B[1]), (B[0], bot[i + 1], B[1]), (A[0], bot[i], A[1])], '#a8a49c')
            for side, bit, A, B in ((-1, 1, La, Lb), (1, 2, Ra, Rb)):
                if d['flags'][i] & bit and d['flags'][i + 1] & bit:
                    add([(A[0], a[2], A[1]), (B[0], b[2], B[1]), (B[0], b[2] + 1.1, B[1]), (A[0], a[2] + 1.1, A[1])], '#c9c5bd')
    for p in P['piers']:
        if not inwin(p[0], p[1]): continue
        for (dx, dz) in ((1, 0), (0, 1), (-1, 0), (0, -1)):
            ex, ez = p[0] + dx * 1.1, p[1] + dz * 1.1
            add([(ex - dz * 1.1, 0, ez + dx * 1.1), (ex + dz * 1.1, 0, ez - dx * 1.1), (ex + dz * 1.1, p[3], ez - dx * 1.1), (ex - dz * 1.1, p[3], ez + dx * 1.1)], '#8d8a84')
    for s in P['slots']:
        if not inwin(s['cx'], s['cz']): continue
        x0, x1 = s['cx'] - s['w'] / 2, s['cx'] + s['w'] / 2; z0, z1 = s['cz'] - s['d'] / 2, s['cz'] + s['d'] / 2
        y0, y1 = s['base'], s['base'] + s['h']
        col = TYPE_COL[s['type']]
        add([(x0, y1, z0), (x1, y1, z0), (x1, y1, z1), (x0, y1, z1)], shade(col, 1.1 if s['type'] != 'highrise' else 0.95))
        for (A, B, k) in (((x0, z0), (x1, z0), 0.78), ((x1, z0), (x1, z1), 0.9), ((x1, z1), (x0, z1), 0.7), ((x0, z1), (x0, z0), 0.85)):
            add([(A[0], y0, A[1]), (B[0], y0, B[1]), (B[0], y1, B[1]), (A[0], y1, A[1])], shade(col, k))
    for t in P['trees']:
        if not inwin(t[0], t[2]): continue
        h, r = t[3], t[4]
        add([(t[0] - r, t[1] + h * 0.45, t[2]), (t[0] + r, t[1] + h * 0.45, t[2]), (t[0] + r * 0.6, t[1] + h, t[2]), (t[0] - r * 0.6, t[1] + h, t[2])], '#3c6e34')
    # car-size reference (1.85 x 4.8 x 1.45 m) at spawn
    sp = P['spawn']['car']
    add([(sp[0] - 2.4, 1.45, sp[2] - 0.92), (sp[0] + 2.4, 1.45, sp[2] - 0.92), (sp[0] + 2.4, 1.45, sp[2] + 0.92), (sp[0] - 2.4, 1.45, sp[2] + 0.92)], 'red')
    faces.sort(key=lambda f: -f[0])
    fig, ax = plt.subplots(figsize=size)
    ax.add_collection(PolyCollection([f[1] for f in faces], facecolors=[f[2] for f in faces], edgecolors=[(0, 0, 0, 0.15)], linewidths=0.2))
    us = [p[0] for f in faces for p in f[1]]; vs = [p[1] for f in faces for p in f[1]]
    ax.set_xlim(min(us), max(us)); ax.set_ylim(min(vs), max(vs))
    ax.set_aspect('equal'); ax.axis('off'); ax.set_title(title, fontsize=13)
    fig.tight_layout(); fig.savefig(path, dpi=dpi); plt.close(fig)
    print('wrote', path, 'faces', len(faces))

if __name__ == '__main__':
    save_top(os.path.join(OUTDIR, 'shenzhen_preview.png'), detail=False, size=(24, 20.5), dpi=140)
    save_top(os.path.join(OUTDIR, 'shenzhen_zoom_flyover.png'), (-260, -260, 260, 260), (20, 20), 130,
             'Interchange 1: N-S expressway flyover over Shennan Blvd (frontage roads at grade, slip gaps)')
    save_top(os.path.join(OUTDIR, 'shenzhen_zoom_cloverleaf.png'), (-420, -1010, 420, -190), (20, 20), 130,
             'Interchange 2: cloverleaf, E-W expressway passes over N-S expressway (loops + outer ramps)')
    save_top(os.path.join(OUTDIR, 'shenzhen_zoom_spawn.png'), (-700, -120, -400, 120), (18, 14.4), 130,
             'Spawn area (red = car, magenta = walker) on Shennan Blvd, CBD blocks')
    oblique(os.path.join(OUTDIR, 'shenzhen_oblique_cloverleaf.png'), (0, -600), 330, 30, 30, title='Oblique: cloverleaf (Binhe over N-S expressway)')
    oblique(os.path.join(OUTDIR, 'shenzhen_oblique_cbd.png'), (-250, 0), 420, 20, 24, title='Oblique: CBD + flyover over Shennan Blvd (red box at spawn = car size)')
