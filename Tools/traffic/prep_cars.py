#!/usr/bin/env python3
"""Convert free Sketchfab car models (glb) into the game's own car format.

No Blender / no glTF package in Unity: every car becomes
  Assets/Resources/Traffic/Cars/<id>.bytes   mesh parts (Body + Wheel_FL/FR/RL/RR pivots)
  Assets/Resources/Traffic/Mats/<id>_<n>.mat  Standard-shader materials (real assets, so their
                                              shader variants are compiled into the build)
  Assets/TrafficTex/<id>_<n>_{a,n,m}.{jpg,png} textures (+ .meta: normal maps linear/normal type)
and one line in Assets/Resources/Traffic/catalog.txt is printed for it.

Orientation: Unity left-handed, +Y up, nose +Z, x right, ground at y=0, centred on
the wheelbase. Real length from cars.json. Wheels are found by node/material name and
split into the four corners by face position, each re-centred on its own pivot so the
game can spin and steer them (same Wheel_FL/FR/RL/RR names the player cars use).

usage: prep_cars.py cars.json raw_dir repo_root [only_id...]
"""
import os, sys, json, re, struct, hashlib, subprocess, tempfile, io
import numpy as np, trimesh
from PIL import Image

WHEEL_RE = re.compile(r'(wheel|tire|tyre|rim\b|rims|_rim|rim_|disc|disk|brake|caliper|hub|lug|bolt|nut|spoke|rotor)', re.I)
NOT_WHEEL_RE = re.compile(r'(steer|spare|interior|dash|light|lamp|lens)', re.I)
PAINT_RE = re.compile(r'(paint|carpaint|car_paint|body(?!.*(black|trim|plastic|chrome))|bodywork|coat(?!.*black))', re.I)
GLASS_RE = re.compile(r'(glass|window|windshield|windscreen)', re.I)
LIGHT_RE = re.compile(r'(light|lamp|(^|[_ .])led([_ .]|$)|glow|bulb|emiss)', re.I)

STD_SHADER = '{fileID: 46, guid: 0000000000000000f000000000000000, type: 0}'


def guid_for(name):
    return hashlib.md5(('traffic:' + name).encode()).hexdigest()


def tri_count(path):
    s = trimesh.load(path, force='scene')
    return sum(len(g.faces) for g in s.geometry.values() if hasattr(g, 'faces'))


def simplify(src, dst, target):
    n = tri_count(src)
    r = min(1.0, target / max(1, n))
    args = ['npx', '-y', 'gltfpack', '-i', src, '-o', dst, '-noq', '-kn', '-km']
    if r < 0.999:
        args += ['-si', '%.4f' % r]
    subprocess.run(args, check=True, capture_output=True)
    return n, tri_count(dst)


def instances(path):
    s = trimesh.load(path, force='scene', process=False)
    par = {}
    for e in s.graph.to_edgelist():
        par[e[1]] = e[0]
    out = []
    for n in s.graph.nodes_geometry:
        T, gname = s.graph[n]
        g = s.geometry[gname]
        if not isinstance(g, trimesh.Trimesh) or len(g.faces) == 0:
            continue
        names = [n]
        p = par.get(n)
        for _ in range(3):
            if p is None:
                break
            names.append(str(p)); p = par.get(p)
        v = trimesh.transformations.transform_points(g.vertices, T)
        R = T[:3, :3]
        nrm = g.vertex_normals @ R.T
        nrm /= np.maximum(1e-9, np.linalg.norm(nrm, axis=1))[:, None]
        uv = None
        if hasattr(g.visual, 'uv') and g.visual.uv is not None and len(g.visual.uv) == len(g.vertices):
            uv = np.asarray(g.visual.uv, float)
        mat = getattr(g.visual, 'material', None)
        out.append(dict(name=' '.join(names), v=v, n=nrm, uv=uv, f=np.asarray(g.faces), mat=mat))
    return out


def canonicalise(inst, front, length):
    # glTF is +Y up already; rotate so the nose is +Z (glTF frame), then
    # mirror x for Unity's left-handed frame.
    rot = {'+z': 0, '-z': 180, '+x': -90, '-x': 90}[front]
    a = np.radians(rot)
    Ry = np.array([[np.cos(a), 0, np.sin(a)], [0, 1, 0], [-np.sin(a), 0, np.cos(a)]])
    allv = np.concatenate([i['v'] @ Ry.T for i in inst])
    lo, hi = allv.min(0), allv.max(0)
    s = length / (hi[2] - lo[2])
    c = (lo + hi) / 2
    for i in inst:
        v = (i['v'] @ Ry.T - [c[0], lo[1], c[2]]) * s
        n = i['n'] @ Ry.T
        v[:, 0] *= -1; n[:, 0] *= -1           # right-handed -> left-handed
        i['v'], i['n'] = v, n
        i['f'] = i['f'][:, ::-1].copy()        # keep winding outward after the mirror
        if i['uv'] is not None:
            i['uv'] = np.column_stack([i['uv'][:, 0], i['uv'][:, 1]])  # trimesh already flips V to bottom-left
    return s


def mat_name(m):
    return (getattr(m, 'name', None) or '').strip()


