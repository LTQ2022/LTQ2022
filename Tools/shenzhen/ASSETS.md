# 深城 realistic look: asset sources and licences

Everything shipped for the Shenzhen map is free. Batch 2 (ground, facades, street furniture, trees)
is CC0 (public domain) plus one SIL OFL font used only to letter the shop signs baked into a texture.
Batch 3 (building models, below) adds five Sketchfab models under CC BY 4.0: those REQUIRE
attribution, which is in `Assets/Resources/Shenzhen/ATTRIBUTION.txt` and in the in-game 关于 tab
(GameMain.DrawTabAbout). No paid asset is included.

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

## Batch 3: building models (Sketchfab, CC BY 4.0, attribution required)

| Shipped file(s) | Source model | Author | Licence | Use |
|---|---|---|---|---|
| sz_buildings.bytes (house_* meshes), sz_bld_hs_a/p | [LOW POLY - ASIAN TOWER BLOCK](https://sketchfab.com/3d-models/low-poly-asian-tower-block-694adf5094fa41f99a245ed822293f47) | Colin.Greenall | CC BY 4.0 | village houses (农民房), 1796 of 1805 house slots |
| sz_buildings.bytes (tower_* meshes), sz_bld_tw_frame/glass/lobby/shaft_a/p | [[FREE] Atlanta, Corperate Office Building](https://sketchfab.com/3d-models/free-atlanta-corperate-office-building-d96380fb001345cca9a9be121f3e43d5) | 99.Miles | CC BY 4.0 (+ author's NoAI note) | all 87 highrise/office slots |
| sz_fac_m1_a/p | [Hong Kong monster building](https://sketchfab.com/3d-models/hong-kong-monster-building-7ab718f877f54cfeaeac883850cc145f) | Pasha. | CC BY 4.0 | residential / shop-podium facades |
| sz_fac_m2_a/p | [Hong Kong monster building 2](https://sketchfab.com/3d-models/hong-kong-monster-building-2-e5aec5eb2f674f77a23d61ad42dd05da) | Pasha. | CC BY 4.0 | residential / shop-podium facades |
| sz_fac_m3_a/p | [Hong kong monster building 3](https://sketchfab.com/3d-models/hong-kong-monster-building-3-8ad38d2c3cdd49aea07017379c31d238) | Pasha. | CC BY 4.0 | residential / shop-podium facades |

Raw downloads (glTF "converted" zips, signed-in Sketchfab account, Download 3D Model > glTF) are
not in the repo; unzip each into `<raw>/<folder>/scene.gltf` with the folder names listed at the top
of `prep_buildings.py`, then:

```
python3 Tools/shenzhen/prep_buildings.py <raw> <out> Assets/Resources/Shenzhen/sz_layout.txt
```

Copy `<out>/sz_buildings.bytes` to `Assets/Resources/Shenzhen/` and `<out>/*.jpg` to `.../Tex/`
(the `.meta` files are in the repo: `*_a` sRGB, `*_p` linear, repeat wrap, max 1024, house albedo 2048).
Re-run whenever `gen_layout.py` changes the building slots: placements are stored per slot id
(slots without one keep their procedural building). Also needs `meshcut.py` (same folder).

Fitting (real scale, no visible stretching): models are cut into pieces at a repeatable bay/floor
and recombined; uniform scale is set by the model's own floor pitch (house 3.475 model-m -> 2.81-3.20
m, door ~2.2 m, ground floor ~3.6 m; tower 6.17 units -> 3.9-4.2 m office floors, ~12 m bays,
~13 m lobby); the residual non-uniform scale is <= 13.5 % (median 4.5 %). Towers standing inside a
15.5 m shop podium (59 of 87) get no lobby model (it would be hidden), only shaft + crown.

## Import settings (.meta)

* `*_a` albedo: sRGB on; `*_p` pack (normal XY in RG, roughness in B): sRGB off, NOT a normal-map
  texture type (the shader decodes it). Max size 1024; atlases (`sz_props_*`, `sz_trees_*`) 2048.
* Android: ASTC 6x6 albedo, ASTC 5x5 packs, ASTC 4x4 tree albedo (alpha). Repeat wrap, except trees
  (clamp). Trees: alpha is transparency + mip maps preserve coverage (cutoff 0.5).
* Shaders `Custom/SZSurface` and `Custom/SZFoliage` are in GraphicsSettings > Always Included and in
  both shader lists of `Assets/Editor/BuildAll.cs`. If either shader or the textures are missing at
  runtime, ShenzhenBuilder falls back to the batch-1 flat vertex-colour look.
