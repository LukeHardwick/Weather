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
    public List<string> UncertainCommits { get; } = [];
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

    internal HashSet<DateOnly> Partitions { get; } = [];

    private readonly Lock _gate = new();

    public int Record(TileWriteResult result, DateOnly? dynamicDay = null)
    {
        lock (_gate)
        {
            if (result.Skipped)
            {
                SkippedFiles++;
            }
            else if (result.Written)
            {
                WrittenFiles++;
                if (dynamicDay is { } day)
                {
                    Partitions.Add(day);
                }
            }
            else
            {
                SupersededFiles++;
            }

            TileBytes += result.Bytes;
            Tiles += result.Tiles;
            FallbackTiles += result.FallbackTiles;
            return WrittenFiles + SupersededFiles;
        }
    }

    public void Uncertain(string file)
    {
        lock (_gate)
        {
            UncertainCommits.Add(file);
            Error = "database";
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
        return ForBand(TileScheme.SplitBands(layout.Range, levels)[0], levels, requested, writerLimit);
    }

    internal static WorkerBudget ForBand(CellRange band, int levels, int requested, int writerLimit)
    {
        const long PixelBufferBudget = 512L * 1024 * 1024;
        var rawBytes = (long)band.Rows * band.Cols * levels * sizeof(float);
        var packedBytes = rawBytes / (TileScheme.Cells * sizeof(float)) * TileCodec.BlockBytes;
        // Allow up to twice each pooled buffer for bucket rounding, plus a full raw fallback.
        var bytesPerWorker = 2 * (rawBytes + packedBytes) + rawBytes;
        var workers = Math.Max(1, (int)(PixelBufferBudget / bytesPerWorker));
        var decoders = Math.Min(workers, requested);
        return new(decoders, Math.Min(decoders, writerLimit));
    }
}