def find_wheels(inst, extra_re=None):
    allv = np.concatenate([i['v'] for i in inst])
    W = allv[:, 0].max() - allv[:, 0].min()
    cand = []
    for k, i in enumerate(inst):
        label = i['name'] + ' ' + mat_name(i['mat'])
        if extra_re and re.search(extra_re, label, re.I):
            cand.append(k); continue
        if WHEEL_RE.search(label) and not NOT_WHEEL_RE.search(label):
            cand.append(k)
    tyre = [k for k in cand if re.search(r'(tire|tyre|rubber|neumatico)', inst[k]['name'] + ' ' + mat_name(inst[k]['mat']), re.I)]
    src = tyre if tyre else cand
    wheels = {}
    for q, (sx, sz) in {'FL': (-1, 1), 'FR': (1, 1), 'RL': (-1, -1), 'RR': (1, -1)}.items():
        C = []
        for k in src:
            i = inst[k]
            cen = i['v'][i['f']].mean(1)
            m = (cen[:, 1] < 0.85) & (np.sign(cen[:, 0]) == sx) & (np.sign(cen[:, 2]) == sz) & (np.abs(cen[:, 0]) > W * 0.18)
            if m.any():
                C.append(cen[m])
        if not C:
            return None, cand
        C = np.concatenate(C)
        # robust cluster: the wheel is the dense low outboard disc; trim outliers around the median
        cz = np.median(C[:, 2]); xo = np.abs(C[:, 0]).max()
        for _ in range(3):
            keep = (np.abs(C[:, 2] - cz) < 0.55) & (np.abs(C[:, 0]) > xo - 0.5)
            if keep.sum() < 10:
                return None, cand
            K = C[keep]; cz = (K[:, 2].min() + K[:, 2].max()) / 2
        lo, hi = K.min(0), K.max(0)
        r = max((hi[1] - lo[1]) / 2, (hi[2] - lo[2]) / 2)
        if not (0.22 < r < 0.62):
            return None, cand
        cy = lo[1] + (hi[1] - lo[1]) / 2 if hi[1] - lo[1] > 1.4 * r else r
        wheels[q] = dict(c=np.array([(lo[0] + hi[0]) / 2, max(cy, r * 0.9), cz]), r=r, w=max(0.18, hi[0] - lo[0]))
    return wheels, cand


def geo_wheels(inst):
    """Wheels found by shape: tyres/rims are separate pieces of mesh that are round in the
    side view, 0.5-1.0 m across, touching the ground and outboard. Works on merged meshes."""
    allv = np.concatenate([i['v'] for i in inst])
    W = allv[:, 0].max() - allv[:, 0].min()
    comps = []   # (inst k, face idx array, lo, hi)
    for k, i in enumerate(inst):
        f = i['f']
        cen = i['v'][f].mean(1)
        low = np.where((cen[:, 1] < 1.1) & (np.abs(cen[:, 0]) > W * 0.2))[0]
        if len(low) == 0:
            continue
        sub = f[low]
        # connected components over shared vertex ids (union-find)
        par = {}
        def find(a):
            while par.get(a, a) != a:
                par[a] = par.get(par[a], par[a]); a = par[a]
            return a
        for t in sub:
            ra, rb, rc = find(t[0]), find(t[1]), find(t[2])
            par.setdefault(ra, ra)
            if rb != ra: par[rb] = ra
            if rc != ra and rc != rb: par[rc] = ra
        roots = np.array([find(t[0]) for t in sub])
        for r in np.unique(roots):
            fi = low[roots == r]
            if len(fi) < 8:
                continue
            V = i['v'][np.unique(f[fi])]
            comps.append((k, fi, V.min(0), V.max(0)))
    wheels, assign = {}, {}
    for q, (sx, sz) in {'FL': (-1, 1), 'FR': (1, 1), 'RL': (-1, -1), 'RR': (1, -1)}.items():
        best = None
        for c in comps:
            lo, hi = c[2], c[3]
            cx, cz = (lo[0] + hi[0]) / 2, (lo[2] + hi[2]) / 2
            if np.sign(cx) != sx or np.sign(cz) != sz:
                continue
            dy, dz = hi[1] - lo[1], hi[2] - lo[2]
            if not (0.45 < dy < 1.05 and 0.45 < dz < 1.05 and abs(dy - dz) < 0.2 * max(dy, dz) and lo[1] < 0.12):
                continue
            score = dy * (hi[0] - lo[0] + 0.05)
            if best is None or score > best[0]:
                best = (score, c)
        if best is None:
            return None, None
        lo, hi = best[1][2], best[1][3]
        r = max(hi[1] - lo[1], hi[2] - lo[2]) / 2
        cen = np.array([(lo[0] + hi[0]) / 2, lo[1] + (hi[1] - lo[1]) / 2, (lo[2] + hi[2]) / 2])
        wheels[q] = dict(c=cen, r=r, w=hi[0] - lo[0])
        for c in comps:   # rim, spokes, nuts, discs: round pieces centred on the same axle
            clo, chi = c[2], c[3]
            cc = (clo + chi) / 2
            dy, dz = chi[1] - clo[1], chi[2] - clo[2]
            if np.hypot(cc[1] - cen[1], cc[2] - cen[2]) > 0.06 or abs(cc[0] - cen[0]) > 0.35:
                continue
            if max(dy, dz) > 0.25 and abs(dy - dz) > 0.25 * max(dy, dz):
                continue   # not round (a caliper or a fender liner)
            assign.setdefault(c[0], []).append((c[1], 'Wheel_' + q))
    return wheels, assign


def split_parts(inst, wheels, cand, assign=None):
    """faces -> part name, per instance"""
    parts = []
    for k, i in enumerate(inst):
        nf = len(i['f'])
        out = np.array(['Body'] * nf, dtype=object)
        if assign is not None:
            for fi, pn in assign.get(k, []):
                out[fi] = pn
        elif wheels is not None and k in cand:
            cen = i['v'][i['f']].mean(1)
            for q, w in wheels.items():
                d = np.hypot(cen[:, 1] - w['c'][1], cen[:, 2] - w['c'][2])
                m = (d < w['r'] * 1.08) & (np.abs(cen[:, 0] - w['c'][0]) < max(0.35, w['w']))
                out[m] = 'Wheel_' + q
        for pn in np.unique(out):
            parts.append((pn, k, out == pn))
    return parts


