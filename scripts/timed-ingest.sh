#!/bin/zsh
# Usage: timed-ingest.sh <label> <runs>
# Each run: empty the tile/static_tile/run tables, CHECKPOINT, then ingest data/raw/20261202T0000Z under /usr/bin/time -l.
# Set Ingest__MinLeadHours / Ingest__MaxLeadHours in the environment to override appsettings.json (default: 1..6).
set -e
cd "$(dirname "$0")/.."
export PGPASSWORD=${POSTGRES_PASSWORD:-weather_dev}
export ConnectionStrings__Weather="Host=localhost;Database=weather;Username=weather;Password=$PGPASSWORD"
PSQL=(psql -h localhost -U weather -d weather -X -q -v ON_ERROR_STOP=1)
for i in $(seq 1 $2); do
  $PSQL -c "TRUNCATE tile, static_tile; DELETE FROM ingested_file; DELETE FROM model_run;" -c "CHECKPOINT;"
  log=data/ingest-$1-run$i.log
  /usr/bin/time -l dotnet run --no-build -c Release --project src/Weather.Ingest -- ingest data/raw/20261202T0000Z > $log 2>&1
  wall=$(grep -o 'WallSeconds = [0-9.]*' $log | tail -n 1 | cut -d' ' -f3)
  db=$(grep -o 'DbMsTotal = [0-9]*' $log | tail -n 1 | cut -d' ' -f3)
  freeze=$(grep -o 'FreezeMs = [0-9]*' $log | tail -n 1 | cut -d' ' -f3)
  cpu=$(grep -E '[0-9.]+ real +[0-9.]+ user +[0-9.]+ sys' $log | awk '{printf "%.2fs (user %.2fs, sys %.2fs)", $3+$5, $3, $5}')
  rss=$(grep 'maximum resident set size' $log | awk '{printf "%.2f", $1/1e9}')
  st=$(grep -o 'Status = [a-z]*' $log | tail -n 1 | cut -d' ' -f3)
  echo "$1 run $i: wall ${wall}s, cpu ${cpu}, db sum ${db} ms, freeze ${freeze} ms, peak RSS ${rss} GB, status $st"
done
$PSQL -P pager=off \
  -c "SELECT count(*) tiles, pg_size_pretty(sum(pg_column_size(data))) stored_data FROM tile;" \
  -c "SELECT count(*) static_tiles, pg_size_pretty(coalesce(sum(pg_column_size(data)), 0)) static_data FROM static_tile;" \
  -c "SELECT c.relname, pg_size_pretty(pg_total_relation_size(c.oid)) total FROM pg_class c WHERE (c.relname LIKE 'tile_2%' OR c.relname = 'static_tile') AND c.relkind='r' ORDER BY c.relname;"
