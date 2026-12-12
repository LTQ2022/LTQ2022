#!/usr/bin/env python3
"""Shenzhen ('深城') map layout generator -- batch 1.

Single source of truth for the map layout. Writes
  Assets/Resources/Shenzhen/sz_layout.txt   (read at runtime by ShenzhenBuilder.cs)
and (optionally) preview PNGs.

Hand-designed, Futian-inspired layout (NOT OSM data): a CBD with
super-tall towers south/north of an 8-lane boulevard (Shennan Blvd
style), an urban N-S expressway with a flyover over the boulevard and
at-grade frontage roads, a full cloverleaf where an E-W expressway
(Binhe style) passes OVER the N-S expressway, low-rise house districts,
and a reserved, fenced lot for the batch-2 race circuit.

Coordinates: Unity world metres, x = east, z = north, y = up.
worldScale 1 -- everything here is true real-world size.

Scale table (metres):
  lane, urban                3.50      lane, expressway        3.75
  expressway shoulder out    3.00      shoulder in             0.75
  ramp lane                  3.75      (+0.6 left / +3.0 right shoulder)
  boulevard median           6.00      sidewalk                2-5
  curb height                0.15      crosswalk stripe   0.45 x 5.0
  lane line width            0.15      dash urban 4/6, expressway 6/9
  overpass deck top          7.30      deck depth              1.80
  overpass clearance         5.50      max ramp grade  5.8 % (smoothstep)
  shop ground floor          5.0-5.5   office floor            3.9-4.2
  residential floor          2.95      house floor             3.0
  high-rise                  100-400 (+ one 599 m landmark tower)
  jersey barrier             0.81      deck parapet            1.10
"""
import math, os, random, sys, json

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, '..', '..'))
OUT = os.path.join(REPO, 'Assets', 'Resources', 'Shenzhen', 'sz_layout.txt')

rng = random.Random(20261212)

# ------------------------------------------------------------ constants
LANE_U = 3.5
LANE_X = 3.75
BV_HALF = 17.0        # boulevard: median 3 + 4 x 3.5 per side
BV_MED = 3.0          # half median
SC_HALF = 7.0         # secondary: 2 x 3.5 per side, undivided
LS_HALF = 3.5         # local: 1 x 3.5 per side
FR_HALF = 3.75        # frontage: one-way 2 x 3.5 + 0.5
EX_HALF = 15.5        # expressway: 0.5 barrier + 0.75 + 3x3.75 + 3.0
EX_AUX = 19.25        # with auxiliary lane (+3.75)
CURB_H = 0.15
DECK_TOP = 7.30
DECK_D = 1.80
SOLID_BELOW = 4.6     # deck top below this -> solid embankment, else viaduct
PLATEAU = 30.0        # half length of the full-height span
RAMP_LEN = 190.0      # smoothstep ramp length
FLY_PLATEAU = 25.0

XC = 0.0              # N-S expressway centre x
ZS = 0.0              # Shennan centre z
ZB = -600.0           # Binhe centre z
FR_C = 21.75          # frontage centre |x|
FR_Z0, FR_Z1 = -270.0, 780.0
NORTH_Z, SOUTH_Z = 780.0, -1000.0
WEST_X, EAST_X = -1050.0, 1050.0

LOOP_R = 45.0
LOOP_OFF = 14.375     # aux-lane centre offset from road centre
LOOP_C = LOOP_OFF + LOOP_R   # 59.375 loop centre (rel, both axes)
OUTER_C = 200.0       # outer ramp diagonal line x+z=c (rel)
OUTER_FILLET = 100.0
OUTER_PAR = 80.0      # parallel diverge/merge lane length

RAMP_WL, RAMP_WR = 2.5, 4.75   # loop ribbon: left / right half widths

# ------------------------------------------------------------ helpers
def smooth(t):
    t = max(0.0, min(1.0, t))
    return t * t * (3 - 2 * t)

def prof(d, plateau=PLATEAU, length=RAMP_LEN, top=DECK_TOP):
    """deck top height vs distance from the crossing centre."""
    d = abs(d)
    if d <= plateau:
        return top
    t = (plateau + length - d) / length
    return 0.01 + (top - 0.01) * smooth(t)

def hB(x):  # Binhe deck height at world x
    return prof(x - XC)

def hF(z):  # N-S flyover deck height at world z
    return prof(z - ZS, FLY_PLATEAU)

def lerp(a, b, t):
    return a + (b - a) * t

def r2(v):
    return ('%.2f' % v).rstrip('0').rstrip('.') if abs(v) < 1e7 else str(v)

def r3(v):
    return ('%.3f' % v).rstrip('0').rstrip('.')

def rot(p, k):
    x, z = p
    for _ in range(k % 4):
        x, z = -z, x
    return (x, z)

def norm(dx, dz):
    l = math.hypot(dx, dz)
    return (dx / l, dz / l) if l > 1e-9 else (0.0, 0.0)

# ------------------------------------------------------------ output buffers
L = {k: [] for k in 'G R D M B S T LP K W P N F X'.split()}
stats = {}

# ============================================================ ROADS (at grade, straight)
# road: dict(id, kind, axis('x' = runs E-W along x / 'z' = runs N-S), c, a0, a1, hw)
roads = []

def road(rid, kind, axis, c, a0, a1, hw=None, oneway=0, lanes=None):
    hw = hw if hw is not None else {'BV': BV_HALF, 'SC': SC_HALF, 'LS': LS_HALF, 'FR': FR_HALF, 'EX': EX_HALF}[kind]
    r = dict(id=rid, kind=kind, axis=axis, c=c, a0=min(a0, a1), a1=max(a0, a1), hw=hw, oneway=oneway)
    roads.append(r)
    return r

# boundary ring
road('north', 'SC', 'x', NORTH_Z, WEST_X, EAST_X)
road('south', 'SC', 'x', SOUTH_Z, WEST_X, EAST_X)
road('west', 'SC', 'z', WEST_X, SOUTH_Z, NORTH_Z)
road('east', 'SC', 'z', EAST_X, SOUTH_Z, NORTH_Z)
# Shennan Blvd
road('shennan', 'BV', 'x', ZS, WEST_X, EAST_X)
# N-S expressway at-grade segments (flyover over Shennan in between)
road('ex_n', 'EX', 'z', XC, 215.0, NORTH_Z)
road('ex_s', 'EX', 'z', XC, SOUTH_Z, -215.0)
# Binhe at-grade segments (elevated over the N-S expressway)
road('bh_w', 'EX', 'x', ZB, WEST_X, -215.0)
road('bh_e', 'EX', 'x', ZB, 215.0, EAST_X)
# frontage roads: east one-way northbound (+1), west one-way southbound (-1)
road('fr_e', 'FR', 'z', FR_C, FR_Z0, FR_Z1, oneway=+1)
road('fr_w', 'FR', 'z', -FR_C, FR_Z0, FR_Z1, oneway=-1)

# secondary grid
W_X = [-825.0, -650.0, -475.0, -300.0, -150.0]
E_X = [150.0, 300.0, 475.0, 650.0, 825.0]
for x in W_X:
    road('n%d' % x, 'SC', 'z', x, -387.0, NORTH_Z)
for x in E_X:
    if x in (150.0, 475.0, 825.0):
        road('n%d' % x, 'SC', 'z', x, 0.0, NORTH_Z)      # north of Shennan only
    else:
        road('n%d' % x, 'SC', 'z', x, -387.0, NORTH_Z)
for z in [150.0, 300.0, 430.0, 560.0]:
    road('wz%d' % z, 'SC', 'x', z, WEST_X, -FR_C)
for z in [300.0, 430.0, 560.0]:
    road('ez%d' % z, 'SC', 'x', z, FR_C, EAST_X)
for z in [-100.0, -290.0]:
    road('wz%d' % z, 'SC', 'x', z, WEST_X, -150.0 if z == -290.0 else -FR_C)
road('wz-200', 'SC', 'x', -200.0, WEST_X, -FR_C)
road('ez-200', 'SC', 'x', -200.0, FR_C, EAST_X)
road('wz-387', 'SC', 'x', -387.0, WEST_X, -150.0)
road('ez-387', 'SC', 'x', -387.0, 300.0, EAST_X)
# south-of-city service roads along Binhe and the far south
road('wsv-550', 'SC', 'x', -550.0, WEST_X, -450.0)
road('esv-550', 'SC', 'x', -550.0, 450.0, EAST_X)
road('wsv-650', 'SC', 'x', -650.0, WEST_X, -450.0)
road('esv-650', 'SC', 'x', -650.0, 450.0, EAST_X)
road('w-450a', 'SC', 'z', -450.0, -550.0, -387.0)
road('w-450b', 'SC', 'z', -450.0, SOUTH_Z, -650.0)
road('e450a', 'SC', 'z', 450.0, -550.0, -387.0)
road('e450b', 'SC', 'z', 450.0, SOUTH_Z, -650.0)
road('e650b', 'SC', 'z', 650.0, SOUTH_Z, -650.0)
road('e850b', 'SC', 'z', 850.0, SOUTH_Z, -650.0)
road('e650a', 'SC', 'z', 650.0, -550.0, -387.0)
road('e850a', 'SC', 'z', 850.0, -550.0, -387.0)
road('ez-800', 'SC', 'x', -800.0, 450.0, EAST_X)

