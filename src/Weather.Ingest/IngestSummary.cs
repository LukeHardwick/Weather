using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

internal sealed class IngestSummary(RunPlan run, long sourceBytes, int concurrency, int writers)
{
    public string Run { get; } = MetOfficeFileName.FormatTime(run.ReferenceTime);
    public string Coverage { get; } = run.Coverage;
    public int Concurrency { get; } = concurrency;
    public int Writers { get; } = writers;
    public int DiscoveredFiles { get; } = run.Discovered;
    public int ExpectedFiles { get; } = run.Expected.Count;
    public int Files { get; } = run.Files.Length;
    public int SkippedFiles { get; set; }
    public int WrittenFiles { get; private set; }
    public int SupersededFiles { get; private set; }
    public int FailedFiles { get; private set; }
    public int UnfinishedFiles => Files - SkippedFiles - WrittenFiles - SupersededFiles - FailedFiles;
    public int Retries { get; private set; }
    public long SourceBytes { get; } = sourceBytes;
    public long TileBytes { get; private set; }
    public int Tiles { get; private set; }
    public int FallbackTiles { get; private set; }
    public int PackedTiles => Tiles - FallbackTiles;
    public double WallSeconds { get; set; }
    public long FreezeMs { get; set; }
    public List<string> MaintenanceFailures { get; } = [];
    public string Status { get; set; } = "unknown";
    public string? Error { get; set; }

    internal System.Collections.Concurrent.ConcurrentDictionary<string, byte> Partitions { get; } = new(StringComparer.Ordinal);

    private readonly Lock _gate = new();

    public int Record(TileWriteResult result)
    {
        lock (_gate)
        {
            if (result.Written)
            {
                WrittenFiles++;
            }
            else
            {
                SupersededFiles++;
            }

            TileBytes += result.Bytes;
            Tiles += result.Tiles;
            FallbackTiles += result.FallbackTiles;
            Retries += result.Retries;
            return WrittenFiles + SupersededFiles;
        }
    }

    public void Fail(bool database)
    {
        lock (_gate)
        {
            FailedFiles++;
            Error = database ? "database" : Error ?? "file";
        }
    }
}

internal readonly record struct WorkerBudget(int Decoders, int Writers)
{
    public static WorkerBudget For(CoverageLayout layout, int levels, int requested, int writerLimit)
    {
        return ForBand(layout.Scheme.SplitBands(layout.Range, levels)[0], levels, requested, writerLimit);
    }

    internal static WorkerBudget ForBand(CellRange band, int levels, int requested, int writerLimit)
    {
        // Budget live pixel buffers, including ArrayPool rounding and an all-raw fallback.
        var bytes = (long)band.Rows * band.Cols * levels * sizeof(float);
        var packed = bytes / 4096 * TileCodec.BlockBytes;
        var workers = Math.Max(1, (int)((512L << 20) / (3 * bytes + 2 * packed)));
        var decoders = Math.Min(workers, requested);
        return new(decoders, Math.Min(decoders, writerLimit));
    }
}
