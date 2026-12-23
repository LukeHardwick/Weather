using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using Weather.Core;

namespace Weather.Ingest;

internal sealed record InputScope(bool Subset = false, DateOnly? Day = null, bool Correct = false);
internal sealed record RunPlan(string Dataset, string Coverage, DateTime ReferenceTime,
    ImmutableHashSet<string> Expected, ImmutableArray<MetOfficeFileName> Files, int Discovered = 0);
internal sealed record InputIssue(string Kind, string Detail);
internal sealed class InputException(IEnumerable<InputIssue> issues) : Exception("Input rejected")
{
    public InputIssue[] Issues { get; } = [.. issues.OrderBy(i => i.Kind, StringComparer.Ordinal).ThenBy(i => i.Detail, StringComparer.Ordinal)];
}

internal readonly record struct FileStamp(long Length, DateTime Modified, DateTime Created)
{
    public static FileStamp Read(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null)
        {
            throw new InvalidDataException("Symbolic link inputs are unsupported.");
        }

        return new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
    }

    public void Check(string path)
    {
        if (this != Read(path))
        {
            throw new InputException([new("arriving", path)]);
        }
    }
}

internal sealed record SourceRevision(FileStamp Stamp, string Sha256)
{
    public bool ShouldWrite(string? previous, bool correct, string path)
    {
        if (Sha256 == previous)
        {
            return false;
        }

        if (!correct)
        {
            throw new InputException([new("correction-required", $"{path} changed or lacks a recorded digest. Review before using --correct.")]);
        }

        return true;
    }
}

internal sealed record InputPlan(ImmutableArray<RunPlan> Runs, ImmutableDictionary<string, SourceRevision> Revisions,
    TimeSpan MetadataTime, TimeSpan DigestTime);

internal static class InputPlanner
{
    private static readonly DatasetDefinition Definition = DatasetDefinition.Current;

    internal static ImmutableArray<RunPlan> Plan(IEnumerable<string> paths, IngestOptions options, InputScope scope)
    {
        if (!scope.Subset && (options.Parameters.Count != 0 || (options.MinLeadHours ?? 1) != 1 || (options.MaxLeadHours ?? 6) != 6))
        {
            throw new InputException([new("filters", "Lead and parameter filters require --subset.")]);
        }

        var issues = new List<InputIssue>();
        var selected = new List<MetOfficeFileName>();
        var discovered = new Dictionary<DateTime, int>();
        var cycles = new SortedSet<DateTime>();
        if (scope.Day is DateOnly day)
        {
            if (day == DateOnly.MaxValue)
            {
                throw new InputException([new("unexpected", "Reference day cannot span the next midnight.")]);
            }

            foreach (var hour in Definition.ReferenceHoursUtc)
            {
                cycles.Add(day.ToDateTime(new TimeOnly(hour, 0), DateTimeKind.Utc));
            }
        }

        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith('.') || !name.EndsWith(".nc", StringComparison.Ordinal))
            {
                continue;
            }

            var file = MetOfficeFileName.TryParse(path);
            if (file is null || file.LeadMinutes % 60 != 0 || file.LeadHours > 168 ||
                file.ValidTime.Ticks < TimeSpan.FromMinutes(file.LeadMinutes).Ticks ||
                name != DatasetDefinition.FileName(file.ReferenceTime, file.LeadHours, file.ParameterCode))
            {
                issues.Add(new("unexpected", path));
                continue;
            }

            var reference = file.ReferenceTime;
            if (scope.Day.HasValue && DateOnly.FromDateTime(reference) != scope.Day)
            {
                continue;
            }

            if (reference > DateTime.MaxValue.AddHours(-6) || reference.Minute != 0 || !Definition.ReferenceHoursUtc.Contains(reference.Hour) ||
                !Definition.Parameters.TryGetValue(file.ParameterCode, out var field))
            {
                issues.Add(new("unexpected", path));
                continue;
            }

            cycles.Add(reference);
            discovered[reference] = discovered.GetValueOrDefault(reference) + 1;
            if (field.IsStatic && file.LeadHours != 0)
            {
                issues.Add(new("unexpected", path));
                continue;
            }

            if (scope.Subset)
            {
                if (!IngestFileDiscovery.MatchesSubset(file, options))
                {
                    continue;
                }
            }
            else if (!field.IsStatic && file.LeadHours is 0 or > 6)
            {
                // Longer forecasts and analyses coexist with the operational files in a raw delivery.
                continue;
            }

