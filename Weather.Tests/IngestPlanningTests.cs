using System.ComponentModel.DataAnnotations;
using Npgsql;
using Weather.Core;
using Weather.Data;
using Weather.Ingest;

namespace Weather.Tests;

public class IngestPlanningTests
{
    private static MetOfficeFileName File(string dir, string param, int leadHours, int leadMinutes = 0, int runHour = 0)
    {
        var reference = new DateTime(2026, 12, 2, runHour, 0, 0, DateTimeKind.Utc);
        var valid = reference.AddHours(leadHours).AddMinutes(leadMinutes);
        return MetOfficeFileName.TryParse(
            $"{dir}/{MetOfficeFileName.FormatTime(valid)}-PT{leadHours:D4}H{leadMinutes:D2}M-{param}.nc")!;
    }

    [Test]
    public void FindDuplicates_DetectsCopiesInSubfolders_AndIgnoresOtherRuns()
    {
        var files = new[]
        {
            File("/in", "temperature_at_screen_level", 0, runHour: 0),
            File("/in/retry", "temperature_at_screen_level", 0, runHour: 0),
            File("/in", "temperature_at_screen_level", 0, runHour: 6),
            File("/in", "wind_speed_at_10m", 1, leadMinutes: 0),
            File("/in/alt", "wind_speed_at_10m", 0, leadMinutes: 60),
        };

        var duplicates = IngestFileDiscovery.FindDuplicates(files);

        Assert.That(duplicates.Count, Is.EqualTo(2));
        Assert.That(duplicates[0].Select(f => f.Path), Is.EqualTo<string[]>(
        [
            "/in/20261202T0000Z-PT0000H00M-temperature_at_screen_level.nc",
            "/in/retry/20261202T0000Z-PT0000H00M-temperature_at_screen_level.nc",
        ]));
    }

    [Test]
    public void FilterFiles_AppliesMinMaxLeadAndParameterCodes_WithOrographyCarveout()
    {
        var files = new[]
        {
            File("/in", "height_of_orography", 0),
            File("/in", "temperature_at_screen_level", 0),
            File("/in", "temperature_at_screen_level", 1),
            File("/in", "temperature_at_screen_level", 6),
            File("/in", "temperature_at_screen_level", 6, leadMinutes: 30),
            File("/in", "temperature_at_screen_level", 7),
            File("/in", "precipitation_accumulation-PT01H", 1),
            File("/in", "precipitation_accumulation-PT01H", 6),
        };
        var options = new IngestOptions
        {
            MinLeadHours = 1,
            MaxLeadHours = 6,
        };

        var filtered = files.Where(f => IngestFileDiscovery.MatchesSubset(f, options)).ToList();

        Assert.That(filtered.Select(f => (f.ParameterCode, f.LeadMinutes)),
            Is.EqualTo(new[]
            {
                ("height_of_orography", 0),
                ("temperature_at_screen_level", 60),
                ("temperature_at_screen_level", 360),
                ("precipitation_accumulation-PT01H", 60),
                ("precipitation_accumulation-PT01H", 360),
            }));
    }

    [Test]
    public void FilterFiles_ExplicitParametersList_DoesNotForceStaticOrography()
    {
        var files = new[]
        {
            File("/in", "height_of_orography", 0),
            File("/in", "temperature_at_screen_level", 6),
            File("/in", "wind_speed_at_10m", 6),
            File("/in", "rainfall_rate", 6),
        };
        var options = new IngestOptions
        {
            MinLeadHours = 1,
            MaxLeadHours = 6,
            Parameters = ["temperature_at_screen_level", "wind_speed_at_10m"],
        };

        var filtered = files.Where(f => IngestFileDiscovery.MatchesSubset(f, options)).ToList();

        Assert.That(filtered.Select(f => f.ParameterCode), Is.EqualTo<string[]>(["temperature_at_screen_level", "wind_speed_at_10m"]));
    }

    [Test]
    public void IngestOptions_RejectsMinLeadGreaterThanMaxLead()
    {
        var invalid = new IngestOptions { MinLeadHours = 7, MaxLeadHours = 6 };
        var results = new List<ValidationResult>();
        Assert.That(Validator.TryValidateObject(invalid, new ValidationContext(invalid), results, validateAllProperties: true), Is.False);

        var valid = new IngestOptions { MinLeadHours = 1, MaxLeadHours = 6 };
        results.Clear();
        Assert.That(Validator.TryValidateObject(valid, new ValidationContext(valid), results, validateAllProperties: true), Is.True);
    }