# ------------------------------------------------------------------ materials
def classify(m, name, paint_re, glass_re):
    mn = name.lower()
    alpha_mode = getattr(m, 'alphaMode', None) or 'OPAQUE'
    if (paint_re and re.search(paint_re, name, re.I)) or (not paint_re and PAINT_RE.search(mn) and not GLASS_RE.search(mn) and not LIGHT_RE.search(mn)):
        return 1
    em = getattr(m, 'emissiveFactor', None)
    if glass_re and re.search(glass_re, name, re.I):
        return 2
    if re.search(r'(window|windshield|windscreen|^glass|_glass$|^glass_|clear_glass)', mn) and not re.search(r'(light|lamp|glow)', mn):
        return 2
    if LIGHT_RE.search(mn) or (em is not None and np.max(em) > 0.05 and getattr(m, 'emissiveTexture', None) is None):
        return 3
    if re.search(r'(tire|tyre|rubber)', mn):
        return 4
    return 0


def to_rgb01(c, n=4):
    if c is None:
        return np.ones(n)
    c = np.asarray(c, float)
    if c.max() > 1.0 + 1e-6:
        c = c / 255.0
    if len(c) < n:
        c = np.concatenate([c, np.ones(n - len(c))])
    return c[:n]


def save_tex(img, path, maxsize, alpha):
    img = img.convert('RGBA' if alpha else 'RGB')
    if max(img.size) > maxsize:
        f = maxsize / max(img.size)
        img = img.resize((max(4, int(img.size[0] * f)), max(4, int(img.size[1] * f))), Image.LANCZOS)
    if alpha:
        img.save(path, optimize=True)
    else:
        img.save(path, quality=88)


def tex_meta(guid, kind, maxsize):
    normal = kind == 'n'
    linear = kind in ('n', 'm')
    return f"""fileFormatVersion: 2
guid: {guid}
TextureImporter:
  internalIDToNameTable: []
  externalObjects: {{}}
  serializedVersion: 13
  mipmaps:
    mipMapMode: 0
    enableMipMap: 1
    sRGBTexture: {0 if linear else 1}
    linearTexture: 0
    fadeOut: 0
    borderMipMap: 0
    mipMapsPreserveCoverage: 0
    alphaTestReferenceValue: 0.5
    mipMapFadeDistanceStart: 1
    mipMapFadeDistanceEnd: 3
  bumpmap:
    convertToNormalMap: 0
    externalNormalMap: 0
    heightScale: 0.25
    normalMapFilter: 0
    flipGreenChannel: 0
  isReadable: 0
  streamingMipmaps: 0
  streamingMipmapsPriority: 0
  vTOnly: 0
  ignoreMipmapLimit: 0
  grayScaleToAlpha: 0
  generateCubemap: 6
  cubemapConvolution: 0
  seamlessCubemap: 0
  textureFormat: 1
  maxTextureSize: {maxsize}
  textureSettings:
    serializedVersion: 2
    filterMode: 1
    aniso: 4
    mipBias: 0
    wrapU: 0
    wrapV: 0
    wrapW: 0
  nPOTScale: 1
  lightmap: 0
  compressionQuality: 50
  spriteMode: 0
  spriteExtrude: 1
  spriteMeshType: 1
  alignment: 0
  spritePivot: {{x: 0.5, y: 0.5}}
  spritePixelsToUnits: 100
  spriteBorder: {{x: 0, y: 0, z: 0, w: 0}}
  spriteGenerateFallbackPhysicsShape: 1
  alphaUsage: 1
  alphaIsTransparency: 0
  spriteTessellationDetail: -1
  textureType: {1 if normal else 0}
  textureShape: 1
  singleChannelComponent: 0
  flipbookRows: 1
  flipbookColumns: 1
  maxTextureSizeSet: 0
  compressionQualitySet: 0
  textureFormatSet: 0
  ignorePngGamma: 0
  applyGammaDecoding: 0
  swizzle: 50462976
  cookieLightType: 0
  platformSettings:
  - serializedVersion: 4
    buildTarget: DefaultTexturePlatform
    maxTextureSize: {maxsize}
    resizeAlgorithm: 0
    textureFormat: -1
    textureCompression: 1
    compressionQuality: 50
    crunchedCompression: 0
    allowsAlphaSplitting: 0
    overridden: 0
    ignorePlatformSupport: 0
    androidETC2FallbackOverride: 0
    forceMaximumCompressionQuality_BC6H_BC7: 0
  spriteSheet:
    serializedVersion: 2
    sprites: []
    outline: []
    customData: 
    physicsShape: []
    bones: []
    spriteID: 
    internalID: 0
    vertices: []
    indices: 
    edges: []
    weights: []
    secondaryTextures: []
    spriteCustomMetadata:
      entries: []
    nameFileIdTable: {{}}
  mipmapLimitGroupName: 
  pSDRemoveMatte: 0
  userData: 
  assetBundleName: 
  assetBundleVariant: 
"""


def mat_yaml(name, keywords, queue, tag, texenvs, floats, colors, ints):
    kw = ''.join(f'\n  - {k}' for k in keywords) if keywords else ' []'
    te = ''
    for k, g in texenvs.items():
        ref = f'{{fileID: 2800000, guid: {g}, type: 3}}' if g else '{fileID: 0}'
        te += f"""
    - {k}:
        m_Texture: {ref}
        m_Scale: {{x: 1, y: 1}}
        m_Offset: {{x: 0, y: 0}}"""
    fl = ''.join(f'\n    - {k}: {v:g}' for k, v in floats.items())
    it = ''.join(f'\n    - {k}: {v}' for k, v in ints.items()) or ' []'
    co = ''.join(f'\n    - {k}: {{r: {c[0]:.4f}, g: {c[1]:.4f}, b: {c[2]:.4f}, a: {c[3]:.4f}}}' for k, c in colors.items())
    tagmap = f'{{RenderType: {tag}}}' if tag else '{}'
    return f"""%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!21 &2100000
Material:
  serializedVersion: 8
  m_ObjectHideFlags: 0
  m_CorrespondingSourceObject: {{fileID: 0}}
  m_PrefabInstance: {{fileID: 0}}
  m_PrefabAsset: {{fileID: 0}}
  m_Name: {name}
  m_Shader: {STD_SHADER}
  m_Parent: {{fileID: 0}}
  m_ModifiedSerializedProperties: 0
  m_ValidKeywords:{kw}
  m_InvalidKeywords: []
  m_LightmapFlags: 4
  m_EnableInstancingVariants: 1
  m_DoubleSidedGI: 0
  m_CustomRenderQueue: {queue}
  stringTagMap: {tagmap}
  disabledShaderPasses: []
  m_LockedProperties: 
  m_SavedProperties:
    serializedVersion: 3
    m_TexEnvs:{te}
    m_Ints:{it}
    m_Floats:{fl}
    m_Colors:{co}
  m_BuildTextureStacks: []
  m_AllowLocking: 1
"""


