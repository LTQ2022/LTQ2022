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