            if (!field.SupportsLead(file.LeadHours, scope.Subset))
            {
                issues.Add(new("unexpected", path));
                continue;
            }

            selected.Add(file);
        }

        foreach (var duplicate in IngestFileDiscovery.FindDuplicates(selected))
        {
            issues.Add(new("duplicate", string.Join(", ", duplicate.Select(f => f.Path))));
        }

        if (cycles.Count == 0)
        {
            issues.Add(new("missing-cycle", "No reference cycle found."));
        }

        var runs = ImmutableArray.CreateBuilder<RunPlan>();
        foreach (var reference in cycles)
        {
            var files = selected.Where(f => f.ReferenceTime == reference).ToImmutableArray();
            var expected = Definition.Expected(reference);
            if (files.IsEmpty)
            {
                if (!scope.Subset || scope.Day.HasValue)
                {
                    issues.Add(new("missing-cycle", MetOfficeFileName.FormatTime(reference)));
                }

                continue;
            }

            if (!scope.Subset)
            {
                foreach (var missing in expected.Except(files.Select(f => Path.GetFileName(f.Path))))
                {
                    issues.Add(new("missing", missing));
                }
            }

            runs.Add(new(Definition.Dataset, options.Coverage, reference, expected, files, discovered[reference]));
        }

        if (scope.Subset && runs.Count == 0)
        {
            issues.Add(new("missing", "No files match the subset."));
        }

        if (issues.Count > 0)
        {
            throw new InputException(issues);
        }

        return runs.ToImmutable();
    }

    internal static ImmutableArray<RunPlan> SelectForInspection(ImmutableArray<RunPlan> runs, int? sampleFiles)
    {
        if (sampleFiles is not int limit || limit >= runs.Sum(r => r.Files.Length))
        {
            return runs;
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var sample = runs.SelectMany(r => r.Files).Shuffle().Take(limit).ToHashSet();
        return [.. runs.Select(r => r with { Files = [.. r.Files.Where(sample.Contains)] })
            .Where(r => !r.Files.IsEmpty)];
    }

    public static async Task<InputPlan> InspectAsync(string directory, IngestOptions options, InputScope scope,
        int? sampleFiles, CancellationToken ct)
    {
        var complete = Plan(Directory.EnumerateFiles(directory, "*.nc", SearchOption.AllDirectories), options, scope);
        var runs = SelectForInspection(complete, sampleFiles);
        var files = runs.SelectMany(r => r.Files).ToArray();
        var stamps = new ConcurrentDictionary<string, FileStamp>();
        var revisions = new ConcurrentDictionary<string, SourceRevision>();
        var issues = new ConcurrentBag<InputIssue>();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, options.EffectiveConcurrency), CancellationToken = ct };
        var timer = Stopwatch.StartNew();
        await InspectFilesAsync(false);
        var metadata = timer.Elapsed;
        timer.Restart();
        await InspectFilesAsync(true);
        return new(runs, revisions.ToImmutableDictionary(), metadata, timer.Elapsed);

        async Task InspectFilesAsync(bool hash)
        {
            await Parallel.ForEachAsync(files, parallel, async (file, token) =>
            {
                var path = file.Path;
                try
                {
                    var stamp = hash ? stamps[path] : FileStamp.Read(path);
                    if (!hash && stamp.Modified > DateTime.UtcNow.AddSeconds(-1))
                    {
                        // Observe recently delivered files twice before interpreting an incomplete header.
                        await Task.Delay(250, token);
                    }

                    stamp.Check(path);
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        hash ? 256 * 1024 : 4096, hash ? FileOptions.SequentialScan : FileOptions.RandomAccess);
                    if (hash)
                    {
                        var digest = await SHA256.HashDataAsync(stream, token);
                        revisions[path] = new(stamp, Convert.ToHexString(digest));
                    }
                    else
                    {
                        NetCdfContract.Validate(stream, file, Definition.Parameters[file.ParameterCode]);
                        stamps[path] = stamp;
                    }

                    stamp.Check(path);
                }
                catch (InputException ex)
                {
                    issues.Add(ex.Issues[0]);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    issues.Add(new(ex is InvalidDataException ? "invalid" : "unreadable", $"{path}: {ex.Message}"));
                }
            });
            if (!issues.IsEmpty)
            {
                throw new InputException(issues);
            }
        }
    }
}