def write_meta_asset(path, guid):
    with open(path + '.meta', 'w') as f:
        f.write(f'fileFormatVersion: 2\nguid: {guid}\nNativeFormatImporter:\n  externalObjects: {{}}\n  mainObjectFileID: 2100000\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n')


def write_text_meta(path, guid):
    with open(path + '.meta', 'w') as f:
        f.write(f'fileFormatVersion: 2\nguid: {guid}\nTextScriptImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n')


LAMP_NAME_RE = re.compile(r'(light|lamp|lens|led|indicator|signal|blinker|turn|brake|stop|reverse|tail|head|drl|reflector)', re.I)


def lamp_zones(inst, mats, mat_index, length):
    """0 none, 1 head, 2 tail/brake, 3 indicator (amber), 4 reverse. By name/emission/colour + where the faces are."""
    acc = {}
    for i in inst:
        k = mat_index[id(i['mat'])]
        cen = i['v'][i['f']].mean(1)
        a = acc.setdefault(k, [0.0, 0.0, 0.0, 0.0, 0])   # sum z, sum y, sum |x|, area-ish, faces
        a[0] += cen[:, 2].sum(); a[1] += cen[:, 1].sum(); a[2] += np.abs(cen[:, 0]).sum(); a[4] += len(cen)
    zones = [0] * len(mats)
    for k, m in enumerate(mats):
        if k not in acc or acc[k][4] == 0:
            continue
        name = mat_name(m)
        if GLASS_RE.search(name) and re.search(r'(window|windshield|windscreen)', name, re.I):
            continue
        em = getattr(m, 'emissiveFactor', None)
        emissive = em is not None and np.max(to_rgb01(em, 3)) > 0.05
        if not (LAMP_NAME_RE.search(name) or emissive):
            continue
        if re.search(r'(interior|dash|cabin|gauge|screen|seat)', name, re.I):
            continue
        z = acc[k][0] / acc[k][4]; y = acc[k][1] / acc[k][4]
        if y < 0.25 or y > 1.6:
            continue
        col = to_rgb01(getattr(m, 'baseColorFactor', None))[:3]
        amber = col[0] > 0.6 and 0.25 < col[1] < 0.7 and col[2] < 0.3
        red = col[0] > 0.35 and col[1] < 0.25 and col[2] < 0.25
        nm = name.lower()
        if 'indicator' in nm or 'turn' in nm or 'blinker' in nm or 'orange' in nm or amber:
            zones[k] = 3 if abs(z) > 0.25 * length else 0
        elif z > 0.3 * length:
            zones[k] = 1
        elif z < -0.3 * length:
            zones[k] = 4 if ('reverse' in nm or 'backup' in nm) else 2
        if zones[k] == 1 and red:
            zones[k] = 0
    return zones


def sample_tex(img, uv):
    """albedo rgb at uv (n,2), wrap, gltf v flipped as trimesh gives it."""
    a = np.asarray(img.convert('RGB'), np.float32) / 255.0
    h, w = a.shape[:2]
    x = (np.mod(uv[:, 0], 1.0) * (w - 1)).astype(int)
    y = ((1.0 - np.mod(uv[:, 1], 1.0)) * (h - 1)).astype(int)
    return a[y, x]


