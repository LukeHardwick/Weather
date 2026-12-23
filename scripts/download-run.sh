#!/usr/bin/env bash
# Download one Met Office Global 10km run. curl inherits https_proxy from the shell.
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
echo "[$RUN] Listing AWS files for leads 0–$MAX_LEAD hours..."
LIST="$OUT/.keys"
: > "$LIST"
TOKEN=""
page=0
while :; do
  args=(--data-urlencode "list-type=2" --data-urlencode "prefix=$PREFIX")
  if [ -n "$TOKEN" ]; then
    args+=(--data-urlencode "continuation-token=$TOKEN")
  fi
  XML=$(curl -sSf --connect-timeout 30 --max-time 120 --retry 2 -G "$BASE/" "${args[@]}")
  if [[ "$XML" != *'<Key>'* ]]; then
    echo "[$RUN] No files found on AWS listing page $((page + 1)). Check the run date and availability." >&2
    exit 1
  fi
  echo "$XML" | grep -oE '<Key>[^<]*</Key>' | sed 's/<[^>]*>//g' >> "$LIST"
  page=$((page + 1))
  echo "[$RUN] Listed page $page ($(wc -l < "$LIST" | tr -d ' ') files so far)"
  TOKEN=$(echo "$XML" | grep -o '<NextContinuationToken>[^<]*' | sed 's/<NextContinuationToken>//' || true)
  [ -z "$TOKEN" ] && break
done

awk -v max="$MAX_LEAD" 'match($0, /-PT[0-9]{4}H00M-/) && substr($0, RSTART+3, 4)+0 <= max' "$LIST" > "$OUT/.wanted"
total=$(wc -l < "$OUT/.wanted" | tr -d ' ')
if [ "$total" -eq 0 ]; then
  echo "[$RUN] No files matched the requested lead hours." >&2
  exit 1
fi
echo "[$RUN] $total files selected, up to $PARALLEL parallel downloads into $OUT"

# Workers emit one short status per file. Only the reader updates the counters.
export BASE OUT
xargs -P "$PARALLEL" -n 1 bash -c '
  f="$OUT/${1##*/}"
  if [ -s "$f" ]; then
    echo skipped
  elif curl -sSf --connect-timeout 30 --retry 5 -o "$f.part" "$BASE/$1" && mv "$f.part" "$f"; then
    echo downloaded
  else
    echo "FAILED $1" >&2
    echo failed
  fi
' _ < "$OUT/.wanted" | (
  downloaded=0 skipped=0 failed=0 processed=0
  while read -r status; do
    case "$status" in
      downloaded) downloaded=$((downloaded + 1)) ;;
      skipped) skipped=$((skipped + 1)) ;;
      failed) failed=$((failed + 1)) ;;
    esac
    processed=$((processed + 1))
    if (( processed == 1 || processed % 10 == 0 || processed == total )) || [ "$status" = failed ]; then
      printf '[%s] %d/%d processed (%d%%) | %d downloaded, %d skipped, %d failed\n' \
        "$RUN" "$processed" "$total" "$((100 * processed / total))" "$downloaded" "$skipped" "$failed"
    fi
  done
  if (( downloaded + skipped != total )); then
    echo "[$RUN] Incomplete. Rerun to retry missing files." >&2
    exit 1
  fi
)
echo "[$RUN] Complete. Folder size $(du -sh "$OUT" | cut -f1)"
