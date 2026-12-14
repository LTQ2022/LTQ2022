# 深城 / Shenzhen map (batch 1)

* `gen_layout.py` -- single source of truth for the layout. Run `python3 Tools/shenzhen/gen_layout.py`
  to regenerate `Assets/Resources/Shenzhen/sz_layout.txt` (prints stats). Deterministic (fixed seed).
* `preview.py [outdir]` -- top-down / zoom / oblique PNGs of the same data (needs matplotlib).
* Runtime: `Assets/Scripts/ShenzhenBuilder.cs` turns the records into merged meshes + colliders;
  `ShenzhenCuller.cs` distance-culls small detail. Map id `shenzhen`, label 深城 · 现代.

Layout is hand-designed (Futian-inspired), not OSM data, so no ODbL attribution is needed.
Building placeholders are listed as `S` records / `ShenzhenBuilder.Slots` (id, type, centre, footprint,
yaw, height, base y) with one `Slot_####_<type>` GameObject each (BoxCollider) for later prefab swaps.
Reserved for batch 2: fenced race-circuit lot, x -1043..-457, z -993..-657 (about 586 x 336 m).

# Batch 2: realistic look

* Assets: `fetch_assets.sh` re-downloads the CC0/OFL raws; `prep_textures.py`, `prep_props.py`,
  `bake_trees.py` build `Assets/Resources/Shenzhen/Tex/*` and `Assets/Resources/Shenzhen/sz_props.bytes`.
  Sources, licences and import settings: `ASSETS.md`.
* `szraster.py` -- small numba rasterizer used to bake the tree billboards and to render textured
  previews of the C#-built meshes (offline only, not shipped).
* Runtime: `ShenzhenBuilder.cs` (PBR materials `Custom/SZSurface` / `Custom/SZFoliage`, facade UVs per
  real floor height, Grab3D street furniture, cross-billboard trees, bus shelters) and `ShenzhenLook.cs`
  (sky-only reflection probe, 1600 m far clip + fog, shadow caps; restored on map switch).
  Missing textures/shaders fall back to the batch-1 flat look. Building slots are unchanged.

# Batch 3: building models

* `prep_buildings.py` (+ `meshcut.py`, `prep_tevy.py`) turns the Sketchfab CC BY office tower and the
  tevy.dev CC0 "Korean Apartment Tower" into `Assets/Resources/Shenzhen/sz_buildings.bytes` +
  `Tex/sz_bld_*` (sources, licences and fitting rules: `ASSETS.md`; credits:
  `Assets/Resources/Shenzhen/ATTRIBUTION.txt` + 关于 tab).
* Residential towers (`ShenzhenBuilder.PlaceModel`, kind 2): tevy tower cut into 2.95 m floors with a
  ~5.8 m lobby; near model inside 100 m LOD cells within 60 m of the camera, baked far panels beyond.
* Urban-village houses and shop blocks (`ShenzhenVillage.cs`): procedural REAL geometry from the
  `sz_bld_rs` atlas: 6-9 storeys (5.5 m shop floor + 3.0 m floors), recessed windows, burglar bars,
  AC units, balconies, roller shutters, parapet, stair house, water tank. Houses share ~180 variant
  meshes (one renderer per slot inside 100 m LOD cells within 100 m); beyond that a lite version
  (one wall quad per face + window/shop quads) is merged into the far chunks. The shop face turns to
  the most open side of the plot (street, not the 2 m gap to the next house); corner houses get a
  second shop face.
* Office towers: shared podium/crown meshes (near LOD 650 m) + a baked-facade shaft merged into the
  chunks. Colliders stay the slot BoxColliders. Shop ground floors are 5.5 m.