def carve_lamps(inst, mats, mat_index, zones, cfg, wheels, assign):
    """Lamps painted into a shared body texture: find the model's own lens faces
    (by where they are, which way they face, and the texture colour under them) and
    give them their own lamp slot. Nothing is added to the car; returns {inst: zone per face}."""
    have = set(z for z in zones if z)
    allv = np.concatenate([i['v'] for i in inst])
    lo, hi = allv.min(0), allv.max(0)
    L, W, H = hi[2] - lo[2], hi[0] - lo[0], hi[1] - lo[1]
    police = cfg.get('kind') in ('police', 'swat') or cfg['id'].startswith(('police', 'swat'))
    def spot(front, ylo, yhi):
        band = allv[(np.abs(allv[:, 0]) > 0.22 * W) & (np.abs(allv[:, 0]) < 0.42 * W) & (allv[:, 1] > lo[1] + ylo * H) & (allv[:, 1] < lo[1] + yhi * H)]
        if len(band) < 10:
            return np.array([0.33 * W, 0.5 * H])
        zz = band[:, 2]
        sel = band[zz >= np.percentile(zz, 97)] if front else band[zz <= np.percentile(zz, 3)]
        return np.array([np.median(np.abs(sel[:, 0])), np.median(sel[:, 1]) - lo[1]])
    hs, ts = spot(True, 0.38, 0.62), spot(False, 0.45, 0.72)
    out = {}
    texcache = {}
    for k, i in enumerate(inst):
        mk = mat_index[id(i['mat'])]
        if zones[mk]:
            continue
        if cfg.get('nolamp') and re.search(cfg['nolamp'], mat_name(i['mat'])):
            continue   # per-car: parts that are never lamps (grille, handles, glass ...)
        m = i['mat']
        f = i['f']; V = i['v']
        tri = V[f]; c = tri.mean(1)
        nrm = np.cross(tri[:, 1] - tri[:, 0], tri[:, 2] - tri[:, 0])
        nrm /= np.maximum(1e-9, np.linalg.norm(nrm, axis=1))[:, None]
        # colour under each face
        fac = to_rgb01(getattr(m, 'baseColorFactor', None))[:3]
        img = getattr(m, 'baseColorTexture', None)
        if img is not None and i['uv'] is not None:
            key = id(img)
            if key not in texcache:
                texcache[key] = img
            col = sample_tex(img, i['uv'][f].mean(1)) * fac
        else:
            col = np.tile(fac, (len(f), 1))
        r, g, b = col[:, 0], col[:, 1], col[:, 2]
        lum = 0.3 * r + 0.59 * g + 0.11 * b
        mx = col.max(1); mn = col.min(1); sat = (mx - mn) / np.maximum(mx, 1e-3)
        red = (r > 0.3) & (r > 1.8 * g) & (r > 1.8 * b)
        blue = (b > 0.3) & (b > 1.6 * r) & (b > 1.2 * g)
        amber = (r > 0.55) & (g > 0.22) & (g < 0.7 * r) & (b < 0.35 * r)
        white = (lum > 0.55) & (sat < 0.25)
        ax = np.abs(c[:, 0]); y = c[:, 1] - lo[1]; z = c[:, 2]
        lab = np.zeros(len(f), np.int8)
        side_ok = (ax > 0.12 * W) & (ax < 0.5 * W) & (y > 0.25 * H) & (y < 0.75 * H)
        front = side_ok & (z > hi[2] - 0.13 * L) & (nrm[:, 2] > 0.25)
        rear = side_ok & (z < lo[2] + 0.12 * L) & (nrm[:, 2] < -0.25)
        dh = np.hypot(ax - hs[0], y - hs[1]); dt = np.hypot(ax - ts[0], y - ts[1])
        if 1 not in have:
            lab[front & (dh < 0.2) & white] = 1
        if 3 not in have:
            lab[(front | rear) & amber] = 3
        if 2 not in have:
            lab[rear & red & (dt < 0.45)] = 2
        if 4 not in have:
            lab[rear & (dt < 0.13) & (lum > 0.88) & (sat < 0.15) & (lab == 0)] = 4
        if police and not ({5, 6} & have):
            roof = (y > 0.86 * H) & (np.abs(z - (lo[2] + hi[2]) / 2) < 0.35 * L) & (ax < 0.5 * W)
            grille = (z > hi[2] - 0.1 * L) & (nrm[:, 2] > 0.3) & (y > 0.3 * H) & (y < 0.7 * H) & (sat > 0.6)
            lab[(roof | grille) & red & (sat > 0.55)] = 5
            lab[(roof | grille) & blue & (sat > 0.55)] = 6
        if lab.any():
            out[k] = lab
    return out


