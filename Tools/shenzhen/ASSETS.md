# 深城 realistic look: asset sources and licences

Everything shipped for the Shenzhen map's batch-2 look is free: CC0 (public domain) photo-scanned
materials and models, plus one SIL OFL font used only to letter the shop signs baked into a texture.
No CC-BY or paid asset is included, so the game needs no attribution screen for these (credits are
still welcome; see the list below).

Re-download the raw sources with `Tools/shenzhen/fetch_assets.sh [raw_dir] [fonts_dir]`, then rebuild:

```
python3 Tools/shenzhen/prep_textures.py <raw> <out> <fonts>/NotoSansSC-Bold.otf   # sz_*_a.jpg / sz_*_p.jpg
python3 Tools/shenzhen/prep_props.py    <raw> <out>                               # sz_props.bytes + atlas
python3 Tools/shenzhen/bake_trees.py    <raw> <out>                               # tree billboards
```

Copy `<out>/*` into `Assets/Resources/Shenzhen/Tex/` (rename `sz_trees_albedo.png` -> `sz_trees_a.png`,
`sz_trees_pack.png` -> `sz_trees_p.png`), and `sz_props.bytes` into `Assets/Resources/Shenzhen/`.
Keep the existing `.meta` files (import settings below). Python needs numpy, pillow, numba, trimesh,
scipy, fast_simplification.

## Sources

| Shipped file(s) | Source asset(s) | Site | Licence |
|---|---|---|---|
| sz_asphalt | Asphalt031 | ambientCG | CC0 1.0 |
| sz_paint (road markings) | Asphalt031 grain under a white thermoplastic tone | ambientCG | CC0 1.0 |
| sz_paving | concrete_pavement | Poly Haven | CC0 1.0 |
| sz_plaza | square_concrete_pavers | Poly Haven | CC0 1.0 |
| sz_tactile | TactilePaving001 | ambientCG | CC0 1.0 |
| sz_curb | concrete_floor_01 | Poly Haven | CC0 1.0 |
| sz_grass | Grass004 | ambientCG | CC0 1.0 |
| sz_concrete, sz_yard | Concrete031, Concrete034 | ambientCG | CC0 1.0 |
| sz_roof | painted_concrete | Poly Haven | CC0 1.0 |
| sz_metal | brushed-steel grain derived from asphalt_04 | Poly Haven | CC0 1.0 |
| sz_fac_t1/t2/t3 | Facade024A, Facade022A, Facade025B | ambientCG | CC0 1.0 |
| sz_fac_o1/o2 | Facade021A, Facade023A | ambientCG | CC0 1.0 |
| sz_fac_r1/r2 | Facade006 (+ rectangular_facade_tiles relief) | ambientCG / Poly Haven | CC0 1.0 |
| sz_fac_h | beige_wall_001 + Facade006 glass, composited | Poly Haven / ambientCG | CC0 1.0 |
| sz_store, sz_store2 | Facade023A interiors, Concrete031 base; sign lettering in Noto Sans SC Bold | ambientCG / Google Noto | CC0 1.0; font SIL OFL 1.1 |
| sz_shutter | rollershutter_door (model textures) | Poly Haven | CC0 1.0 |
| sz_props.bytes, sz_props_a/p | street-light, traffic-light, bus-stop-shelter, bollard (Urban Street Kit) | Grab3D | CC0 1.0 |
| sz_trees_a/p | jacaranda_tree, island_tree_02 (baked billboards) | Poly Haven | CC0 1.0 |
| sky (unchanged) | kloofendal HDRI (already in the project) | Poly Haven | CC0 1.0 |

Licence pages:
* ambientCG: https://docs.ambientcg.com/license/ (CC0 1.0, commercial use, no attribution required)
* Poly Haven: https://polyhaven.com/license (CC0 1.0)
* Grab3D: https://grab3d.com/license (every model CC0 1.0 public-domain dedication; commercial use,
  modification and redistribution inside games allowed, no attribution required. Grab3D states its
  models are produced with a partly automated/AI-assisted pipeline, see
  https://grab3d.com/how-we-make-models/ -- relevant only if a store asks for an AI-content disclosure.)
* Noto Sans SC: https://github.com/notofonts/noto-cjk (SIL Open Font License 1.1). The font file is
  NOT shipped; only rasterised glyphs inside sz_store*_a.jpg, which the OFL permits without conditions
  on the resulting artwork.

Model credits (optional under CC0): jacaranda_tree by Rico Cilliers / Poly Haven; island_tree_02 and
rollershutter_door by Poly Haven; Urban Street Kit by Grab3D; materials by ambientCG (Lennart Demes)
and Poly Haven.

## Import settings (.meta)

* `*_a` albedo: sRGB on; `*_p` pack (normal XY in RG, roughness in B): sRGB off, NOT a normal-map
  texture type (the shader decodes it). Max size 1024; atlases (`sz_props_*`, `sz_trees_*`) 2048.
* Android: ASTC 6x6 albedo, ASTC 5x5 packs, ASTC 4x4 tree albedo (alpha). Repeat wrap, except trees
  (clamp). Trees: alpha is transparency + mip maps preserve coverage (cutoff 0.5).
* Shaders `Custom/SZSurface` and `Custom/SZFoliage` are in GraphicsSettings > Always Included and in
  both shader lists of `Assets/Editor/BuildAll.cs`. If either shader or the textures are missing at
  runtime, ShenzhenBuilder falls back to the batch-1 flat vertex-colour look.
