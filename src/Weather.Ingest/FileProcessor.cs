using System.Diagnostics;
using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

internal sealed record PendingFile(MetOfficeFileName File, SourceRevision Revision, bool Correct)
{
    public FieldDefinition Definition => DatasetDefinition.Current.Parameters[File.ParameterCode];
}

internal sealed class FileProcessor(TileStore store)
{
    internal async Task<FileMetric> ProcessFileAsync(
        PendingFile item, ModelRun run, CoverageLayout layout, short parameterId,
        SemaphoreSlim dbWriters, Stopwatch dbTime, CancellationToken scheduling, CancellationToken ct)
    {
        var (file, revision, correct) = item;
        var field = item.Definition;
        var target = new TileFileWrite(run.Id, Path.GetFileName(file.Path), revision.Stamp.Length,
            layout.Coverage.Id, parameterId, run.ReferenceTime, revision.Sha256, file.ValidTime, field.IntervalSeconds, correct);
        var bands = layout.Scheme.SplitBands(layout.Range, field.LevelCount);
        var read = new Stopwatch();
        var encode = new Stopwatch();
        revision.Stamp.Check(file.Path);

        // Predecode small forecasts before taking a writer slot. Check terrain ownership before decoding.
        using var prepared = !field.IsStatic && bands.Count == 1 ? await Task.Run(Prepare, scheduling) : null;
        await dbWriters.WaitAsync(scheduling);
        try
        {
            scheduling.ThrowIfCancellationRequested();
            dbTime.Start();
            revision.Stamp.Check(file.Path);
            var result = field.IsStatic
                ? await store.WriteStaticFileAsync(target, StreamBandsAsync, ct)
                : await store.WriteDynamicFileAsync(target, StreamBandsAsync, ct);
            dbTime.Stop();
            var decodeMs = read.ElapsedMilliseconds + encode.ElapsedMilliseconds;
            var dbMs = dbTime.ElapsedMilliseconds - (prepared is null ? decodeMs : 0);
            return new FileMetric((int)read.ElapsedMilliseconds, (int)encode.ElapsedMilliseconds, (int)Math.Max(0, dbMs), result);
        }
        finally
        {
            dbWriters.Release();
        }

        TileBatch Prepare()
        {
            read.Start();
            using var slab = NetCdfFieldReader.ReadSlab(file.Path, layout.Range);
            read.Stop();
            return EncodeBand(slab);
        }

        TileBatch EncodeBand(FieldSlab slab)
        {
            encode.Start();
            var batch = TileBuilder.Build(layout.Scheme, slab.Range, slab);
            encode.Stop();
            return batch;
        }

        async Task StreamBandsAsync(WriteBatchAsync writeBatch, CancellationToken token)
        {
            if (prepared is not null)
            {
                await writeBatch(prepared, token);
                return;
            }

            // Never keep more than one World band alive.
            using var nc = NetCdfFieldReader.Open(file.Path);
            foreach (var band in bands)
            {
                token.ThrowIfCancellationRequested();
                read.Start();
                using var slab = nc.ReadSlab(band);
                read.Stop();
                // Return both buffers after COPY so the continuation can reuse them for its next band.
                using var batch = EncodeBand(slab);
                await writeBatch(batch, token);
            }

            revision.Stamp.Check(file.Path);
        }
    }
}
