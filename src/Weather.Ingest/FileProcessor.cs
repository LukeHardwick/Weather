using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

internal sealed class FileProcessor(TileStore store)
{
    internal async Task<TileWriteResult> ProcessFileAsync(
        ValidatedFile item, ModelRun run, CoverageLayout layout, short parameterId,
        SemaphoreSlim dbWriters, CancellationToken scheduling, CancellationToken ct)
    {
        var (file, field, revision, fieldInfo, correct) = item;
        var target = new TileFileWrite(run.Id, Path.GetFileName(file.Path), revision.Stamp.Length,
            layout.Coverage.Id, parameterId, run.ReferenceTime, revision.Sha256, file.ValidTime, field.IntervalSeconds, correct);
        var bands = TileScheme.SplitBands(layout.Range, fieldInfo.LevelCount);
        revision.Stamp.Check(file.Path);

        // Predecode small forecasts before taking a writer slot. Check terrain ownership before decoding.
        using var prepared = !field.IsStatic && bands.Count == 1 ? await Task.Run(Prepare, scheduling) : null;
        await dbWriters.WaitAsync(scheduling);
        try
        {
            scheduling.ThrowIfCancellationRequested();
            revision.Stamp.Check(file.Path);
            return field.IsStatic
                ? await store.WriteStaticFileAsync(target, ReadBatches, ct)
                : await store.WriteDynamicFileAsync(target, ReadBatches, ct);
        }
        finally
        {
            dbWriters.Release();
        }

        TileBatch Prepare()
        {
            using var slab = NetCdfFieldReader.ReadSlab(file.Path, layout.Range);
            return TileBuilder.Build(slab);
        }

        IEnumerable<TileBatch> ReadBatches(CancellationToken token)
        {
            if (prepared is not null)
            {
                yield return prepared;
                yield break;
            }

            // Never keep more than one World band alive.
            using var sourceFile = NetCdfFieldReader.Open(file.Path);
            foreach (var band in bands)
            {
                token.ThrowIfCancellationRequested();
                using var slab = sourceFile.ReadSlab(band);
                // Return both buffers after COPY so the continuation can reuse them for its next band.
                using var batch = TileBuilder.Build(slab);
                yield return batch;
            }

            revision.Stamp.Check(file.Path);
        }
    }
}
