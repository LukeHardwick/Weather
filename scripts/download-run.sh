#!/usr/bin/env bash
# Downloads one Met Office Global 10km run (lead times 0..MAX_LEAD hours, all parameters) from the
# public AWS Open Data bucket into data/raw/<run>/. Only needed on a machine WITH internet access;
# the ingester itself reads local files only.
#
# Usage: scripts/download-run.sh 20261202T0000Z [MAX_LEAD=24] [PARALLEL=8]
set -euo pipefail
RUN="${1:?run, e.g. 20261202T0000Z}"
MAX_LEAD="${2:-24}"
PARALLEL="${3:-8}"
BASE="https://met-office-atmospheric-model-data.s3.eu-west-2.amazonaws.com"
PREFIX="global-deterministic-10km/${RUN}/"
OUT="$(cd "$(dirname "$0")/.." && pwd)/data/raw/${RUN}"
mkdir -p "$OUT"

# List the run (S3 ListObjectsV2, paginated).
LIST="$OUT/.keys"; : > "$LIST"; TOKEN=""
while :; do
  if [ -z "$TOKEN" ]; then XML=$(curl -sf "$BASE/?list-type=2&prefix=$PREFIX")
  else XML=$(curl -sf -G "$BASE/" --data-urlencode "list-type=2" --data-urlencode "prefix=$PREFIX" --data-urlencode "continuation-token=$TOKEN"); fi
  echo "$XML" | grep -oE '<Key>[^<]*</Key>' | sed 's/<[^>]*>//g' >> "$LIST"
  TOKEN=$(echo "$XML" | grep -o '<NextContinuationToken>[^<]*' | sed 's/<NextContinuationToken>//' || true)
  [ -z "$TOKEN" ] && break
done

# Keep whole-hour lead times up to MAX_LEAD.
grep -E -- "-PT[0-9]{4}H00M-" "$LIST" | awk -v max="$MAX_LEAD" '{ match($0, /PT[0-9]+H/); if (substr($0, RSTART+2, RLENGTH-3)+0 <= max) print }' > "$OUT/.wanted"
echo "$(wc -l < "$OUT/.wanted") files to download into $OUT"

# Download in parallel; skip files already complete (resumable).
export BASE OUT
xargs -P "$PARALLEL" -n 1 bash -c 'f="$OUT/$(basename "$1")"; [ -s "$f" ] && exit 0; curl -sf --retry 5 -o "$f.part" "$BASE/$1" && mv "$f.part" "$f" || echo "FAILED $1"' _ < "$OUT/.wanted"
echo "done: $(ls "$OUT"/*.nc | wc -l) files, $(du -sh "$OUT" | cut -f1)"