# local streets in the house districts (inserted between SC lines)
LS_SE_X = [86.0, 225.0, 387.5, 562.5, 737.5, 900.0, 975.0]
LS_SE_Z = [-100.0, -293.5]
for x in LS_SE_X:
    road('lsx%d' % x, 'LS', 'z', x, -387.0 if x > 300 else -270.0, 0.0)
for z in LS_SE_Z:
    road('lsz%d' % z, 'LS', 'x', z, FR_C if z > -270 else 300.0, EAST_X)
for x in [550.0, 750.0, 950.0]:
    road('lsxm%d' % x, 'LS', 'z', x, -550.0, -387.0)
    road('lsxs%d' % x, 'LS', 'z', x, SOUTH_Z, -650.0)
road('lszm-468', 'LS', 'x', -468.5, 450.0, EAST_X)
road('lszs-725', 'LS', 'x', -725.0, 450.0, EAST_X)
road('lszs-900', 'LS', 'x', -900.0, 450.0, EAST_X)

def road_rect(r):
    if r['axis'] == 'x':
        return (r['a0'], r['c'] - r['hw'], r['a1'], r['c'] + r['hw'])
    return (r['c'] - r['hw'], r['a0'], r['c'] + r['hw'], r['a1'])

# ------------------------------------------------------------ intersections
inters = []   # dict(x, z, ew, ns, box)
for a in roads:
    if a['axis'] != 'x':
        continue
    for b in roads:
        if b['axis'] != 'z':
            continue
        if a['a0'] - 0.01 <= b['c'] <= a['a1'] + 0.01 and b['a0'] - 0.01 <= a['c'] <= b['a1'] + 0.01:
            box = (b['c'] - b['hw'], a['c'] - a['hw'], b['c'] + b['hw'], a['c'] + a['hw'])
            inters.append(dict(x=b['c'], z=a['c'], ew=a, ns=b, box=box))
stats['intersections_at_grade'] = len(inters)

def is_major(r):
    return r['kind'] in ('BV', 'SC', 'FR', 'EX')

# ============================================================ GROUND ASPHALT
def G_rect(x0, z0, x1, z1):
    L['G'].append('G %s %s %s %s %s %s %s %s' % tuple(map(r2, (x0, z0, x1, z0, x1, z1, x0, z1))))

def G_quad(pts):
    L['G'].append('G ' + ' '.join(r2(v) for p in pts for v in p))

carriageway = []   # rects (x0,z0,x1,z1) where a pier may never stand
for r in roads:
    x0, z0, x1, z1 = road_rect(r)
    if r['kind'] == 'BV':
        G_rect(x0, r['c'] - r['hw'], x1, r['c'] - BV_MED)
        G_rect(x0, r['c'] + BV_MED, x1, r['c'] + r['hw'])
    else:
        G_rect(x0, z0, x1, z1)
    if r['kind'] == 'BV':   # median is not carriageway
        carriageway.append((x0, r['c'] - r['hw'], x1, r['c'] - BV_MED))
        carriageway.append((x0, r['c'] + BV_MED, x1, r['c'] + r['hw']))
    else:
        carriageway.append((x0, z0, x1, z1))

# ============================================================ ZONES / BLOCKS
blocks = []   # dict(x0,z0,x1,z1, s, kind, zone, r=[r_ne, r_nw, r_sw, r_se], edges)
def lines_of(axis, lo, hi):
    """road lines crossing the span [lo,hi] in the given axis."""
    pass

def mk_zone(name, xl, zl, s, kind, cat):
    """xl/zl: list of (pos, hw, is_road). Cells between consecutive lines become blocks."""
    zx0, zx1 = xl[0][0], xl[-1][0]
    zz0, zz1 = zl[0][0], zl[-1][0]
    # no zone-wide asphalt: rounded-corner gaps are filled exactly in ShenzhenBuilder.Platform
    for i in range(len(xl) - 1):
        for j in range(len(zl) - 1):
            x0 = xl[i][0] + xl[i][1]; x1 = xl[i + 1][0] - xl[i + 1][1]
            z0 = zl[j][0] + zl[j][1]; z1 = zl[j + 1][0] - zl[j + 1][1]
            rw = xl[i][2]; re = xl[i + 1][2]; rs = zl[j][2]; rn = zl[j + 1][2]
            def rad(a, b, ha, hb):
                if not (a and b):
                    return 0.0
                return 4.0 if min(ha, hb) <= LS_HALF else 8.0
            # corner order NE, NW, SW, SE
            rr = [rad(re, rn, xl[i + 1][1], zl[j + 1][1]), rad(rw, rn, xl[i][1], zl[j + 1][1]),
                  rad(rw, rs, xl[i][1], zl[j][1]), rad(re, rs, xl[i + 1][1], zl[j][1])]
            ss = s
            if zl[j][1] >= BV_HALF or zl[j + 1][1] >= BV_HALF:
                ss = max(s, 5.0)
            blocks.append(dict(x0=x0, z0=z0, x1=x1, z1=z1, s=ss, kind=kind, zone=name, cat=cat, r=rr,
                               edges=dict(w=(rw, xl[i][1]), e=(re, xl[i + 1][1]), s=(rs, zl[j][1]), n=(rn, zl[j + 1][1]))))

T_, F_ = True, False
WX = [(WEST_X, SC_HALF, T_)] + [(x, SC_HALF, T_) for x in W_X] + [(-FR_C, FR_HALF, T_)]
mk_zone('NW', WX, [(ZS, BV_HALF, T_), (150, 7, T_), (300, 7, T_), (430, 7, T_), (560, 7, T_), (NORTH_Z, 7, T_)], 4.0, 0, 'cbd_n')
EX_ = [(FR_C, FR_HALF, T_)] + [(x, SC_HALF, T_) for x in E_X] + [(EAST_X, SC_HALF, T_)]
mk_zone('NE', EX_, [(ZS, BV_HALF, T_), (300, 7, T_), (430, 7, T_), (560, 7, T_), (NORTH_Z, 7, T_)], 4.0, 0, 'ne')
# SW: first column (x -150..-21.75) only reaches z=-270 (no frontage south of it)
mk_zone('SW1', [(-150.0, 7, T_), (-FR_C, FR_HALF, T_)], [(-270.0, 0, F_), (-200, 7, T_), (-100, 7, T_), (ZS, BV_HALF, T_)], 4.0, 0, 'cbd_s')
mk_zone('SW2', [(WEST_X, 7, T_), (-825, 7, T_), (-650, 7, T_), (-475, 7, T_), (-300, 7, T_), (-150, 7, T_)],
        [(-387, 7, T_), (-290, 7, T_), (-200, 7, T_), (-100, 7, T_), (ZS, BV_HALF, T_)], 4.0, 0, 'cbd_s')
# SE houses: first column only to z=-270
SE1x = [(FR_C, FR_HALF, T_), (86.0, LS_HALF, T_), (150.0, SC_HALF, F_), (225.0, LS_HALF, T_), (300.0, SC_HALF, T_)]
# x=150 SC does not exist south of Shennan: treat as no road (cell boundary only) -> merge cells instead
SE1x = [(FR_C, FR_HALF, T_), (86.0, LS_HALF, T_), (225.0, LS_HALF, T_), (300.0, SC_HALF, T_)]
mk_zone('SE1', SE1x, [(-270.0, 0, F_), (-200, 7, T_), (-100, LS_HALF, T_), (ZS, BV_HALF, T_)], 2.5, 2, 'house')
SE2x = [(300.0, 7, T_), (387.5, LS_HALF, T_), (475.0, 0, F_), (562.5, LS_HALF, T_), (650.0, 7, T_), (737.5, LS_HALF, T_),
        (825.0, 0, F_), (900.0, LS_HALF, T_), (975.0, LS_HALF, T_), (EAST_X, 7, T_)]
SE2x = [p for p in SE2x if p[2]]
mk_zone('SE2', SE2x, [(-387.0, 7, T_), (-293.5, LS_HALF, T_), (-200, 7, T_), (-100, LS_HALF, T_), (ZS, BV_HALF, T_)], 2.5, 2, 'house')
mk_zone('SWM', [(WEST_X, 7, T_), (-825, 7, T_), (-650, 7, T_), (-450, 7, T_)], [(-550, 7, T_), (-387, 7, T_)], 4.0, 1, 'resi')
mk_zone('SEM', [(450.0, 7, T_), (550.0, LS_HALF, T_), (650.0, 7, T_), (750.0, LS_HALF, T_), (850.0, 7, T_), (950.0, LS_HALF, T_), (EAST_X, 7, T_)],
        [(-550, 7, T_), (-468.5, LS_HALF, T_), (-387, 7, T_)], 2.5, 2, 'house')
