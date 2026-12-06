#!/bin/zsh
# Usage: timed-ingest.sh <label> <runs> [extra ingest args...]
# Each run: empty the tile/run tables, CHECKPOINT, then a full-day MissionLand ingest under /usr/bin/time -l.
set -e
cd "$(dirname "$0")/.."
export PGPASSWORD=${POSTGRES_PASSWORD:-weather_dev}
export ConnectionStrings__Weather="Host=localhost;Database=weather;Username=weather;Password=$PGPASSWORD"
PSQL=(psql -h localhost -U weather -d weather -X -q -v ON_ERROR_STOP=1)
for i in $(seq 1 $2); do
  $PSQL -c "TRUNCATE tile; DELETE FROM ingested_file; DELETE FROM model_run;" -c "CHECKPOINT;"
  log=data/ingest-$1-run$i.log
  /usr/bin/time -l dotnet run --no-build -c Release --project src/Weather.Ingest -- ingest data/raw/20261202T0000Z "${@:3}" > $log 2>&1
  wall=$(grep -o 'WallSeconds = [0-9.]*' $log | cut -d' ' -f3)
  db=$(grep -o 'DbMsTotal = [0-9]*' $log | cut -d' ' -f3)
  freeze=$(grep -o 'FreezeMs = [0-9]*' $log | cut -d' ' -f3)
  cpu=$(grep -E '[0-9.]+ real +[0-9.]+ user +[0-9.]+ sys' $log | awk '{printf "%.2fs (user %.2fs, sys %.2fs)", $3+$5, $3, $5}')
  rss=$(grep 'maximum resident set size' $log | awk '{printf "%.2f", $1/1e9}')
  st=$(grep -o 'Status = [a-z]*' $log | cut -d' ' -f3)
  echo "$1 run $i: wall ${wall}s, cpu ${cpu}, db sum ${db} ms, freeze ${freeze} ms, peak RSS ${rss} GB, status $st"
done
$PSQL -P pager=off -c "SELECT count(*) tiles, pg_size_pretty(sum(pg_column_size(data))) stored_data FROM tile;" \
  -c "SELECT c.relname, pg_size_pretty(pg_total_relation_size(c.oid)) total FROM pg_class c WHERE c.relname LIKE 'tile_2%' AND c.relkind='r';"
