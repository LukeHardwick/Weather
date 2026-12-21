#!/bin/sh
# Run after a Release build. Only the benchmark creates and selects its disposable schema.
set -eu
cd "$(dirname "$0")/.."
exec dotnet benchmarks/Weather.ReadBenchmarks/bin/Release/net10.0/Weather.ReadBenchmarks.dll --ingest