    [Test]
    public void WithDefaultCommandTimeout_SetsDefault_WithoutOverridingExplicitValue()
    {
        var defaulted = new NpgsqlConnectionStringBuilder(
            WeatherConfiguration.WithDefaultCommandTimeout("Host=localhost;Database=weather"));
        Assert.That(defaulted.CommandTimeout, Is.EqualTo(WeatherConfiguration.DefaultCommandTimeoutSeconds));

        var zeroOverride = new NpgsqlConnectionStringBuilder(
            WeatherConfiguration.WithDefaultCommandTimeout("Host=localhost;Database=weather;Command Timeout=0"));
        Assert.That(zeroOverride.CommandTimeout, Is.EqualTo(0));

        var synonymOverride = new NpgsqlConnectionStringBuilder(
            WeatherConfiguration.WithDefaultCommandTimeout("Host=localhost;Database=weather;CommandTimeout=60"));
        Assert.That(synonymOverride.CommandTimeout, Is.EqualTo(60));

        var explicitDefaultOverride = new NpgsqlConnectionStringBuilder(
            WeatherConfiguration.WithDefaultCommandTimeout("Host=localhost;Database=weather;Command Timeout=30"));
        Assert.That(explicitDefaultOverride.CommandTimeout, Is.EqualTo(30));
    }

    [Test]
    public void PartitionNameFor_FormatsUtcDateMatchingDatabaseFunction()
    {
        Assert.That(TileStore.PartitionNameFor(new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc)), Is.EqualTo("tile_20261202"));
        Assert.That(TileStore.PartitionNameFor(new DateTime(2026, 12, 2, 18, 30, 0, DateTimeKind.Utc)), Is.EqualTo("tile_20261202"));
        Assert.That(TileStore.PartitionNameFor(new DateTime(2026, 12, 2, 6, 0, 0, DateTimeKind.Unspecified)), Is.EqualTo("tile_20261202"));