mk_zone('SSE', [(450.0, 7, T_), (550.0, LS_HALF, T_), (650.0, 7, T_), (750.0, LS_HALF, T_), (850.0, 7, T_), (950.0, LS_HALF, T_), (EAST_X, 7, T_)],
        [(SOUTH_Z, 7, T_), (-900, LS_HALF, T_), (-800, 7, T_), (-725, LS_HALF, T_), (-650, 7, T_)], 2.5, 2, 'house')
# reserved race-circuit lot (batch 2): one grass block with a sidewalk ring
blocks.append(dict(x0=WEST_X + 7, z0=SOUTH_Z + 7, x1=-457.0, z1=-657.0, s=4.0, kind=1, zone='CIRCUIT', cat='reserve',
                   r=[8, 8, 8, 8], edges={}))

# outer edge sidewalks (outside the boundary ring) + perimeter wall
EDGE = 6.0
O_X0, O_X1 = WEST_X - SC_HALF - EDGE, EAST_X + SC_HALF + EDGE
O_Z0, O_Z1 = SOUTH_Z - SC_HALF - EDGE, NORTH_Z + SC_HALF + EDGE
for (x0, z0, x1, z1) in [(O_X0, NORTH_Z + SC_HALF, O_X1, O_Z1), (O_X0, O_Z0, O_X1, SOUTH_Z - SC_HALF),
                         (O_X0, SOUTH_Z - SC_HALF, WEST_X - SC_HALF, NORTH_Z + SC_HALF),
                         (EAST_X + SC_HALF, SOUTH_Z - SC_HALF, O_X1, NORTH_Z + SC_HALF)]:
    blocks.append(dict(x0=x0, z0=z0, x1=x1, z1=z1, s=0.0, kind=2, zone='EDGE', cat='edge', r=[0, 0, 0, 0], edges={}))

# Corridor platforms: separators, under-viaduct ground, Shennan median
def platform(x0, z0, x1, z1, kind, s=0.3, r=(1.0, 1.0, 1.0, 1.0), cat='median'):
    blocks.append(dict(x0=x0, z0=z0, x1=x1, z1=z1, s=s, kind=kind, zone='CORR', cat=cat, r=list(r), edges={}))

for sgn in (-1, 1):
    for (za, zb) in [(-220.0, -104.0), (104.0, 220.0), (270.0, NORTH_Z - SC_HALF - 8.0)]:
        x0, x1 = sorted((sgn * EX_HALF, sgn * (FR_C - FR_HALF)))
        platform(x0, za, x1, zb, 1, 0.3, (1.2, 1.2, 1.2, 1.2), 'separator')
    # under-viaduct ground (Shennan sidewalk line .. abutment)
    za, zb = (ZS + BV_HALF, 104.0) if sgn > 0 else (-104.0, ZS - BV_HALF)
    platform(-(FR_C - FR_HALF), za, FR_C - FR_HALF, zb, 1, 4.0, (0, 0, 0, 0), 'underpass')

# Shennan median between major crossings
cross_x = sorted(set(i['x'] for i in inters if i['ew']['id'] == 'shennan' and is_major(i['ns']) and i['ns']['kind'] != 'LS'))
for a, b in zip(cross_x[:-1], cross_x[1:]):
    ra = [r for r in roads if r['axis'] == 'z' and r['c'] == a and r['kind'] != 'LS'][0]['hw']
    rb = [r for r in roads if r['axis'] == 'z' and r['c'] == b and r['kind'] != 'LS'][0]['hw']
    platform(a + ra + 1.0, -BV_MED, b - rb - 1.0, BV_MED, 1, 0.35, (2.6, 2.6, 2.6, 2.6), 'median')
# median strip asphalt where there is no median platform (intersections)
med = sorted((b['x0'], b['x1']) for b in blocks if b['cat'] == 'median')
prev = WEST_X - SC_HALF
for (a, b_) in med + [(EAST_X + SC_HALF, EAST_X + SC_HALF)]:
    if a > prev:
        G_rect(prev, -BV_MED, a, BV_MED)
    prev = max(prev, b_)

for b in blocks:
    rr = b['r']
    L['B'].append('B %d %s %s %s %s %s %s %s %s %s %s' % (
        b['kind'], r2((b['x0'] + b['x1']) / 2), r2((b['z0'] + b['z1']) / 2), r2((b['x1'] - b['x0']) / 2), r2((b['z1'] - b['z0']) / 2),
        r2(CURB_H), r2(b['s']), r2(rr[0]), r2(rr[1]), r2(rr[2]), r2(rr[3])))
stats['platform_blocks'] = len(blocks)

def in_block(x, z, pad=0.0):
    for b in blocks:
        if b['x0'] - pad <= x <= b['x1'] + pad and b['z0'] - pad <= z <= b['z1'] + pad:
            return b
    return None

# ============================================================ DECKS (elevated ribbons)
decks = []   # dict(name, pts=[(x,z,y,wl,wr)], center=bool, lanes='ex'|'ramp', host_attach=[(s0,s1)])

def sample_polyline(pts, step):
    out = [pts[0]]
    for (a, b) in zip(pts[:-1], pts[1:]):
        d = math.hypot(b[0] - a[0], b[1] - a[1])
        n = max(1, int(math.ceil(d / step)))
        for k in range(1, n + 1):
            t = k / n
            out.append((lerp(a[0], b[0], t), lerp(a[1], b[1], t)))
    return out

# Flyover: N-S expressway over Shennan
fly = []
z = -215.0
while z <= 215.0 + 1e-6:
    fly.append((XC, z, hF(z), EX_HALF, EX_HALF))
    z += 5.0
decks.append(dict(name='flyover', pts=fly, center=True, lanes='ex', axis='z'))

# Binhe deck over the cloverleaf (aux lanes |x|<=LOOP_C)
bh = []
xs = []
x = -220.0
while x <= 220.0 + 1e-6:
    xs.append(x); x += 5.0
xs += [-LOOP_C - 0.05, LOOP_C + 0.05, -LOOP_C, LOOP_C]
xs = sorted(set(round(v, 3) for v in xs))
for x in xs:
    aux = abs(x) <= LOOP_C + 1e-6
    w = EX_AUX if aux else EX_HALF
    # driving east (+x): left = north (+z). left/right half widths
    bh.append((x, ZB, hB(x), w, w))
decks.append(dict(name='binhe', pts=bh, center=True, lanes='ex', axis='x'))

def fillet_path(waypts, R, step=3.0):
    """polyline with circular fillets of radius R at interior corners -> sampled points."""
    out = [waypts[0]]
    for i in range(1, len(waypts) - 1):
        p0, p1, p2 = waypts[i - 1], waypts[i], waypts[i + 1]
        d0 = norm(p1[0] - p0[0], p1[1] - p0[1]); d1 = norm(p2[0] - p1[0], p2[1] - p1[1])
        ang = math.acos(max(-1, min(1, d0[0] * d1[0] + d0[1] * d1[1])))
        tlen = R * math.tan(ang / 2)
        a = (p1[0] - d0[0] * tlen, p1[1] - d0[1] * tlen)
        b = (p1[0] + d1[0] * tlen, p1[1] + d1[1] * tlen)
        out += sample_polyline([out[-1], a], step)[1:]
        # arc a->b
        cross = d0[0] * d1[1] - d0[1] * d1[0]
        # normal toward centre: rotate d0 by +-90
        nrm = (-d0[1], d0[0]) if cross > 0 else (d0[1], -d0[0])
        c = (a[0] + nrm[0] * R, a[1] + nrm[1] * R)
        a0 = math.atan2(a[1] - c[1], a[0] - c[0]); a1 = math.atan2(b[1] - c[1], b[0] - c[0])
        da = a1 - a0
        while da > math.pi: da -= 2 * math.pi
        while da < -math.pi: da += 2 * math.pi
        n = max(2, int(abs(da) * R / step))
        for k in range(1, n + 1):
            t = a0 + da * k / n
            out.append((c[0] + R * math.cos(t), c[1] + R * math.sin(t)))
    out += sample_polyline([out[-1], waypts[-1]], step)[1:]
    return out

def loop_path_rel(step=2.5):
    """NE loop (rel coords): NB aux lane (x=LOOP_OFF) heading north -> clockwise 270 deg -> WB aux lane heading west."""
    cx = cz = LOOP_C
    pts = []
    n = int(1.5 * math.pi * LOOP_R / step)
    for k in range(n + 1):
        th = math.pi - 1.5 * math.pi * k / n     # west point (pi) clockwise to bottom (-pi/2)
        pts.append((cx + LOOP_R * math.cos(th), cz + LOOP_R * math.sin(th)))
    return pts

