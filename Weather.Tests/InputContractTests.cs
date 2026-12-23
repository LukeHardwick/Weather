using Weather.Core;
using Weather.Ingest;

namespace Weather.Tests;

public sealed class InputContractTests
{
    private static readonly DateTime Start = new(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly InputScope Day = new(Day: DateOnly.FromDateTime(Start));
    private static readonly DatasetDefinition Definition = DatasetDefinition.Current;
    private const string Temperature = "temperature_on_pressure_levels";

    [Fact]
    public void DayRequiresExactHourlyAndThreeHourlyKeysAcrossMidnight()
    {
        var files = Enumerable.Range(0, 4).SelectMany(h => Definition.Expected(Start.AddHours(h * 6)));
        var runs = InputPlanner.Plan(files.Reverse(), new(), Day);
        Assert.Equal(4, runs.Length);
        Assert.Equal(1220, runs.Sum(r => r.Files.Length));
        Assert.Equal(Start.AddDays(1), runs[^1].Files.Max(f => f.ValidTime));
        foreach (var run in runs)
        {
            Assert.Equal(305, run.Expected.Count);
            Assert.Equal("height_of_orography", Assert.Single(run.Files, f => f.LeadHours == 0).ParameterCode);
            for (var hour = 1; hour <= 6; hour++)
            {
                var codes = run.Files.Where(f => f.LeadHours == hour).Select(f => f.ParameterCode).ToHashSet();
                Assert.Equal(hour % 3 == 0 ? 52 : 50, codes.Count);
                Assert.Equal(hour % 3 == 0, codes.Contains("wind_gust_at_10m_max-PT03H"));
                Assert.Equal(hour % 3 == 0, codes.Contains("radiation_flux_in_uv_downward_at_surface"));
            }
        }
    }

    [Fact]
    public void SamplingPreservesCompleteExpectationsAndAllIsDeterministic()
    {
        var names = Definition.ReferenceHoursUtc.SelectMany(h => Definition.Expected(Start.AddHours(h))).ToArray();
        var runs = InputPlanner.Plan(names.Reverse(), new(), Day);
        var sample = InputPlanner.SelectForInspection(runs, 40);
        Assert.Equal(40, sample.SelectMany(r => r.Files).Distinct().Count());
        Assert.All(sample, r => Assert.Equal(305, r.Expected.Count));
        var full = InputPlanner.SelectForInspection(runs, null);
        Assert.Equal(1220, full.Sum(r => r.Files.Length));
        Assert.All(full, r => Assert.Equal(r.Expected.Order(StringComparer.Ordinal), r.Files.Select(f => f.Path)));
        Assert.Equal(full, InputPlanner.SelectForInspection(runs, 1221));
        Assert.Throws<ArgumentOutOfRangeException>(() => InputPlanner.SelectForInspection(runs, 0));
    }

    [Fact]
    public async Task SampleStillRejectsIncompleteDirectoryBeforeOpeningFiles()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            File.Create(Path.Combine(directory.FullName, Definition.Expected(Start).First())).Dispose();
            var error = await Assert.ThrowsAsync<InputException>(() => InputPlanner.InspectAsync(directory.FullName,
                new(), new(), 1, TestContext.Current.CancellationToken));
            Assert.Equal(304, error.Issues.Length);
            Assert.All(error.Issues, issue => Assert.Equal("missing", issue.Kind));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void DuplicateCannotHideMissingFieldAndUnknownCodeIsReported()
    {
        var missing = DatasetDefinition.FileName(Start, 6, Temperature);
        var files = Definition.Expected(Start).Where(file => file != missing).ToArray();
        var ex = Assert.Throws<InputException>(() => InputPlanner.Plan(
            [.. files, "copy/" + files[0], DatasetDefinition.FileName(Start, 1, "unknown")], new(), new()));
        Assert.Equal(["duplicate", "missing", "unexpected"], ex.Issues.Select(i => i.Kind));
        Assert.Equal(missing, ex.Issues[1].Detail);
    }

    [Fact]
    public void DayIncludesMissingFirstAndLastCycles()
    {
        var ex = Assert.Throws<InputException>(() => InputPlanner.Plan(Definition.Expected(Start.AddHours(6)), new(), Day));
        Assert.All(ex.Issues, i => Assert.Equal("missing-cycle", i.Kind));
        Assert.Equal(["20261202T0000Z", "20261202T1200Z", "20261202T1800Z"], ex.Issues.Select(i => i.Detail));
    }

    [Fact]
    public void PartialRerunOnlyCompletesWhenDurableKeysCoverTheManifest()
    {
        var name = DatasetDefinition.FileName(Start, 1, Temperature);
        var options = new IngestOptions { Parameters = [Temperature] };
        Assert.Throws<InputException>(() => InputPlanner.Plan([name], options, new()));
        Assert.Throws<InputException>(() => InputPlanner.Plan([name], new(), new()));
        var run = Assert.Single(InputPlanner.Plan([name, "a.nc.part", ".temp.nc"], options, new(Subset: true)));
        Assert.Single(run.Files);
        Assert.Equal("partial", Ingester.DetermineRunStatus(run, [name], 0));
        var previous = run.Expected.Where(file => file != name);
        Assert.Equal("partial", Ingester.DetermineRunStatus(run, previous.Append("other.nc"), 0));
        Assert.Equal("complete", Ingester.DetermineRunStatus(run, previous.Append(name), 0));
        Assert.Equal("failed", Ingester.DetermineRunStatus(run, run.Expected, 1));
    }

    [Fact]
    public void BackfillNeverAddsAnOperationalKey()
    {
        var name = DatasetDefinition.FileName(Start, 8, Temperature);
        var run = Assert.Single(InputPlanner.Plan([name], new() { MinLeadHours = 7, MaxLeadHours = 12 }, new(Subset: true)));
        Assert.DoesNotContain(name, run.Expected.AsEnumerable());
        Assert.Equal("partial", Ingester.DetermineRunStatus(run, [name], 0));
    }

    [Fact]
    public void RejectsInvalidStructureAndDetectsDescriptiveDrift()
    {
        var info = new FieldInfo("temperature", "air_temperature", null, "K", null,
            LevelType.Pressure, [100000, 85000], 1920, 2560);
        NetCdfContract.ValidateField(info);
        var observed = new ObservedField(info, null, false, false);
        Assert.True(observed.Matches(observed with { Info = info with { Levels = [.. info.Levels] } }));
        Assert.False(observed.Matches(observed with { Info = info with { Units = "C" } }));
        Assert.False(observed.Matches(observed with { ScalarHeight = 1.5f }));
        Assert.False(observed.Matches(observed with { FillNaN = true }));
        var registered = new Weather.Data.Parameter
        {
            Code = Temperature, VariableName = "temperature", StandardName = "air_temperature",
            Units = "K", LevelType = "pressure", Levels = [100000, 85000]
        };
        Assert.True(registered.Matches(info));
        Assert.False(registered.Matches(info with { Units = "C" }));
        Assert.False(registered.Matches(info with { Levels = [100000, 80000] }));
        Assert.Throws<InvalidDataException>(() => NetCdfContract.ValidateField(info with { Nx = 2559 }));
        Assert.Throws<InvalidDataException>(() => NetCdfContract.ValidateField(info with { Units = "" }));
        Assert.Throws<InvalidDataException>(() => NetCdfContract.ValidateField(info with { Levels = [85000, 100000] }));
        Assert.Throws<InvalidDataException>(() => NetCdfContract.ValidateAxis([1f, 0f], 2, i => i, "latitude"));
    }

    [Fact]
    public void TruncationIsCaughtBeforeReadingChunks()
    {
        byte[] header = [0x89, 72, 68, 70, 13, 10, 26, 10, 2, 8, 8, .. new byte[17], 100, .. new byte[7]];
        using var stream = new MemoryStream(header);
        var key = MetOfficeFileName.TryParse(DatasetDefinition.FileName(Start, 1, Temperature))!;
        var ex = Assert.Throws<InvalidDataException>(() => NetCdfContract.Validate(stream, key, Definition.Parameters[Temperature]));
        Assert.Contains("truncated", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ChangedOrUnknownDigestRequiresExplicitCorrection()
    {
        var revision = new SourceRevision(default, "current");
        Assert.False(revision.ShouldWrite("current", false, "a.nc"));
        Assert.False(revision.ShouldWrite("current", true, "a.nc"));
        Assert.Throws<InputException>(() => revision.ShouldWrite("previous", false, "a.nc"));
        Assert.Throws<InputException>(() => revision.ShouldWrite(null, false, "a.nc"));
        Assert.True(revision.ShouldWrite("previous", true, "a.nc"));
    }

    [Fact]
    public void ArrivingFileIsDistinctFromUnreadableContent()
    {
        var path = Path.GetTempFileName();
        try
        {
            var stamp = FileStamp.Read(path);
            File.WriteAllText(path, "more");
            var ex = Assert.Throws<InputException>(() => stamp.Check(path));
            Assert.Equal("arriving", Assert.Single(ex.Issues).Kind);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
