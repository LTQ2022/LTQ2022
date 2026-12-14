# 深城 realistic look: asset sources and licences

Everything shipped for the Shenzhen map is free. Batch 2 (ground, facades, street furniture, trees)
is CC0 (public domain) plus one SIL OFL font used only to letter the shop signs baked into a texture.
Batch 3 (building models, below) adds one Sketchfab model under CC BY 4.0 (the office tower): it
REQUIRES attribution, which is in `Assets/Resources/Shenzhen/ATTRIBUTION.txt` and in the in-game 关于 tab
(GameMain.DrawTabAbout). Residential towers and urban-village houses use tevy.dev CC0 models and
Poly Haven CC0 wall textures (credited there too). No paid asset is included.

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

## Batch 3: building models

| Shipped file(s) | Source model | Author | Licence | Use |
|---|---|---|---|---|
| sz_buildings.bytes (tower_* meshes), sz_bld_tw_frame/glass/lobby/shaft_a/p | [[FREE] Atlanta, Corperate Office Building](https://sketchfab.com/3d-models/free-atlanta-corperate-office-building-d96380fb001345cca9a9be121f3e43d5) | 99.Miles | CC BY 4.0 (+ author's NoAI note) | all 87 highrise/office slots |
| sz_buildings.bytes (res_* meshes), sz_bld_rs_a/p (top band), sz_bld_rsf_a/p | [Korean Apartment Tower](https://tevy.dev/models/korean-apartment-tower) (LOD1 near, LOD2 far) | tevy | CC0 1.0 | the 190 residential tower slots: cut into floors, recombined to 2.95 m floors + ~5.8 m lobby |
| sz_bld_rs_a/p (left half, swatches) | [Korean Villa Block](https://tevy.dev/models/korean-villa-block), [Mixed Tenant Block](https://tevy.dev/models/mixed-tenant-block) | tevy | CC0 1.0 | windows, AC units, shutters, shop interiors, signs, doors for the procedural urban-village houses / shop blocks (`ShenzhenVillage.cs`) |
| sz_bld_rs_a/p (right half, wall columns) | rectangular_facade_tiles, beige_wall_001 | Poly Haven | CC0 1.0 | ceramic-tile / plaster house walls (4 m x 8 m columns) |

Urban-village houses (1805 slots) and the 80 shop blocks are real geometry built at load time by
`ShenzhenVillage.cs` (recessed windows, burglar bars, AC units, balconies, 5.5 m shop floor, roller
shutters, parapet, stair house, water tank) from the atlas above; no photo-on-a-box facades.

Raw downloads: the Sketchfab glTF "converted" zip (signed-in account, Download 3D Model > glTF) into
`<raw>/<folder>/scene.gltf` (folder names at the top of `prep_buildings.py`); the tevy GLBs
(`https://tevy.dev/models/<name>/v1/lod1.glb`, `lod2.glb`) decoded to plain GLB (meshopt/KTX2) into
`$TEVY_DIR` (see `prep_tevy.py`); the two Poly Haven 1k texture sets into `<raw>/ph/<name>/`. Then:

```
python3 Tools/shenzhen/prep_buildings.py <raw> <out> Assets/Resources/Shenzhen/sz_layout.txt
```

Copy `<out>/sz_buildings.bytes` to `Assets/Resources/Shenzhen/` and `<out>/*.jpg` to `.../Tex/`
(the `.meta` files are in the repo: `*_a` sRGB, `*_p` linear, repeat wrap).