def outer_path_rel():
    """NE outer ramp (rel): WB heading west at z=LOOP_OFF -> diagonal -> NB heading north at x=LOOP_OFF. At grade."""
    k = OUTER_C - LOOP_OFF
    start = k + OUTER_FILLET * math.tan(math.pi / 8) + OUTER_PAR
    return fillet_path([(start, LOOP_OFF), (k, LOOP_OFF), (LOOP_OFF, k), (LOOP_OFF, start)], OUTER_FILLET, 3.0)

def hermite(y0, m0, y1, m1, t, L_):
    t2, t3 = t * t, t * t * t
    return (2 * t3 - 3 * t2 + 1) * y0 + (t3 - 2 * t2 + t) * m0 * L_ + (-2 * t3 + 3 * t2) * y1 + (t3 - t2) * m1 * L_

ATTACH_DEG = 35.0
loops = []
outer_ramps = []
for kq in range(4):
    rel = [rot(p, kq) for p in loop_path_rel()]
    pts = [(p[0] + XC, p[1] + ZB) for p in rel]
    # host of each end: even k: start on N-S (y=0), end on Binhe; odd k: reversed
    s = [0.0]
    for a, b in zip(pts[:-1], pts[1:]):
        s.append(s[-1] + math.hypot(b[0] - a[0], b[1] - a[1]))
    S = s[-1]
    att = LOOP_R * math.radians(ATTACH_DEG)
    ys = []
    if kq % 2 == 0:
        sa, sb = 0.0, S - att        # interpolate between; beyond sb follow Binhe
        ya, ma = 0.01, 0.0
        yb = hB(pts[[i for i in range(len(s)) if s[i] >= sb][0]][0])
        # host slope along path at sb (numeric)
        i0 = [i for i in range(len(s)) if s[i] >= sb][0]
        yb2 = hB(pts[min(i0 + 1, len(pts) - 1)][0]); mb = (yb2 - yb) / max(1e-6, s[min(i0 + 1, len(pts) - 1)] - s[i0])
        for i, p in enumerate(pts):
            if s[i] >= sb:
                ys.append(hB(p[0]))
            else:
                ys.append(hermite(ya, ma, yb, mb, (s[i] - sa) / (sb - sa), sb - sa))
    else:
        sa, sb = att, S
        i0 = [i for i in range(len(s)) if s[i] >= sa][0]
        ya = hB(pts[i0][0]); ya0 = hB(pts[max(i0 - 1, 0)][0]); ma = (ya - ya0) / max(1e-6, s[i0] - s[max(i0 - 1, 0)])
        yb, mb = 0.01, 0.0
        for i, p in enumerate(pts):
            if s[i] <= s[i0]:
                ys.append(hB(p[0]))
            else:
                ys.append(hermite(ya, ma, yb, mb, (s[i] - s[i0]) / (sb - s[i0]), sb - s[i0]))
    dpts = [(p[0], p[1], max(0.01, y), RAMP_WL, RAMP_WR) for p, y in zip(pts, ys)]
    # grade check
    gmax = max(abs(dpts[i + 1][2] - dpts[i][2]) / max(1e-6, s[i + 1] - s[i]) for i in range(len(dpts) - 1))
    stats.setdefault('loop_max_grade_pct', []).append(round(gmax * 100, 2))
    attach = (S - att, S) if kq % 2 == 0 else (0.0, att)
    decks.append(dict(name='loop%d' % kq, pts=dpts, center=False, lanes='ramp', attach=attach))
    loops.append(pts)
    orel = [rot(p, kq) for p in outer_path_rel()]
    outer_ramps.append([(p[0] + XC, p[1] + ZB) for p in orel])