def export_materials(cid, mats, repo, cfg, texmax, zones=None):
    texdir = os.path.join(repo, 'Assets', 'TrafficTex')
    matdir = os.path.join(repo, 'Assets', 'Resources', 'Traffic', 'Mats')
    os.makedirs(texdir, exist_ok=True); os.makedirs(matdir, exist_ok=True)
    seen = {}
    out = []
    for k, m in enumerate(mats):
        name = mat_name(m) or f'mat{k}'
        cat = classify(m, name, cfg.get('paint'), cfg.get('glass'))
        base = to_rgb01(getattr(m, 'baseColorFactor', None))
        metal = getattr(m, 'metallicFactor', None); metal = 1.0 if metal is None else float(metal)
        rough = getattr(m, 'roughnessFactor', None); rough = 1.0 if rough is None else float(rough)
        alpha_mode = getattr(m, 'alphaMode', None) or 'OPAQUE'
        tex = {}

        def put(img, kind, alpha=False, size=texmax):
            if img is None:
                return None
            h = hashlib.md5(img.tobytes()).hexdigest()[:12] + kind
            if h in seen:
                return seen[h]
            fn = f'{cid}_{len(seen)}_{kind}.' + ('png' if (alpha or kind != 'a') else 'jpg')
            p = os.path.join(texdir, fn)
            save_tex(img, p, size, alpha or kind != 'a')
            g = guid_for(cid + fn)
            with open(p + '.meta', 'w') as f:
                f.write(tex_meta(g, kind, size))
            seen[h] = g
            return g

        bt = getattr(m, 'baseColorTexture', None)
        has_alpha = alpha_mode != 'OPAQUE' and bt is not None and bt.mode in ('RGBA', 'LA')
        if cat == 1 and cfg.get('paint_drop_texture', False):
            bt = None
        tex['_MainTex'] = put(bt, 'a', has_alpha)
        tex['_BumpMap'] = put(getattr(m, 'normalTexture', None), 'n', size=min(texmax, 1024))
        mr = getattr(m, 'metallicRoughnessTexture', None)
        mg = None
        if mr is not None:
            a = np.asarray(mr.convert('RGB'), np.float32) / 255.0
            met = np.clip(a[:, :, 2] * metal, 0, 1)
            smo = np.clip(1.0 - a[:, :, 1] * rough, 0, 1)
            arr = np.stack([met, met, met, smo], -1)
            mg = put(Image.fromarray((arr * 255).astype(np.uint8), 'RGBA'), 'm', True, min(texmax, 1024))
        tex['_MetallicGlossMap'] = mg
        em = to_rgb01(getattr(m, 'emissiveFactor', None), 3) if getattr(m, 'emissiveFactor', None) is not None else np.zeros(3)
        et = getattr(m, 'emissiveTexture', None)
        tex['_EmissionMap'] = put(et, 'e') if et is not None else None
        if cfg.get('lampglow') and zones is not None and zones[k] > 0 and bt is not None and re.search(cfg['lampglow'], mat_name(m)):
            # per-car: lens texture too dark to glow (smoked light bar) -> every reddish texel glows fully
            a = np.asarray(bt.convert('RGB'), np.float32) / 255.0
            red = (a[:, :, 0] > 0.12) & (a[:, :, 0] > 1.4 * a[:, :, 1]) & (a[:, :, 0] > 1.4 * a[:, :, 2])
            e = np.where(red[:, :, None], np.array([1.0, 1.0, 1.0]), a * 0.5)
            tex['_EmissionMap'] = put(Image.fromarray((e * 255).astype(np.uint8), 'RGB'), 'e')

        kws, floats, ints, colors = [], {}, {}, {}
        queue, tag = -1, ''
        col = base.copy()
        if cat == 1:              # car paint: clear-coat look
            metal = max(metal, 0.35) if metal > 0.05 else 0.25
            rough = min(rough, 0.25)
        if cat == 2:              # glass
            col[3] = float(np.clip(col[3] if col[3] < 0.95 else 0.35, 0.18, 0.75))
            metal, rough = 0.0, 0.03
            kws.append('_ALPHAPREMULTIPLY_ON'); queue, tag = 3000, 'Transparent'
            floats['_Mode'] = 3; ints.update({'_SrcBlend': 1, '_DstBlend': 10, '_ZWrite': 0})
        elif alpha_mode == 'MASK':
            kws.append('_ALPHATEST_ON'); queue, tag = 2450, 'TransparentCutout'
            floats['_Mode'] = 1; floats['_Cutoff'] = float(getattr(m, 'alphaCutoff', 0.5) or 0.5)
            ints.update({'_SrcBlend': 1, '_DstBlend': 0, '_ZWrite': 1})
        elif alpha_mode == 'BLEND':
            kws.append('_ALPHABLEND_ON'); queue, tag = 3000, 'Transparent'
            floats['_Mode'] = 2; ints.update({'_SrcBlend': 5, '_DstBlend': 10, '_ZWrite': 0})
        else:
            floats['_Mode'] = 0; ints.update({'_SrcBlend': 1, '_DstBlend': 0, '_ZWrite': 1})
        if tex['_BumpMap']:
            kws.append('_NORMALMAP')
        if mg:
            kws.append('_METALLICGLOSSMAP')
        if zones is not None and zones[k] > 0:
            # lamp: emission driven at runtime (off until lit); keyword baked so the variant ships
            kws.append('_EMISSION')
            colors['_EmissionColor'] = [0, 0, 0, 1]
            if cat == 1:
                cat = 3
        elif np.max(em) > 0.01 or tex['_EmissionMap']:
            kws.append('_EMISSION')
            colors['_EmissionColor'] = list(np.minimum(em if np.max(em) > 0.01 else np.ones(3), 1.0) * 0.8) + [1.0]
        else:
            colors['_EmissionColor'] = [0, 0, 0, 1]
        floats.update({'_Metallic': float(np.clip(metal, 0, 1)), '_Glossiness': float(np.clip(1 - rough, 0, 1)),
                       '_GlossMapScale': 1.0, '_BumpScale': 1.0, '_Cutoff': floats.get('_Cutoff', 0.5)})
        colors['_Color'] = list(col)
        mname = f'{cid}_{k}'
        y = mat_yaml(mname, sorted(set(kws)), queue, tag, tex, floats, colors, ints)
        p = os.path.join(matdir, mname + '.mat')
        with open(p, 'w') as f:
            f.write(y)
        write_meta_asset(p, guid_for(mname + '.mat'))
        out.append((mname, cat, name))
    return out


# ------------------------------------------------------------------ mesh file
def write_bytes(path, info, parts_out, mats_out):
    """format v2: positions int16 (part bounds), normals int8, uv float16, indices u16/u32"""
    b = io.BytesIO()
    def ws(s):
        e = s.encode('utf-8'); b.write(struct.pack('<H', len(e))); b.write(e)
    b.write(b'TCAR'); b.write(struct.pack('<i', 3))
    b.write(struct.pack('<5f', info['length'], info['width'], info['height'], info['wheelR'], info['wheelbase']))
    b.write(struct.pack('<i', len(mats_out)))
    for mname, cat, orig, zone, side in mats_out:
        ws(mname); b.write(struct.pack('<B', cat)); ws(orig); b.write(struct.pack('<Bb', zone, side))
    b.write(struct.pack('<i', len(parts_out)))
    for pname, pivot, subs in parts_out:
        ws(pname); b.write(struct.pack('<3f', *pivot))
        allV = np.concatenate([sub[1] for sub in subs])
        lo, hi = allV.min(0), allV.max(0)
        ext = np.maximum(hi - lo, 1e-4)
        b.write(struct.pack('<6f', *lo, *ext))
        b.write(struct.pack('<i', len(subs)))
        for mi, V, N, UV, F in subs:
            nv = len(V)
            b.write(struct.pack('<ii', mi, nv))
            q = np.round((np.asarray(V) - lo) / ext * 65535.0 - 32768.0).clip(-32768, 32767).astype('<i2')
            b.write(q.tobytes())
            n8 = np.round(np.asarray(N) * 127.0).clip(-127, 127).astype('i1')
            b.write(n8.tobytes())
            b.write(np.asarray(UV, '<f2').tobytes())
            wide = nv > 65535
            b.write(struct.pack('<iB', F.size, 1 if wide else 0))
            b.write(np.asarray(F, '<u4' if wide else '<u2').tobytes())
    with open(path, 'wb') as f:
        f.write(b.getvalue())
    return b.tell()


_ip = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'indicators.json')
INDICATORS = json.load(open(_ip)) if os.path.exists(_ip) else {}