        var local = new DateTime(2026, 12, 2, 23, 30, 0, DateTimeKind.Local);
        Assert.That(TileStore.PartitionNameFor(local), Is.EqualTo($"tile_{local.ToUniversalTime():yyyyMMdd}"));
    }

    [Test]
    public void IngestOptions_FreezeAfterLoadDefaultsToTrue()
    {
        Assert.That(new IngestOptions().FreezeAfterLoad, Is.True);
    }

    [Test]
    public void SplitBands_KeepsSmallCoveragesSingleBand_AndSplitsWorldPressureInto128RowBands()
    {
        var missionLand = new CellRange(1120, 1439, 800, 1055); // 320x256
        var world = new CellRange(0, 1919, 0, 2559); // 1920x2560

        Assert.That(TileScheme.SplitBands(missionLand, levelCount: 37), Has.Exactly(1).Items);
        Assert.That(TileScheme.SplitBands(world, levelCount: 1), Has.Exactly(1).Items);

        var worldPressure = TileScheme.SplitBands(world, levelCount: 37);
        Assert.That(worldPressure.Count, Is.EqualTo(15)); // 1920 / 128 = 15 exact bands
        foreach (var b in worldPressure)
        {
            Assert.That(b.Rows, Is.EqualTo(128));
            Assert.That(b.Cols, Is.EqualTo(2560));
        }
        Assert.That(worldPressure[0].I0, Is.EqualTo(0));
        Assert.That(worldPressure[^1].I1, Is.EqualTo(1919));
        for (var i = 1; i < worldPressure.Count; i++)
        {
            Assert.That(worldPressure[i].I0, Is.EqualTo(worldPressure[i - 1].I1 + 1));
        }
    }

    [Test]
    public void WorkerBudgetBoundsWorldBandsAndReservesTheCoverageConnection()
    {
        var world = new CellRange(0, 1919, 0, 2559);
        var band = TileScheme.SplitBands(world, 20)[0];
        var budget = WorkerBudget.ForBand(band, 20, 256, 4);
        Assert.That(budget.Decoders, Is.InRange(1, 3));
        Assert.That(budget.Writers, Is.EqualTo(budget.Decoders));
        using var source = NpgsqlDataSource.Create("Host=localhost;Maximum Pool Size=3");
        var mission = WorkerBudget.ForBand(new CellRange(0, 319, 0, 255), 20, 10, new TileStore(source).WriterLimit);
        Assert.That(mission, Is.EqualTo(new WorkerBudget(10, 2)));
    }

    [Test]
    public void ReportsSeparateSkippedSupersededAndFallbackCounts()
    {
        var names = DatasetDefinition.Current.Expected(new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));
        var plan = InputPlanner.Plan(names, new(), new()).Single();
        var summary = new IngestSummary(plan, 42, 2, 2) { SkippedFiles = 301 };
        var day = new DateOnly(2026, 12, 2);
        summary.Record(new TileWriteResult(true, 80, 123, 2), day);
        summary.Record(default, day.AddDays(1));
        Assert.That(summary.Partitions.Single(), Is.EqualTo(day));
        summary.Fail(database: true);
        Assert.That(summary.DiscoveredFiles, Is.EqualTo(305));
        Assert.That(summary.WrittenFiles, Is.EqualTo(1));
        Assert.That(summary.SupersededFiles, Is.EqualTo(1));
        Assert.That(summary.FailedFiles, Is.EqualTo(1));
        Assert.That(summary.UnfinishedFiles, Is.EqualTo(1));
        summary.Uncertain("unknown.nc");
        Assert.That(summary.UncertainCommits.Single(), Is.EqualTo("unknown.nc"));
        Assert.That(summary.UnfinishedFiles, Is.EqualTo(1));
        Assert.That(summary.FailedFiles, Is.EqualTo(1));
        Assert.That(summary.PackedTiles, Is.EqualTo(78));
        Assert.That(summary.FallbackTiles, Is.EqualTo(2));
    }

    [TestCase(true, null, false)]
    [TestCase(true, -6, true)]
    [TestCase(true, 0, false)]
    [TestCase(true, 6, true)]
    [TestCase(false, null, false)]
    [TestCase(false, -6, false)]
    [TestCase(false, 0, false)]
    [TestCase(false, 6, true)]
    public void FieldOwnershipDependsOnExistingRun(bool terrain, int? ownerOffset, bool superseded)
    {
        var incoming = MetOfficeFileName.ParseTime("20261202T0600Z");
        DateTime? owner = ownerOffset.HasValue ? incoming.AddHours(ownerOffset.Value) : null;
        Assert.That(TileStore.IsSuperseded(terrain, owner, incoming), Is.EqualTo(superseded));
    }

    [Test]
    public void ExitCodePrioritisesDatabaseAndProcessingErrorsOverIncompleteRunsAndMaintenance()
    {
        var names = DatasetDefinition.Current.Expected(MetOfficeFileName.ParseTime("20261202T0000Z"));
        var run = InputPlanner.Plan(names, new(), new()).Single();
        var summary = new IngestSummary(run, 42, 1, 1) { Status = RunStatus.Partial };
        Assert.That(ExitCode.DetermineExitCode([summary], subset: true), Is.EqualTo(0));
        summary.MaintenanceFailures.Add("tile_20261202");
        Assert.That(ExitCode.DetermineExitCode([summary], subset: true), Is.EqualTo(8));
        Assert.That(ExitCode.DetermineExitCode([summary], subset: false), Is.EqualTo(6));
        summary.Fail(database: false);
        Assert.That(ExitCode.DetermineExitCode([summary], subset: false), Is.EqualTo(7));
        summary.Fail(database: true);
        Assert.That(ExitCode.DetermineExitCode([summary], subset: false), Is.EqualTo(5));
    }

    [Test]
    public void SubsetLeadsRespectTerrainAnalysisAndIntervalCadence()
    {
        var fields = DatasetDefinition.Current.Parameters;
        Assert.That(fields["height_of_orography"].SupportsLead(12, subset: true), Is.False);
        Assert.That(fields["temperature_at_screen_level"].SupportsLead(0, subset: true), Is.True);
        var gust = fields["wind_gust_at_10m_max-PT03H"];
        Assert.That(gust.SupportsLead(0, subset: true), Is.False);
        Assert.That(gust.SupportsLead(7, subset: true), Is.False);
        Assert.That(gust.SupportsLead(9, subset: true), Is.True);
        Assert.That(gust.SupportsLead(9, subset: false), Is.False);
    }
}
