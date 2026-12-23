using Weather.Core;
using Weather.Ingest;

namespace Weather.Tests;

public sealed class InputContractTests
{
    private static readonly DateTime Start = new(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly InputScope Day = new(Day: DateOnly.FromDateTime(Start));
    private static readonly DatasetDefinition Definition = DatasetDefinition.Current;
    private const string Temperature = "temperature_on_pressure_levels";

    [Test]
    public void DayRequiresExactHourlyAndThreeHourlyKeysAcrossMidnight()
    {
        var files = Enumerable.Range(0, 4).SelectMany(h => Definition.Expected(Start.AddHours(h * 6)));
        var runs = InputPlanner.Plan(files.Reverse(), new(), Day);
        Assert.That(runs.Length, Is.EqualTo(4));
        Assert.That(runs.Sum(r => r.Files.Length), Is.EqualTo(1220));
        Assert.That(runs[^1].Files.Max(f => f.ValidTime), Is.EqualTo(Start.AddDays(1)));
        foreach (var run in runs)
        {
            Assert.That(run.Expected.Count, Is.EqualTo(305));
            Assert.That(run.Files.Single(f => f.LeadHours == 0).ParameterCode, Is.EqualTo("height_of_orography"));
            for (var hour = 1; hour <= 6; hour++)
            {
                var codes = run.Files.Where(f => f.LeadHours == hour).Select(f => f.ParameterCode).ToHashSet();
                Assert.That(codes.Count, Is.EqualTo(hour % 3 == 0 ? 52 : 50));
                Assert.That(codes.Contains("wind_gust_at_10m_max-PT03H"), Is.EqualTo(hour % 3 == 0));
                Assert.That(codes.Contains("radiation_flux_in_uv_downward_at_surface"), Is.EqualTo(hour % 3 == 0));
            }
        }
    }

    [Test]
    public void SamplingPreservesCompleteExpectationsAndAllIsDeterministic()
    {
        var names = Definition.ReferenceHoursUtc.SelectMany(h => Definition.Expected(Start.AddHours(h))).ToArray();
        var runs = InputPlanner.Plan(names.Reverse(), new(), Day);
        var sample = InputPlanner.SelectForInspection(runs, 40);
        Assert.That(sample.SelectMany(r => r.Files).Distinct().Count(), Is.EqualTo(40));
        Assert.That(sample.Select(r => r.Expected.Count), Is.All.EqualTo(305));

        var full = InputPlanner.SelectForInspection(runs, null);
        Assert.That(full.Sum(r => r.Files.Length), Is.EqualTo(1220));
        foreach (var r in full)
        {
            Assert.That(r.Files.Select(f => f.Path), Is.EqualTo(r.Expected.Order(StringComparer.Ordinal)));
        }
        Assert.That(InputPlanner.SelectForInspection(runs, 1221), Is.EqualTo(full));
        Assert.Throws<ArgumentOutOfRangeException>(() => InputPlanner.SelectForInspection(runs, 0));
    }

    [Test]
    public async Task SampleStillRejectsIncompleteDirectoryBeforeOpeningFiles()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            File.Create(Path.Combine(directory.FullName, Definition.Expected(Start).First())).Dispose();
            var error = (await Assert.ThrowsAsync<InputException>(() => InputPlanner.InspectAsync(directory.FullName,
                new(), new(), 1, TestContext.CurrentContext.CancellationToken)))!;
            Assert.That(error.Issues.Length, Is.EqualTo(304));
            Assert.That(error.Issues.Select(i => i.Kind), Is.All.EqualTo("missing"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public void DuplicateCannotHideMissingFieldAndUnknownCodeIsReported()
    {
        var missing = DatasetDefinition.FileName(Start, 6, Temperature);
        var files = Definition.Expected(Start).Where(file => file != missing).ToArray();
        var ex = Assert.Throws<InputException>(() => InputPlanner.Plan(
            [.. files, "copy/" + files[0], DatasetDefinition.FileName(Start, 1, "unknown")], new(), new()))!;
        Assert.That(ex.Issues.Select(i => i.Kind), Is.EqualTo<string[]>(["duplicate", "missing", "unexpected"]));
        Assert.That(ex.Issues[1].Detail, Is.EqualTo(missing));
    }

    [Test]
    public void DayIncludesMissingFirstAndLastCycles()
    {
        var ex = Assert.Throws<InputException>(() => InputPlanner.Plan(Definition.Expected(Start.AddHours(6)), new(), Day))!;
        Assert.That(ex.Issues.Select(i => i.Kind), Is.All.EqualTo("missing-cycle"));
        Assert.That(ex.Issues.Select(i => i.Detail), Is.EqualTo<string[]>(["20261202T0000Z", "20261202T1200Z", "20261202T1800Z"]));
    }

    [Test]
    public void PartialRerunOnlyCompletesWhenDurableKeysCoverTheManifest()
    {
        var name = DatasetDefinition.FileName(Start, 1, Temperature);
        var options = new IngestOptions { Parameters = [Temperature] };
        Assert.Throws<InputException>(() => InputPlanner.Plan([name], options, new()));
        Assert.Throws<InputException>(() => InputPlanner.Plan([name], new(), new()));
        var run = InputPlanner.Plan([name, "a.nc.part", ".temp.nc"], options, new(Subset: true)).Single();
        Assert.That(run.Files, Has.Exactly(1).Items);
        Assert.That(Ingester.DetermineRunStatus(run, [name], 0), Is.EqualTo("partial"));
        var previous = run.Expected.Where(file => file != name);
        Assert.That(Ingester.DetermineRunStatus(run, previous.Append("other.nc"), 0), Is.EqualTo("partial"));
        Assert.That(Ingester.DetermineRunStatus(run, previous.Append(name), 0), Is.EqualTo("complete"));
        Assert.That(Ingester.DetermineRunStatus(run, run.Expected, 1), Is.EqualTo("failed"));
    }

    [Test]
    public void BackfillNeverAddsAnOperationalKey()
    {
        var name = DatasetDefinition.FileName(Start, 8, Temperature);
        var run = InputPlanner.Plan([name], new() { MinLeadHours = 7, MaxLeadHours = 12 }, new(Subset: true)).Single();
        Assert.That(run.Expected, Does.Not.Contain(name));
        Assert.That(Ingester.DetermineRunStatus(run, [name], 0), Is.EqualTo("partial"));
    }

    [Test]
    public void RejectsInvalidStructureAndDetectsDescriptiveDrift()
    {
        var info = new FieldInfo("temperature", "air_temperature", null, "K", null,
            LevelType.Pressure, [100000, 85000], 1920, 2560);
        NetCdfContract.ValidateField(info);
        var observed = new ObservedField(info, null, false, false);
        Assert.That(observed.Matches(observed with { Info = info with { Levels = [.. info.Levels] } }), Is.True);
        Assert.That(observed.Matches(observed with { Info = info with { Units = "C" } }), Is.False);
        Assert.That(observed.Matches(observed with { ScalarHeight = 1.5f }), Is.False);
        Assert.That(observed.Matches(observed with { FillNaN = true }), Is.False);
        var registered = new Weather.Data.Parameter
        {
            Code = Temperature, VariableName = "temperature", StandardName = "air_temperature",
            Units = "K", LevelType = "pressure", Levels = [100000, 85000]
        };
        Assert.That(registered.Matches(info), Is.True);
        Assert.That(registered.Matches(info with { Units = "C" }), Is.False);
        Assert.That(registered.Matches(info with { Levels = [100000, 80000] }), Is.False);
        Assert.Throws<InvalidDataException>(() => NetCdfContract.ValidateField(info with { Nx = 2559 }));
        Assert.Throws<InvalidDataException>(() => NetCdfContract.ValidateField(info with { Units = "" }));
        Assert.Throws<InvalidDataException>(() => NetCdfContract.ValidateField(info with { Levels = [85000, 100000] }));
        Assert.Throws<InvalidDataException>(() => NetCdfContract.ValidateAxis([1f, 0f], 2, i => i, "latitude"));
    }

    [Test]
    public void TruncationIsCaughtBeforeReadingChunks()
    {
        byte[] header = [0x89, 72, 68, 70, 13, 10, 26, 10, 2, 8, 8, .. new byte[17], 100, .. new byte[7]];
        using var stream = new MemoryStream(header);
        var key = MetOfficeFileName.TryParse(DatasetDefinition.FileName(Start, 1, Temperature))!;
        var ex = Assert.Throws<InvalidDataException>(() => NetCdfContract.Validate(stream, key, Definition.Parameters[Temperature]))!;
        Assert.That(ex.Message, Does.Contain("truncated"));
    }

    [Test]
    public void ChangedOrUnknownDigestRequiresExplicitCorrection()
    {
        var revision = new SourceRevision(default, "current");
        Assert.That(revision.ShouldWrite("current", false, "a.nc"), Is.False);
        Assert.That(revision.ShouldWrite("current", true, "a.nc"), Is.False);
        Assert.Throws<InputException>(() => revision.ShouldWrite("previous", false, "a.nc"));
        Assert.Throws<InputException>(() => revision.ShouldWrite(null, false, "a.nc"));
        Assert.That(revision.ShouldWrite("previous", true, "a.nc"), Is.True);
    }

    [Test]
    public void ArrivingFileIsDistinctFromUnreadableContent()
    {
        var path = Path.GetTempFileName();
        try
        {
            var stamp = FileStamp.Read(path);
            File.WriteAllText(path, "more");
            var ex = Assert.Throws<InputException>(() => stamp.Check(path))!;
            Assert.That(ex.Issues.Single().Kind, Is.EqualTo("arriving"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
