using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

internal sealed record PendingFile(MetOfficeFileName File, SourceRevision Revision)
{
    public FieldDefinition Definition => DatasetDefinition.Current.Parameters[File.ParameterCode];
}

internal sealed class FileProcessor(TileStore store)
{
    internal async Task<TileWriteResult> ProcessFileAsync(
        PendingFile item, ModelRun run, CoverageLayout layout, short parameterId,
        SemaphoreSlim dbWriters, CancellationToken ct)
    {
        var (file, revision) = item;
        var field = item.Definition;
        var target = new TileFileWrite(run.Id, Path.GetFileName(file.Path), revision.Stamp.Length,
            layout.Coverage.Id, parameterId, run.ReferenceTime, revision.Sha256, file.ValidTime, field.IntervalSeconds);
        var bands = layout.Scheme.SplitBands(layout.Range, field.LevelCount);
        revision.Stamp.Check(file.Path);

        // Predecode small forecasts before taking a writer slot. Check terrain ownership before decoding.
        using var prepared = !field.IsStatic && bands.Count == 1 ? await Task.Run(Prepare, ct) : null;
        await dbWriters.WaitAsync(ct);
        try
        {
            revision.Stamp.Check(file.Path);
            return field.IsStatic
                ? await store.WriteStaticFileAsync(target, StreamBandsAsync, ct)
                : await store.WriteDynamicFileAsync(target, StreamBandsAsync, ct);
        }
        finally
        {
            dbWriters.Release();
        }

        TileBatch Prepare()
        {
            using var slab = NetCdfFieldReader.ReadSlab(file.Path, layout.Range);
            return TileBuilder.Build(layout.Scheme, slab.Range, slab);
        }

        async Task StreamBandsAsync(WriteBatchAsync writeBatch, CancellationToken token)
        {
            if (prepared is not null)
            {
                await writeBatch(prepared, token);
                return;
            }

            // Reopen on each attempt. Never keep more than one World band alive.
            using var nc = NetCdfFieldReader.Open(file.Path);
            foreach (var band in bands)
            {
                token.ThrowIfCancellationRequested();
                using var slab = nc.ReadSlab(band);
                // Return both buffers after COPY so the continuation can reuse them for its next band.
                using var batch = TileBuilder.Build(layout.Scheme, slab.Range, slab);
                await writeBatch(batch, token);
            }

            revision.Stamp.Check(file.Path);
        }
    }
}
