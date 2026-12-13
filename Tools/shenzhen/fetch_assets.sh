#!/usr/bin/env bash
# Re-download the raw (free, CC0 / OFL) sources of the 深城 realistic look into the
# folder layout prep_textures.py / prep_props.py / bake_trees.py expect:
#   <raw>/acg/<Id>/<Id>_1K-JPG_<Map>.jpg      ambientCG materials (CC0)
#   <raw>/ph/<id>/<id>_{diff,nor_gl,arm,rough}_1k.jpg   Poly Haven textures (CC0)
#   <raw>/ph_models/<id>/<id>.gltf + .bin + textures/   Poly Haven models (CC0)
#   <raw>/g3d/<name>.glb                       Grab3D urban street kit (CC0)
#   <fonts>/NotoSansSC-Bold.otf                Noto Sans SC (SIL OFL 1.1), sign lettering only
# Usage: Tools/shenzhen/fetch_assets.sh [raw_dir] [fonts_dir]     (DRY=1 prints URLs only)
# Needs: curl, jq, unzip. Then rebuild with:
#   python3 Tools/shenzhen/prep_textures.py <raw> <out> <fonts>/NotoSansSC-Bold.otf
#   python3 Tools/shenzhen/prep_props.py    <raw> <out>
#   python3 Tools/shenzhen/bake_trees.py    <raw> <out>
# and copy <out>/* to Assets/Resources/Shenzhen/Tex (sz_props.bytes -> Assets/Resources/Shenzhen,
# sz_trees_albedo.png -> sz_trees_a.png, sz_trees_pack.png -> sz_trees_p.png; keep the .meta files).
set -euo pipefail
RAW="${1:-/workspace/work/szassets/raw}"
FONTS="${2:-/workspace/work/fonts}"
DRY="${DRY:-0}"
get() { # url dest
  if [ "$DRY" = 1 ]; then echo "GET $1 -> $2"; return; fi
  [ -s "$2" ] && return
  mkdir -p "$(dirname "$2")"
  curl -fsSL --retry 3 -A "Mozilla/5.0 (asset fetch)" -o "$2" "$1"
}

# ---- ambientCG (CC0): 1K JPG zips
acg() {
  local id=$1 zip="$RAW/acg/$1/$1_1K-JPG.zip"
  get "https://ambientcg.com/get?file=${id}_1K-JPG.zip" "$zip"
  [ "$DRY" = 1 ] || { unzip -oq "$zip" -d "$RAW/acg/$id"; rm -f "$zip"; }
}
for id in Asphalt031 Concrete031 Concrete034 TactilePaving001 Grass004 \
          Facade006 Facade021A Facade022A Facade023A Facade024A Facade025B; do acg "$id"; done

# ---- Poly Haven textures (CC0): diffuse, GL normal, ARM, roughness at 1k
ph_tex() {
  local id=$1 j; j=$(curl -fsSL "https://api.polyhaven.com/files/$id")
  for m in Diffuse nor_gl arm Rough; do
    local u; u=$(jq -r ".\"$m\"[\"1k\"].jpg.url // empty" <<<"$j")
    [ -n "$u" ] && get "$u" "$RAW/ph/$id/$(basename "$u")"
  done
}
for id in concrete_pavement square_concrete_pavers concrete_floor_01 painted_concrete \
          beige_wall_001 rectangular_facade_tiles asphalt_04; do ph_tex "$id"; done

# ---- Poly Haven models (CC0): glTF + 1k JPG textures
ph_model() {
  local id=$1 j d="$RAW/ph_models/$1"; j=$(curl -fsSL "https://api.polyhaven.com/files/$id")
  get "$(jq -r '.gltf["1k"].gltf.url' <<<"$j")" "$d/$id.gltf"
  jq -r '.gltf["1k"].gltf.include|to_entries[]|"\(.key) \(.value.url)"' <<<"$j" |
    while read -r rel url; do get "$url" "$d/$rel"; done
}
for id in jacaranda_tree island_tree_02 rollershutter_door; do ph_model "$id"; done

# ---- Grab3D urban street kit (CC0): GLB
for s in street-light traffic-light bus-stop-shelter bollard; do
  get "https://grab3d.com/dl/$s/$s.glb" "$RAW/g3d/$s.glb"
done

# ---- Noto Sans SC Bold (SIL OFL 1.1) for the shop sign lettering baked into sz_store*
get "https://github.com/notofonts/noto-cjk/raw/main/Sans/SubsetOTF/SC/NotoSansSC-Bold.otf" "$FONTS/NotoSansSC-Bold.otf"

echo "raw sources in $RAW"
