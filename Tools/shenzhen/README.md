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