def process(cfg, raw, repo):
    cid = cfg['id']
    src = os.path.join(raw, cfg['uid'] + '.glb')
    if not os.path.exists(src):
        src = os.path.join(raw, cfg['uid'], 'scene.gltf')
    tmp = os.path.join(tempfile.gettempdir(), cid + '_s.glb')
    n0, n1 = simplify(src, tmp, cfg.get('tris', 60000))
    inst = instances(tmp)
    if cfg.get('drop'):
        inst = [i for i in inst if not re.search(cfg['drop'], i['name'] + ' ' + mat_name(i['mat']), re.I)]
    # drop stray objects far from the car (ground planes, studio props, detached parts)
    cents = np.array([i['v'].mean(0) for i in inst]); w = np.array([len(i['f']) for i in inst], float)
    med = np.array([np.median(cents[:, a]) for a in range(3)])
    ext = np.percentile(np.abs(np.concatenate([i['v'] for i in inst]) - med), 95, axis=0)
    keep = [k for k in range(len(inst)) if abs(cents[k][0] - med[0]) < 1.3 * ext[0] and abs(cents[k][2] - med[2]) < 1.3 * ext[2]]
    inst = [inst[k] for k in keep]
    if cfg.get('zup'):   # model exported Z-up inside a Y-up glTF: stand it up first
        for i in inst:
            i['v'] = np.column_stack([i['v'][:, 0], i['v'][:, 2], -i['v'][:, 1]])
            i['n'] = np.column_stack([i['n'][:, 0], i['n'][:, 2], -i['n'][:, 1]])
    scale = canonicalise(inst, cfg['front'], cfg['length'])

    # per-car: remove hidden inner faces that poke through the skin (z-fighting specks).
    # box = fractions of length (z, 0 = rear), height (y) and half-width (|x|)
    for rule in cfg.get('dropfaces', []):
        allv = np.concatenate([q['v'] for q in inst]); lo, hi = allv.min(0), allv.max(0)
        for q in inst:
            if not re.search(rule['mat'], mat_name(q['mat'])): continue
            C = q['v'][q['f']].mean(1)
            fz = (C[:, 2] - lo[2]) / (hi[2] - lo[2]); fy = (C[:, 1] - lo[1]) / (hi[1] - lo[1])
            fx = np.abs(C[:, 0]) / ((hi[0] - lo[0]) / 2)
            z0, z1, y0, y1, x1 = rule['box']
            kill = (fz > z0) & (fz < z1) & (fy > y0) & (fy < y1) & (fx < x1)
            q['f'] = q['f'][~kill]
    assign = None
    if cfg.get('geowheels'):
        wheels, cand = None, []
    else:
        wheels, cand = find_wheels(inst, cfg.get('wheel'))
    if wheels is None:
        wheels, assign = geo_wheels(inst)
    allv = np.concatenate([i['v'] for i in inst])
    lo, hi = allv.min(0), allv.max(0)
    # unique materials
    mats, mat_index = [], {}
    for i in inst:
        key = id(i['mat'])
        if key not in mat_index:
            mat_index[key] = len(mats); mats.append(i['mat'])
    zones = lamp_zones(inst, mats, mat_index, cfg['length'])
    for rx, zz in (cfg.get('zonemap') or {}).items():   # per-car: which named material is which lamp
        for k, m in enumerate(mats):
            if re.search(rx, mat_name(m)):
                zones[k] = int(zz)
    if cfg.get('nolamp'):
        for k, m in enumerate(mats):
            if re.search(cfg['nolamp'], mat_name(m)):
                zones[k] = 0
    mats_out = export_materials(cid, mats, repo, cfg, cfg.get('texmax', 1024), zones)
    # lamp materials get a left and a right slot so indicators can blink per side
    ext, ext_index = [], {}
    def ext_slot(k, z, sd):
        key = (k, z, sd)
        if key not in ext_index:
            mo = mats_out[k]
            ext_index[key] = len(ext); ext.append((mo[0], mo[1], mo[2], z, sd))
        return ext_index[key]
    for k in range(len(mats_out)):
        if zones[k] > 0:
            ext_slot(k, zones[k], -1); ext_slot(k, zones[k], 1)
        else:
            ext_slot(k, 0, 0)
    # per-car override: lamp zones only from the model's own named lamp materials
    # (carving guesses lenses out of a shared body texture and can land on paint)
    carve = {} if cfg.get('nocarve') else carve_lamps(inst, mats, mat_index, zones, cfg, wheels, assign)
    _av = np.concatenate([q['v'] for q in inst]); _hw = (_av[:, 0].max() - _av[:, 0].min()) / 2
    for rx, bad in (cfg.get('dropzone') or {}).items():   # per-car: carved zones that are wrong on a part
        xmax = 9.0
        if isinstance(bad, dict):
            xmax = bad.get('xmax', 9.0); bad = bad['zones']   # only faces nearer the centre line than xmax*half-width
        for k, zf in carve.items():
            if re.search(rx, mat_name(inst[k]['mat'])):
                cx = np.abs(inst[k]['v'][inst[k]['f']].mean(1)[:, 0]) / _hw
                zf[np.isin(zf, bad) & (cx < xmax)] = 0
    parts = split_parts(inst, wheels, cand, assign)
    groups = {}
    for pname, k, mask in parts:
        mk = mat_index[id(inst[k]['mat'])]
        cx = inst[k]['v'][inst[k]['f']].mean(1)[:, 0]
        if zones[mk] > 0:
            for sd in (-1, 1):
                m2 = mask & ((cx < 0) if sd < 0 else (cx >= 0))
                if m2.any():
                    groups.setdefault(pname, {}).setdefault(ext_slot(mk, zones[mk], sd), []).append((k, m2))
        else:
            lab = carve.get(k)
            rest = mask.copy()
            if lab is not None and pname == 'Body':
                for z in np.unique(lab[mask]):
                    if z == 0:
                        continue
                    for sd in (-1, 1):
                        m2 = mask & (lab == z) & ((cx < 0) if sd < 0 else (cx >= 0))
                        if m2.any():
                            groups.setdefault(pname, {}).setdefault(ext_slot(mk, int(z), sd), []).append((k, m2))
                            rest &= ~m2
            if rest.any():
                groups.setdefault(pname, {}).setdefault(ext_slot(mk, 0, 0), []).append((k, rest))
    # no turn signals on the model: cut them out of the model's own head / tail lamp lens,
    # at the spot the real car has them (Tools/traffic/indicators.json, researched per car).
    # Same faces, nothing added. Zone 3 amber, 7 red indicator, 8 US-style red brake+turn.
    if not any(e[3] == 3 for e in ext) and 'Body' in groups:
        body = groups['Body']
        ind = INDICATORS.get(cid, {})
        for z, key in ((1, 'front'), (2, 'rear')):
            pos = ind.get(key, 'outer')
            if pos in ('bumper', 'mirror'):
                pos = 'outer'          # no lens there on this model: nearest part of the cluster
            red = z == 2 and ind.get('rear_color') == 'red'
            slots = [si for si in list(body.keys()) if ext[si][3] == z]
            if not slots:
                continue
            if pos == 'whole':
                if z == 2:
                    for si in slots:
                        mk_ = [kk for kk, vv in ext_index.items() if vv == si][0][0]
                        body.setdefault(ext_slot(mk_, 8, ext[si][4]), []).extend(body.pop(si))
                continue
            ax = 1 if pos in ('lower', 'upper') else 0
            for sd in (-1, 1):
                ss = [si for si in slots if ext[si][4] == sd]
                vals = [np.abs(inst[k]['v'][inst[k]['f'][m]].mean(1)[:, ax]) if ax == 0 else inst[k]['v'][inst[k]['f'][m]].mean(1)[:, 1]
                        for si in ss for k, m in body[si]]
                if not vals:
                    continue
                vals = np.concatenate(vals)
                if len(vals) < 4:
                    continue
                v0, v1 = np.percentile(vals, 2), np.percentile(vals, 98)
                if v1 - v0 < 0.04:
                    continue
                for si in ss:
                    keep, move = [], []
                    for k, m in body[si]:
                        c = inst[k]['v'][inst[k]['f']].mean(1)
                        a = np.abs(c[:, 0]) if ax == 0 else c[:, 1]
                        sel = {'outer': a > v0 + 0.68 * (v1 - v0), 'inner': a < v0 + 0.32 * (v1 - v0),
                               'lower': a < v0 + 0.32 * (v1 - v0), 'upper': a > v0 + 0.68 * (v1 - v0)}[pos]
                        mo = m & sel
                        if mo.any():
                            move.append((k, mo))
                        if (m & ~mo).any():
                            keep.append((k, m & ~mo))
                    if move:
                        mk_ = [kk for kk, vv in ext_index.items() if vv == si][0][0]
                        body.setdefault(ext_slot(mk_, 7 if red else 3, sd), []).extend(move)
                        if keep:
                            body[si] = keep
                        else:
                            del body[si]
    parts_out = []
    for pname in ['Body', 'Wheel_FL', 'Wheel_FR', 'Wheel_RL', 'Wheel_RR']:
        if pname not in groups:
            continue
        pivot = np.zeros(3) if pname == 'Body' else wheels[pname[6:]]['c']
        subs = []
        for mi, lst in groups[pname].items():
            Vs, Ns, UVs, Fs, off = [], [], [], [], 0
            for k, mask in lst:
                i = inst[k]
                f = i['f'][mask]
                used, inv = np.unique(f, return_inverse=True)
                Vs.append(i['v'][used] - pivot); Ns.append(i['n'][used])
                UVs.append(i['uv'][used] if i['uv'] is not None else np.zeros((len(used), 2)))
                Fs.append(inv.reshape(-1, 3) + off); off += len(used)
            subs.append((mi, np.concatenate(Vs), np.concatenate(Ns), np.concatenate(UVs), np.concatenate(Fs)))
        parts_out.append((pname, pivot, subs))
    if wheels:
        wr = float(np.mean([w['r'] for w in wheels.values()]))
        wb = float((wheels['FL']['c'][2] + wheels['FR']['c'][2]) / 2 - (wheels['RL']['c'][2] + wheels['RR']['c'][2]) / 2)
    else:
        wr, wb = 0.33, cfg['length'] * 0.6
    info = dict(length=float(hi[2] - lo[2]), width=float(hi[0] - lo[0]), height=float(hi[1] - lo[1]), wheelR=wr, wheelbase=wb)
    outdir = os.path.join(repo, 'Assets', 'Resources', 'Traffic', 'Cars')
    os.makedirs(outdir, exist_ok=True)
    bp = os.path.join(outdir, cid + '.bytes')
    size = write_bytes(bp, info, parts_out, ext)
    write_text_meta(bp, guid_for(cid + '.bytes'))
    report = dict(id=cid, tris_in=n0, tris_out=n1, bytes=size, wheels=bool(wheels), info={k: round(v, 3) for k, v in info.items()},
                  paint=[m[2] for m in mats_out if m[1] == 1], glass=[m[2] for m in mats_out if m[1] == 2],
                  wheel_parts=len(cand), mats=len(mats_out), lamps={z: sum(1 for e in ext if e[3] == z) for z in (1, 2, 3, 4, 5, 6)})
    return report, inst, wheels


if __name__ == '__main__':
    cars = json.load(open(sys.argv[1]))
    raw, repo = sys.argv[2], sys.argv[3]
    only = set(sys.argv[4:])
    for c in cars:
        if only and c['id'] not in only:
            continue
        try:
            rep, _, _ = process(c, raw, repo)
            print(json.dumps(rep, ensure_ascii=False))
        except Exception as e:
            print(json.dumps(dict(id=c['id'], error=repr(e))))
