#!/bin/bash
# Renders everything the app ships in wwwroot/img from the masters in docs/brand.
# Needs: brew install librsvg imagemagick pngquant
set -euo pipefail
cd "$(dirname "$0")/../../.."
SVG=docs/brand/svg
CAT=docs/brand/mascot
OUT=Boxy.Web/wwwroot/img
TMP="$(mktemp -d)"; trap 'rm -rf "$TMP"' EXIT

cp "$SVG"/boxy-{mark,logo,logo-on-dark,logo-mono}.svg "$OUT/"

# Background out by flood fill, not by colour, so the white in the eyes stays. Extra seeds are for
# white areas the outline closes off (between the legs and the tail). Eroding takes the pale rim off.
cut() { # in out width seeds...
  local in=$1 out=$2 w=$3; shift 3
  local draw=(-draw "alpha 0,0 floodfill")
  for s in "$@"; do draw+=(-draw "alpha $s floodfill"); done
  magick "$in" -alpha set -fuzz 12% -fill none "${draw[@]}" \
    -channel A -morphology Erode Disk:1.5 +channel -trim +repage -resize "${w}x" "$out"
}
cut "$CAT/sitting.png"  "$OUT/boxy-cat-sitting.png" 360 455,735 490,829
cut "$CAT/chasing.png"  "$OUT/boxy-cat-chasing.png" 800 380,800 560,920

# The peeking cat's eye highlights are drawn by the page, so they can move.
magick "$CAT/peeking.png" -fill '#151B26' -draw "circle 371,575 371,591" -draw "circle 593,619 593,635" "$TMP/peek.png"
cut "$TMP/peek.png" "$OUT/boxy-cat-peeking.png" 560

rsvg-convert -w 180 "$SVG/boxy-app-icon.svg" -o "$OUT/apple-touch-icon.png"
rsvg-convert -w 96 "$SVG/boxy-mark.svg" -o "$OUT/favicon.png"

magick "$CAT/sitting.png" -alpha set -fuzz 12% -fill none -draw "alpha 0,0 floodfill" -draw "alpha 455,735 floodfill" \
  -draw "alpha 490,829 floodfill" -channel A -morphology Erode Disk:1.5 +channel -trim +repage docs/logo.png

rsvg-convert -h 150 "$SVG/boxy-logo.svg" -o "$TMP/logo.png"
magick -size 1200x630 xc:white \
  "$TMP/logo.png" -gravity West -geometry +80+0 -composite \
  \( "$OUT/boxy-cat-chasing.png" -resize 500x \) -gravity East -geometry +50+0 -composite \
  "$OUT/og-default.png"

for f in "$OUT"/*.png; do
  pngquant --quality=85-100 --skip-if-larger --force --ext .png "$f" || true
done