# geometric assertions: outer ramps keep clear of loops
def min_dist(A, B):
    best = 1e9
    for a in A[::2]:
        for b in B[::2]:
            d = (a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2
            if d < best: best = d
    return math.sqrt(best)
for kq in range(4):
    d = min_dist(loops[kq], outer_ramps[kq])
    stats.setdefault('loop_to_outer_ramp_clear_m', []).append(round(d, 1))
    assert d > RAMP_WL + RAMP_WR + 2.0, d

# ---- deck post-processing: tangents, bottoms (solid / viaduct), abutment walls
def deck_frame(pts):
    fr = []
    n = len(pts)
    for i in range(n):
        a = pts[max(0, i - 1)]; b = pts[min(n - 1, i + 1)]
        t = norm(b[0] - a[0], b[1] - a[1])
        fr.append((t, (t[1], -t[0])))   # (tangent, right)
    return fr

def insert_abutments(pts):
    out = []
    for i, p in enumerate(pts):
        if i > 0:
            q = out[-1]
            solid_q = q[2] < SOLID_BELOW; solid_p = p[2] < SOLID_BELOW
            if solid_q != solid_p:
                # find the crossing and insert a pair 0.05 m apart
                t = (SOLID_BELOW - q[2]) / (p[2] - q[2])
                m = tuple(lerp(q[k], p[k], t) for k in range(5))
                d = math.hypot(p[0] - q[0], p[1] - q[1])
                e = 0.025 / max(d, 1e-6)
                m1 = tuple(lerp(q[k], p[k], max(0, t - e)) for k in range(5))
                m2 = tuple(lerp(q[k], p[k], min(1, t + e)) for k in range(5))
                out.append(m1); out.append(m2)
        out.append(p)
    return out

for d in decks:
    d['pts'] = insert_abutments(d['pts'])
    d['frame'] = deck_frame(d['pts'])
    d['bot'] = [0.0 if p[2] < SOLID_BELOW else p[2] - DECK_D for p in d['pts']]
    # the abutment pair: the point on the solid side gets bot 0, the viaduct side y-D
    s = [0.0]
    for a, b in zip(d['pts'][:-1], d['pts'][1:]):
        s.append(s[-1] + math.hypot(b[0] - a[0], b[1] - a[1]))
    d['s'] = s

# ---- quads of every deck for neighbour tests (xz polygon + mean y)
def deck_quads(d):
    q = []
    P, F = d['pts'], d['frame']
    for i in range(len(P) - 1):
        a, b = P[i], P[i + 1]
        ra, rb = F[i][1], F[i + 1][1]
        poly = [(a[0] - ra[0] * a[3], a[1] - ra[1] * a[3]), (a[0] + ra[0] * a[4], a[1] + ra[1] * a[4]),
                (b[0] + rb[0] * b[4], b[1] + rb[1] * b[4]), (b[0] - rb[0] * b[3], b[1] - rb[1] * b[3])]
        q.append((poly, (a[2] + b[2]) / 2))
    return q

def pip(pt, poly):
    x, z = pt; inside = False
    n = len(poly)
    for i in range(n):
        x1, z1 = poly[i]; x2, z2 = poly[(i + 1) % n]
        if (z1 > z) != (z2 > z):
            xi = x1 + (z - z1) * (x2 - x1) / (z2 - z1)
            if xi > x: inside = not inside
    return inside

GRID = 20.0
qgrid = {}
for di, d in enumerate(decks):
    d['quads'] = deck_quads(d)
    for qi, (poly, y) in enumerate(d['quads']):
        xs_ = [p[0] for p in poly]; zs_ = [p[1] for p in poly]
        for gx in range(int(math.floor(min(xs_) / GRID)), int(math.floor(max(xs_) / GRID)) + 1):
            for gz in range(int(math.floor(min(zs_) / GRID)), int(math.floor(max(zs_) / GRID)) + 1):
                qgrid.setdefault((gx, gz), []).append((di, qi))

def deck_at(x, z, exclude=None):
    """[(deck index, y)] of decks covering xz."""
    res = []
    for (di, qi) in qgrid.get((int(math.floor(x / GRID)), int(math.floor(z / GRID))), []):
        if di == exclude: continue
        poly, y = decks[di]['quads'][qi]
        if pip((x, z), poly):
            res.append((di, y))
    return res

# ---- parapet flags: edge higher than 0.25 m and no neighbouring deck at the same level outside it
for di, d in enumerate(decks):
    flags = []
    for i, p in enumerate(d['pts']):
        t, r = d['frame'][i]
        f = 0
        for side, w, bit in ((-1, p[3], 1), (1, p[4], 2)):
            ex, ez = p[0] + r[0] * side * (w + 0.6), p[1] + r[1] * side * (w + 0.6)
            if p[2] < 0.25:
                continue
            near = [y for (dj, y) in deck_at(ex, ez, exclude=di) if abs(y - p[2]) < 0.8]
            if not near:
                f |= bit
        if d['center']:
            f |= 4
        flags.append(f)
    # remove isolated flicker (single-point on/off)
    for bit in (1, 2):
        for i in range(1, len(flags) - 1):
            a, b, c = flags[i - 1] & bit, flags[i] & bit, flags[i + 1] & bit
            if a and c and not b: flags[i] |= bit
            if not a and not c and b: flags[i] &= ~bit
    d['flags'] = flags

# ---- write decks
deck_len = 0.0
for d in decks:
    L['D'].append('D %s %d %d' % (d['name'], len(d['pts']), 1 if d['center'] else 0))
    for i, p in enumerate(d['pts']):
        L['D'].append('p %s %s %s %s %s %s %d' % (r2(p[0]), r3(p[2]), r2(p[1]), r2(p[3]), r2(p[4]), r3(d['bot'][i]), d['flags'][i]))
    deck_len += d['s'][-1]
stats['deck_ribbons'] = len(decks)
stats['deck_length_m'] = round(deck_len)
stats['deck_viaduct_length_m'] = round(sum(
    d['s'][i + 1] - d['s'][i] for d in decks for i in range(len(d['pts']) - 1) if d['bot'][i] > 0 and d['bot'][i + 1] > 0))

# ---- piers: twin hammerheads for wide decks, single column for ramps
def on_carriageway(x, z, rad):
    for (x0, z0, x1, z1) in carriageway:
        if x0 - rad <= x <= x1 + rad and z0 - rad <= z <= z1 + rad:
            return True
    for R in outer_ramps:
        for q in R[::2]:
            if (q[0] - x) ** 2 + (q[1] - z) ** 2 < (RAMP_WR + rad + 0.5) ** 2:
                return True
    for (x0, z0, x1, z1) in aux_rects:
        if x0 - rad <= x <= x1 + rad and z0 - rad <= z <= z1 + rad:
            return True
    return False

aux_rects = []
for sgn in (-1, 1):
    aux_rects.append(tuple(sorted((XC + sgn * EX_HALF, XC + sgn * EX_AUX))[0:1]) + (ZB - LOOP_C,) +
                     tuple(sorted((XC + sgn * EX_HALF, XC + sgn * EX_AUX))[1:2]) + (ZB + LOOP_C,))

piers = []
for di, d in enumerate(decks):
    P, S_, B_ = d['pts'], d['s'], d['bot']
    total = S_[-1]
    via = [i for i in range(len(P)) if B_[i] > 0.3]
    if not via:
        continue
    s_lo, s_hi = S_[via[0]], S_[via[-1]]
    cands = []
    nspan = max(1, int(math.ceil((s_hi - s_lo) / 28.0)))
    for k in range(nspan + 1):
        cands.append(s_lo + (s_hi - s_lo) * k / nspan)
    for sc in cands:
        placed = False
        for ds in (0, 3, -3, 6, -6, 9, -9, 12, -12):
            sv = min(max(sc + ds, s_lo), s_hi)
            i = max(0, min(len(P) - 2, next((j for j in range(len(S_)) if S_[j] >= sv), len(S_) - 1)))
            p = P[i]; t, r = d['frame'][i]
            if B_[i] <= 0.3:
                continue
            wl, wr = p[3], p[4]
            width = wl + wr
            mid = (wr - wl) / 2
            offs = [mid - width / 4, mid + width / 4] if width > 20 else [mid]
            capw = (width / 2 - 2.0) if width > 20 else min(width - 1.5, 7.0)
            ok = True
            cols = []
            for o in offs:
                cx, cz = p[0] + r[0] * o, p[1] + r[1] * o
                if on_carriageway(cx, cz, 1.6):
                    ok = False; break
                # never through a lower deck
                for (dj, yj) in deck_at(cx, cz, exclude=di):
                    if yj < B_[i] - 0.5:
                        ok = False
                cols.append((cx, cz))
            if not ok:
                continue
            yaw = math.degrees(math.atan2(t[0], t[1]))
            for (cx, cz) in cols:
                piers.append((cx, cz, 0.0, B_[i], yaw, 2.2, 1.8, capw, 1.6))
            placed = True
            break
for p in piers:
    L['P'].append('P %s %s %s %s %s %s %s %s %s' % tuple(r2(v) if k not in (2, 3) else r3(v) for k, v in enumerate(p)))
stats['pier_columns'] = len(piers)

# ============================================================ AT-GRADE RAMPS / AUX (visual asphalt only)
def ribbon_quads(pts, wl, wr):
    fr = deck_frame([(p[0], p[1]) for p in pts])
    for i in range(len(pts) - 1):
        a, b = pts[i], pts[i + 1]; ra, rb = fr[i][1], fr[i + 1][1]
        G_quad([(a[0] - ra[0] * wl, a[1] - ra[1] * wl), (a[0] + ra[0] * wr, a[1] + ra[1] * wr),
                (b[0] + rb[0] * wr, b[1] + rb[1] * wr), (b[0] - rb[0] * wl, b[1] - rb[1] * wl)])
for R in outer_ramps:
    ribbon_quads(R, 1.875 + 0.6, 1.875 + 2.5)
for (x0, z0, x1, z1) in aux_rects:
    G_rect(x0, z0, x1, z1)
stats['interchanges'] = 2
stats['outer_ramps_at_grade'] = len(outer_ramps)
stats['loop_ramps'] = len(loops)

# ============================================================ MARKINGS
def M(color, w, a, b):
    L['M'].append('M %d %s %s %s %s %s %s %s' % (color, r2(w), r2(a[0]), r3(a[1]), r2(a[2]), r2(b[0]), r3(b[1]), r2(b[2])))

def subtract(iv, cuts):
    out = [iv]
    for (c0, c1) in cuts:
        nxt = []
        for (a, b) in out:
            if c1 <= a or c0 >= b:
                nxt.append((a, b))
            else:
                if c0 > a: nxt.append((a, c0))
                if c1 < b: nxt.append((c1, b))
        out = nxt
    return [(a, b) for (a, b) in out if b - a > 0.5]

def line_along(r, off, a0, a1, color, w, dash=None, solid_near=None):
    """straight line on an axis-aligned road at lateral offset off over [a0,a1]."""
    def P(a):
        return (a, 0.0, r['c'] + off) if r['axis'] == 'x' else (r['c'] + off, 0.0, a)
    if dash is None:
        M(color, w, P(a0), P(a1)); return
    on, off_ = dash
    a = a0
    period = on + off_
    while a < a1 - 0.3:
        b = min(a + on, a1)
        M(color, w, P(a), P(b))
        a += period

CROSS_GAP, CROSS_LEN = 1.0, 5.0
def road_marks(r):
    if r['kind'] == 'EX':
        return
    # clear intervals at intersections on this road
    cuts = []; crosswalks = []
    for it in inters:
        if it['ew'] is r: other = it['ns']; pos = it['x']
        elif it['ns'] is r: other = it['ew']; pos = it['z']
        else: continue
        minor = other['kind'] == 'LS' and r['kind'] != 'LS'
        lo, hi = pos - other['hw'], pos + other['hw']
        if minor:
            cuts.append((lo - 0.5, hi + 0.5))
        else:
            cuts.append((lo - CROSS_GAP - CROSS_LEN - 1.0, hi + CROSS_GAP + CROSS_LEN + 1.0))
            for side, edge in ((-1, lo), (1, hi)):
                arm_end = r['a0'] if side < 0 else r['a1']
                if (side < 0 and edge - arm_end < 10) or (side > 0 and arm_end - edge < 10):
                    continue
                cpos = edge + side * (CROSS_GAP + CROSS_LEN / 2)
                if r['axis'] == 'x' and abs(cpos - XC) < FR_C - FR_HALF:
                    continue   # no crosswalk into the expressway corridor
                crosswalks.append((cpos, side))
    a0, a1 = r['a0'], r['a1']
    segs = subtract((a0, a1), cuts)
    hw = r['hw']
    urb = (4.0, 6.0)
    for (s0, s1) in segs:
        if r['kind'] == 'BV':
            for sgn in (-1, 1):
                for k in (1, 2, 3):
                    o = sgn * (BV_MED + k * LANE_U)
                    # last 30 m before an intersection: solid
                    line_along(r, o, s0 + 30, s1 - 30, 0, 0.15, urb) if s1 - s0 > 70 else None
                    line_along(r, o, s0, min(s1, s0 + 30), 0, 0.15)
                    line_along(r, o, max(s0, s1 - 30), s1, 0, 0.15)
                line_along(r, sgn * (hw - 0.4), s0, s1, 0, 0.15)
                line_along(r, sgn * (BV_MED + 0.3), s0, s1, 1, 0.15)
        elif r['kind'] == 'SC':
            line_along(r, -0.15, s0, s1, 1, 0.15); line_along(r, 0.15, s0, s1, 1, 0.15)
            for sgn in (-1, 1):
                o = sgn * LANE_U
                if s1 - s0 > 70: line_along(r, o, s0 + 30, s1 - 30, 0, 0.15, urb)
                line_along(r, o, s0, min(s1, s0 + 30), 0, 0.15)
                line_along(r, o, max(s0, s1 - 30), s1, 0, 0.15)
                line_along(r, sgn * (hw - 0.3), s0, s1, 0, 0.15)
        elif r['kind'] == 'FR':
            line_along(r, 0.25, s0, s1, 0, 0.15, urb)
            line_along(r, -hw + 0.3, s0, s1, 0, 0.15); line_along(r, hw - 0.3, s0, s1, 0, 0.15)
        elif r['kind'] == 'LS':
            line_along(r, 0.0, s0, s1, 1, 0.15, (4.0, 4.0))
    # crosswalk zebra + stop lines
    for (cpos, side) in crosswalks:
        stripes = []
        o = -hw + 0.6
        while o < hw - 0.5:
            if not (r['kind'] == 'BV' and abs(o) < BV_MED + 0.2):
                stripes.append(o)
            o += 1.0
        for o in stripes:
            if r['axis'] == 'x':
                M(0, 0.45, (cpos - CROSS_LEN / 2, 0, r['c'] + o), (cpos + CROSS_LEN / 2, 0, r['c'] + o))
            else:
                M(0, 0.45, (r['c'] + o, 0, cpos - CROSS_LEN / 2), (r['c'] + o, 0, cpos + CROSS_LEN / 2))
        # stop line: traffic approaching from 'side' direction drives toward -side, on its right half
        sl = cpos + side * (CROSS_LEN / 2 + 0.6)
        # vehicle heading dir = -side along axis; right-hand traffic
        if r['oneway']:
            if r['oneway'] != -side: continue
            o0, o1 = -hw + 0.2, hw - 0.2
        else:
            head = -side
            # along x heading +x -> right side is -z (south), lane offsets negative
            if r['axis'] == 'x':
                o0, o1 = (-hw + 0.2, -0.3) if head > 0 else (0.3, hw - 0.2)
            else:
                o0, o1 = (0.3, hw - 0.2) if head > 0 else (-hw + 0.2, -0.3)
            if r['kind'] == 'BV':
                o0, o1 = (o0, -BV_MED - 0.2) if o1 < 0 else (BV_MED + 0.2, o1)
        if r['axis'] == 'x':
            M(0, 0.4, (sl, 0, r['c'] + o0), (sl, 0, r['c'] + o1))
        else:
            M(0, 0.4, (r['c'] + o0, 0, sl), (r['c'] + o1, 0, sl))

for r in roads:
    road_marks(r)

# expressway at-grade markings (with aux / ramp-attach zones)
def ex_marks_grade(r):
    ax = r['axis']
    def P(a, off):
        return (a, 0.0, r['c'] + off) if ax == 'x' else (r['c'] + off, 0.0, a)
    a0, a1 = r['a0'] + 8, r['a1'] - 8
    centre = ZB if ax == 'z' else XC   # crossing coordinate along this road (cloverleaf centre)
    k = OUTER_C - LOOP_OFF
    att0, att1 = k + OUTER_FILLET * math.tan(math.pi / 8), k + OUTER_FILLET * math.tan(math.pi / 8) + OUTER_PAR
    for sgn in (-1, 1):
        M(1, 0.15, P(a0, sgn * 1.25), P(a1, sgn * 1.25))
        for o in (5.0, 8.75):
            a = a0
            while a < a1 - 6:
                M(0, 0.15, P(a, sgn * o), P(min(a + 6, a1), sgn * o)); a += 15
        # outer edge 12.5: dashed where aux lane or ramp attach, else solid
        zones = []
        if r['id'] in ('ex_s', 'bh_w', 'bh_e'):
            zones = [(centre - LOOP_C, centre + LOOP_C)]
            zones += [(centre + att0 - 2, centre + att1 + 2), (centre - att1 - 2, centre - att0 + 2)]
        segs = subtract((a0, a1), zones)
        for (s0, s1) in segs:
            M(0, 0.2, P(s0, sgn * 12.5), P(s1, sgn * 12.5))
        for (z0, z1) in zones:
            z0, z1 = max(z0, a0), min(z1, a1)
            if z1 <= z0: continue
            a = z0
            while a < z1 - 3:
                M(0, 0.3, P(a, sgn * 12.5), P(min(a + 3, z1), sgn * 12.5)); a += 6
            if abs((z0 + z1) / 2 - centre) < 1:   # aux lane outer edge
                M(0, 0.2, P(z0, sgn * 16.25), P(z1, sgn * 16.25))
for r in roads:
    if r['kind'] == 'EX':
        ex_marks_grade(r)

# deck markings
for d in decks:
    P_, F_ = d['pts'], d['frame']
    def off_line(off_fn, color, w, dash=None, skip=None):
        acc = 0.0; on = True
        for i in range(len(P_) - 1):
            if skip and skip(i): continue
            a, b = P_[i], P_[i + 1]
            oa, ob = off_fn(i), off_fn(i + 1)
            if oa is None or ob is None: continue
            ra, rb = F_[i][1], F_[i + 1][1]
            A = (a[0] + ra[0] * oa, a[2], a[1] + ra[1] * oa); B = (b[0] + rb[0] * ob, b[2], b[1] + rb[1] * ob)
            seg = math.hypot(B[0] - A[0], B[2] - A[2])
            if dash is None:
                M(color, w, A, B); continue
            # dashed: split by period
            on_l, off_l = dash
            t = 0.0
            while t < seg - 1e-6:
                ph = acc % (on_l + off_l)
                if ph < on_l:
                    run = min(on_l - ph, seg - t)
                    t0, t1 = t / seg, (t + run) / seg
                    M(color, w, tuple(lerp(A[k], B[k], t0) for k in range(3)), tuple(lerp(A[k], B[k], t1) for k in range(3)))
                else:
                    run = min(on_l + off_l - ph, seg - t)
                t += run; acc += run
    if d['lanes'] == 'ex':
        for sgn in (-1, 1):
            off_line(lambda i, s=sgn: s * 1.25, 1, 0.15)
            for o in (5.0, 8.75):
                off_line(lambda i, s=sgn, o=o: s * o, 0, 0.15, (6.0, 9.0))
            aux = lambda i: P_[i][3] > EX_HALF + 0.1 or P_[i + 1][3] > EX_HALF + 0.1
            off_line(lambda i, s=sgn: s * 12.5, 0, 0.2, None, skip=aux)
            off_line(lambda i, s=sgn: s * 12.5, 0, 0.3, (3.0, 3.0), skip=lambda i: not aux(i))
            off_line(lambda i, s=sgn: s * 16.25 if P_[i][3] > EX_HALF + 0.1 else None, 0, 0.2)
    else:
        a0, a1 = d['attach']
        sk = lambda i: a0 - 0.1 <= d['s'][i] <= a1 + 0.1
        off_line(lambda i: -1.875, 0, 0.15, None, skip=sk)
        off_line(lambda i: 1.875, 0, 0.15, None, skip=sk)
# outer-ramp lines (at grade)
for R in outer_ramps:
    fr = deck_frame(R)
    for o in (-1.875, 1.875):
        for i in range(8, len(R) - 9):
            a, b = R[i], R[i + 1]
            M(0, 0.15, (a[0] + fr[i][1][0] * o, 0.0, a[1] + fr[i][1][1] * o), (b[0] + fr[i + 1][1][0] * o, 0.0, b[1] + fr[i + 1][1][1] * o))
stats['marking_segments'] = len(L['M'])

# ============================================================ BARRIERS (ground level)
def Wseg(t, a, b):
    L['W'].append('W %d %s %s %s %s %s %s' % (t, r2(a[0]), r3(a[1]), r2(a[2]), r2(b[0]), r3(b[1]), r2(b[2])))
# mainline median jersey
Wseg(0, (XC, 0.0, SOUTH_Z + SC_HALF + 40), (XC, 0.0, -215.0 + 2))
Wseg(0, (XC, 0.0, 215.0 - 2), (XC, 0.0, NORTH_Z - SC_HALF - 40))
Wseg(0, (WEST_X + SC_HALF + 40, 0.0, ZB), (-215.0 + 2, 0.0, ZB))
Wseg(0, (215.0 - 2, 0.0, ZB), (EAST_X - SC_HALF - 40, 0.0, ZB))
# separator jerseys
for b in blocks:
    if b['cat'] == 'separator':
        cx = (b['x0'] + b['x1']) / 2
        Wseg(0, (cx, CURB_H, b['z0'] + 1.5), (cx, CURB_H, b['z1'] - 1.5))
    if b['cat'] == 'median':
        cz = (b['z0'] + b['z1']) / 2
        Wseg(3, (b['x0'] + 3.0, CURB_H, cz), (b['x1'] - 3.0, CURB_H, cz))   # Shenzhen median ped-fence 1.1 m
# expressway outer W-beam guardrails where nothing attaches
k_ = OUTER_C - LOOP_OFF
att1 = k_ + OUTER_FILLET * math.tan(math.pi / 8) + OUTER_PAR
for sgn in (-1, 1):
    x = XC + sgn * (EX_HALF - 0.3)
    for (z0, z1) in [(SOUTH_Z + SC_HALF + 25, ZB - att1 - 8), (ZB - 175, ZB - LOOP_C - 15), (ZB + LOOP_C + 15, ZB + 175), (ZB + att1 + 8, FR_Z0 - 2)]:
        Wseg(1, (x, 0.0, z0), (x, 0.0, z1))
    z = ZB + sgn * (EX_HALF - 0.3)
    for (x0, x1) in [(WEST_X + SC_HALF + 25, -att1 - 8), (att1 + 8, EAST_X - SC_HALF - 25)]:
        Wseg(1, (x0, 0.0, z), (x1, 0.0, z))
# perimeter sound wall (outer edge)
for (a, b) in [((O_X0, O_Z0), (O_X1, O_Z0)), ((O_X1, O_Z0), (O_X1, O_Z1)), ((O_X1, O_Z1), (O_X0, O_Z1)), ((O_X0, O_Z1), (O_X0, O_Z0))]:
    Wseg(2, (a[0], CURB_H, a[1]), (b[0], CURB_H, b[1]))
# circuit lot fence
cb = [b for b in blocks if b['zone'] == 'CIRCUIT'][0]
fx0, fz0, fx1, fz1 = cb['x0'] + 5, cb['z0'] + 5, cb['x1'] - 5, cb['z1'] - 5
for (a, b) in [((fx0, fz0), (fx1, fz0)), ((fx1, fz0), (fx1, fz1)), ((fx1, fz1), (fx0, fz1)), ((fx0, fz1), (fx0, fz0))]:
    Wseg(4, (a[0], CURB_H, a[1]), (b[0], CURB_H, b[1]))
stats['ground_barrier_segments'] = len(L['W'])

# ============================================================ SPAWN (must match ShenzhenBuilder.cs constants)
SPAWN_CAR = (-540.0, 0.0, -8.25)       # Shennan eastbound lane 2, heading east
SPAWN_WALK = (-555.0, CURB_H, -19.5)   # south sidewalk
SPAWN_PARK = (-526.0, 0.0, -11.75)     # lane 3, ahead
def near_spawn(x, z, r=9.0):
    for (sx, _, sz) in (SPAWN_CAR, SPAWN_WALK, SPAWN_PARK):
        if abs(x - sx) < r + 25 and abs(z - sz) < r:
            return True
    return False
# assert spawn is on Shennan EB carriageway, away from intersections
assert -BV_HALF < SPAWN_CAR[2] < -BV_MED
for it in inters:
    if it['ew']['id'] == 'shennan':
        assert abs(it['x'] - SPAWN_CAR[0]) > 45 or it['ns']['kind'] == 'LS', it['x']

# ============================================================ BUILDING SLOTS
slots = []
def slot(typ, cx, cz, w, d, h, yaw=0.0, base=CURB_H):
    slots.append(dict(type=typ, cx=cx, cz=cz, w=w, d=d, h=h, yaw=yaw, base=base))

def floors_h(typ, n):
    if typ == 'highrise': return round(5.5 + (n - 1) * 4.2 + 3.0, 1)
    if typ == 'office': return round(5.0 + (n - 1) * 3.9 + 2.5, 1)
    if typ == 'residential': return round(4.5 + (n - 1) * 2.95 + 3.0, 1)
    if typ == 'shop': return round(5.5 + (n - 1) * 4.5 + 1.0, 1)
    if typ == 'house': return round(n * 3.0 + 0.8, 1)

landmark_done = False
for b in blocks:
    if b['cat'] in ('edge', 'median', 'separator', 'underpass', 'reserve'):
        continue
    s = b['s']
    px0, pz0, px1, pz1 = b['x0'] + s + 2.0, b['z0'] + s + 2.0, b['x1'] - s - 2.0, b['z1'] - s - 2.0
    W_, D_ = px1 - px0, pz1 - pz0
    cx, cz = (px0 + px1) / 2, (pz0 + pz1) / 2
    if W_ < 8 or D_ < 8:
        continue
    cat = b['cat']
    if cat in ('cbd_s', 'cbd_n') and not (cat == 'cbd_n' and b['z0'] > 300):
        near_core = abs(b['x0'] + b['x1']) / 2 < 700
        # podium mall (shop) 3 floors
        slot('shop', cx, cz, W_ - 8, D_ - 8, floors_h('shop', 3))
        ntw = 2 if W_ > 115 else 1
        for k in range(ntw):
            tx = cx if ntw == 1 else (px0 + W_ * (0.28 if k == 0 else 0.72))
            tz = cz + rng.uniform(-0.1, 0.1) * D_
            fw = min(54.0, W_ / ntw - 14, D_ - 14)
            if fw < 26: continue
            if not landmark_done and cat == 'cbd_s' and -300 < cx < -150 and cz > -100:
                slot('highrise', tx, tz, 56.0, 56.0, 599.0)      # landmark (Ping An Finance Centre class)
                landmark_done = True
                continue
            n = rng.randint(30, 72) if near_core else rng.randint(24, 48)
            typ = 'highrise' if n >= 28 else 'office'
            h = floors_h('highrise', n)
            h = min(h, 400.0)
            slot(typ, tx, tz, fw, fw * rng.uniform(0.85, 1.0), h)
    elif cat == 'ne' and b['z0'] < 300:
        # boulevard frontage: 2-floor retail podium strip, then two rows of office towers
        slot('shop', cx, pz0 + 16.0, W_ - 10, 26.0, floors_h('shop', 2))
        nx = max(1, int(W_ // 62))
        for fz in (0.45, 0.80):
            for k in range(nx):
                tx = px0 + W_ * (k + 0.5) / nx
                n = rng.randint(16, 42)
                fw = min(40.0, W_ / nx - 18)
                slot('office', tx, pz0 + D_ * fz, fw, min(34.0, D_ * 0.22), floors_h('office', n))
    elif cat in ('ne', 'cbd_n', 'resi'):
        # residential compound: street-shop strip along the south edge + rows of towers
        slot('shop', cx, pz0 + 6.0, W_ - 10, 12.0, floors_h('shop', 2))
        row_z = pz0 + 32.0
        while row_z + 12 < pz1 - 6:
            nx = max(1, int((W_ - 10) // 42))
            for k in range(nx):
                tx = px0 + 5 + (W_ - 10) * (k + 0.5) / nx
                n = rng.randint(26, 34)
                slot('residential', tx, row_z + 9, 32.0, 18.0, floors_h('residential', n))
            row_z += 58.0
    elif cat == 'house':
        # urban-village style: rows of houses (frontage along the long axis) separated by 4 m alleys
        horiz = W_ >= D_
        Lw, Dd = (W_, D_) if horiz else (D_, W_)
        nrow = max(1, int((Dd + 4.0) // 16.0))
        depth = (Dd - 4.0 * (nrow - 1)) / nrow
        if depth < 7:
            continue
        for rw in range(nrow):
            a = 0.0
            row_c = (pz0 if horiz else px0) + rw * (depth + 4.0) + depth / 2
            while a < Lw - 8:
                fw = rng.uniform(9.0, 13.0)
                if a + fw > Lw: break
                gap = rng.uniform(1.2, 3.0)
                ca = (px0 if horiz else pz0) + a + fw / 2
                n = rng.choice([2, 2, 3, 3, 3, 4])
                dd = depth - rng.uniform(0, 1.5)
                if horiz:
                    slot('house', ca, row_c, fw, dd, floors_h('house', n))
                else:
                    slot('house', row_c, ca, dd, fw, floors_h('house', n))
                a += fw + gap

# keep everything off the spawn and verify inside plots
slots = [s for s in slots if not near_spawn(s['cx'], s['cz'], 3)]
for i, s in enumerate(slots):
    s['id'] = i
    L['S'].append('S %d %s %s %s %s %s %s %s %s' % (i, s['type'], r2(s['cx']), r2(s['cz']), r2(s['w']), r2(s['d']), r2(s['yaw']), r2(s['h']), r3(s['base'])))
cnt = {}
for s in slots:
    cnt[s['type']] = cnt.get(s['type'], 0) + 1
stats['building_slots'] = cnt
stats['tallest_m'] = max(s['h'] for s in slots)

# ============================================================ STREET FURNITURE (trees, lamps, signals, gantries)
def free_of_slots(x, z, r):
    for s in slots:
        if abs(x - s['cx']) < s['w'] / 2 + r and abs(z - s['cz']) < s['d'] / 2 + r:
            return False
    return True

trees, lamps = [], []
for b in blocks:
    if b['cat'] in ('edge', 'separator', 'underpass', 'median', 'reserve'):
        continue
    if b['s'] < 2.4:
        continue
    for side, (isroad, hw) in b['edges'].items():
        if not isroad: continue
        if side in ('n', 's'):
            zline = b['z1'] - 1.2 if side == 'n' else b['z0'] + 1.2
            a0, a1 = b['x0'] + 10, b['x1'] - 10
            step = 9.0 if b['s'] >= 4 else 14.0
            a = a0
            k = 0
            while a <= a1:
                if not near_spawn(a, zline, 4):
                    if k % 4 == 2 and hw >= SC_HALF:
                        lamps.append((a, CURB_H, zline, 0.0 if side == 'n' else 180.0, 10.0, 1))
                    elif b['s'] >= 2.4:
                        trees.append((a, CURB_H, zline + (-0.2 if side == 'n' else 0.2), rng.uniform(6.5, 9.5), rng.uniform(2.4, 3.4)))
                a += step; k += 1
        else:
            xline = b['x1'] - 1.2 if side == 'e' else b['x0'] + 1.2
            a0, a1 = b['z0'] + 10, b['z1'] - 10
            step = 9.0 if b['s'] >= 4 else 14.0
            a = a0; k = 0
            while a <= a1:
                if k % 4 == 2 and hw >= SC_HALF:
                    lamps.append((xline, CURB_H, a, 90.0 if side == 'e' else 270.0, 10.0, 1))
                else:
                    trees.append((xline, CURB_H, a, rng.uniform(6.5, 9.5), rng.uniform(2.4, 3.4)))
                a += step; k += 1
# boulevard median lamps (double arm) and expressway centre lamps
for b in blocks:
    if b['cat'] == 'median':
        a = b['x0'] + 12
        while a < b['x1'] - 12:
            if abs(a - XC) > EX_HALF + 6:      # not under the flyover
                lamps.append((a, CURB_H, 0.0, 0.0, 12.0, 2))
            a += 40.0
for z in [zz for zz in range(int(SOUTH_Z + 60), int(NORTH_Z - 60), 45)]:
    if -215 < z < 215: continue
    if abs(z - ZB) < EX_AUX + 6: continue      # never under the Binhe deck
    lamps.append((XC, 0.81, float(z), 90.0, 12.0, 2))
for x in [xx for xx in range(int(WEST_X + 60), int(EAST_X - 60), 45)]:
    if -215 < x < 215: continue
    lamps.append((float(x), 0.81, ZB, 0.0, 12.0, 2))
for d in decks:
    if d['lanes'] != 'ex': continue
    acc = 0.0
    for i in range(len(d['pts']) - 1):
        if d['s'][i] >= acc:
            p = d['pts'][i]
            if p[2] > 0.5:
                t = d['frame'][i][0]
                lamps.append((p[0], p[2] + 0.81, p[1], math.degrees(math.atan2(-t[1], t[0])) if False else (90.0 if d['axis'] == 'z' else 0.0), 12.0, 2))
            acc += 45.0
# trees in the interchange quadrants / under-viaduct planters (sparse)
for kq in range(4):
    for k in range(22):
        ang = rng.uniform(0, 2 * math.pi); rr = rng.uniform(0, LOOP_R - 12)
        cx, cz = rot((LOOP_C + rr * math.cos(ang), LOOP_C + rr * math.sin(ang)), kq)
        trees.append((cx + XC, 0.0, cz + ZB, rng.uniform(7, 11), rng.uniform(2.8, 4.0)))
for (x, y, z, h, r) in list(trees):
    pass
trees = [t for t in trees if free_of_slots(t[0], t[2], 1.0)]
# nothing tall may stand under a deck
for (x, y, z, yaw, h, arms) in lamps:
    assert not [1 for (di, yd) in deck_at(x, z) if yd > y + 0.5], ('lamp under deck', x, z)
for t in trees:
    assert not [1 for (di, yd) in deck_at(t[0], t[2]) if yd > t[1] + 0.5], ('tree under deck', t)
for t in trees:
    L['T'].append('T %s %s %s %s %s' % (r2(t[0]), r3(t[1]), r2(t[2]), r2(t[3]), r2(t[4])))
for l in lamps:
    L['LP'].append('L %s %s %s %s %s %d' % (r2(l[0]), r3(l[1]), r2(l[2]), r2(l[3]), r2(l[4]), l[5]))
stats['trees'] = len(trees); stats['lamps'] = len(lamps)

# traffic signals: at major intersections, one pole on the far-right corner of each approach
sig = 0
for it in inters:
    a, b = it['ew'], it['ns']
    if not (is_major(a) and is_major(b)) or a['kind'] == 'LS' or b['kind'] == 'LS':
        continue
    if a['kind'] == 'EX' or b['kind'] == 'EX':
        continue
    x0, z0, x1, z1 = it['box']
    for (cx, cz, yaw) in [(x1 + 1.0, z0 - 1.0, 270.0), (x0 - 1.0, z1 + 1.0, 90.0), (x1 + 1.0, z1 + 1.0, 180.0), (x0 - 1.0, z0 - 1.0, 0.0)]:
        if in_block(cx, cz) is None: continue
        if abs(cx - XC) < FR_C - FR_HALF: continue
        L['K'].append('K %s %s %s %s %s' % (r2(cx), r3(CURB_H), r2(cz), r2(yaw), r2(min(7.0, max(a['hw'], b['hw']) * 0.6))))
        sig += 1
stats['traffic_signal_poles'] = sig

# overhead sign gantries on the expressways (posts on verges/separators)
for (x, z, yaw) in [(XC, ZB + 150, 0.0), (XC, ZB - 160, 0.0), (XC, 600.0, 0.0), (XC, -900.0, 0.0), (450.0, ZB, 90.0), (-450.0, ZB, 90.0)]:
    L['N'].append('N %s %s %s %s %s' % (r2(x), r3(0.0), r2(z), r2(yaw), r2(2 * EX_HALF + 3.0)))
stats['sign_gantries'] = len(L['N'])

# distant skyline (visual only) beyond the wall
for k in range(70):
    ang = rng.uniform(0, 2 * math.pi); dist = rng.uniform(1500, 2600)
    h = rng.choice([60, 90, 120, 150, 200, 260])
    L['X'].append('X %s %s %s %s %s' % (r2(math.cos(ang) * dist), r2(math.sin(ang) * dist), r2(rng.uniform(30, 60)), r2(rng.uniform(30, 60)), r2(h)))

# ============================================================ roads km
km = 0.0
for r in roads:
    km += (r['a1'] - r['a0']) / 1000.0
km += sum(math.hypot(b[0] - a[0], b[1] - a[1]) for R in outer_ramps for a, b in zip(R[:-1], R[1:])) / 1000.0
km += deck_len / 1000.0
stats['road_centreline_km'] = round(km, 2)
stats['map_extent_m'] = [round(O_X1 - O_X0), round(O_Z1 - O_Z0)]
stats['spawn'] = dict(car=SPAWN_CAR, walker=SPAWN_WALK, parked=SPAWN_PARK)

# ============================================================ write
os.makedirs(os.path.dirname(OUT), exist_ok=True)
with open(OUT, 'w') as f:
    f.write('# Shenzhen map layout v1 (generated by Tools/shenzhen/gen_layout.py -- do not edit by hand)\n')
    f.write('# units: metres, x east, y up, z north. Records: G asphalt quad | B platform | D/p deck | P pier | M marking |\n')
    f.write('# W barrier(0 jersey,1 W-beam,2 wall,3 ped-fence,4 fence) | S building slot | T tree | L lamp | K signal | N gantry | X skyline\n')
    f.write('E %s %s %s %s\n' % (r2(O_X0), r2(O_Z0), r2(O_X1), r2(O_Z1)))
    for k in ['G', 'B', 'D', 'P', 'M', 'W', 'S', 'T', 'LP', 'K', 'N', 'X']:
        for line in L[k]:
            f.write(line + '\n')
stats['layout_bytes'] = os.path.getsize(OUT)

# ------------------------------------------------------------ export for previews
PREV = dict(roads=roads, blocks=blocks, decks=[dict(name=d['name'], pts=d['pts'], frame=d['frame'], bot=d['bot'], flags=d['flags']) for d in decks],
            outer=outer_ramps, aux=aux_rects, slots=slots, trees=trees, lamps=lamps, piers=piers, bounds=(O_X0, O_Z0, O_X1, O_Z1),
            spawn=stats['spawn'], G=L['G'], M=L['M'], W=L['W'])
if __name__ == '__main__':
    print(json.dumps(stats, indent=1, default=str))
