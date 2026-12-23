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

    [Fact]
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

        Assert.Equal(2, duplicates.Count);
        Assert.Equal(
            ["/in/20261202T0000Z-PT0000H00M-temperature_at_screen_level.nc", "/in/retry/20261202T0000Z-PT0000H00M-temperature_at_screen_level.nc"],
            duplicates[0].Select(f => f.Path));
    }

    [Fact]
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

        Assert.Equal(
            [
                ("height_of_orography", 0),
                ("temperature_at_screen_level", 60),
                ("temperature_at_screen_level", 360),
                ("precipitation_accumulation-PT01H", 60),
                ("precipitation_accumulation-PT01H", 360),
            ],
            filtered.Select(f => (f.ParameterCode, f.LeadMinutes)));
    }

    [Fact]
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

        Assert.Equal(
            ["temperature_at_screen_level", "wind_speed_at_10m"],
            filtered.Select(f => f.ParameterCode));
    }

    [Fact]
    public void IngestOptions_RejectsMinLeadGreaterThanMaxLead()
    {
        var invalid = new IngestOptions { MinLeadHours = 7, MaxLeadHours = 6 };
        var results = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(invalid, new ValidationContext(invalid), results, validateAllProperties: true));

        var valid = new IngestOptions { MinLeadHours = 1, MaxLeadHours = 6 };
        results.Clear();
        Assert.True(Validator.TryValidateObject(valid, new ValidationContext(valid), results, validateAllProperties: true));
    }

    [Fact]
    public void WithDefaultCommandTimeout_SetsDefault_WithoutOverridingExplicitValue()
    {
        var defaulted = new NpgsqlConnectionStringBuilder(
            WeatherConfiguration.WithDefaultCommandTimeout("Host=localhost;Database=weather"));
        Assert.Equal(WeatherConfiguration.DefaultCommandTimeoutSeconds, defaulted.CommandTimeout);

        var zeroOverride = new NpgsqlConnectionStringBuilder(
            WeatherConfiguration.WithDefaultCommandTimeout("Host=localhost;Database=weather;Command Timeout=0"));
        Assert.Equal(0, zeroOverride.CommandTimeout);

        var synonymOverride = new NpgsqlConnectionStringBuilder(
            WeatherConfiguration.WithDefaultCommandTimeout("Host=localhost;Database=weather;CommandTimeout=60"));
        Assert.Equal(60, synonymOverride.CommandTimeout);

        var explicitDefaultOverride = new NpgsqlConnectionStringBuilder(
            WeatherConfiguration.WithDefaultCommandTimeout("Host=localhost;Database=weather;Command Timeout=30"));
        Assert.Equal(30, explicitDefaultOverride.CommandTimeout);
    }

    [Fact]
    public void PartitionNameFor_FormatsUtcDateMatchingDatabaseFunction()
    {
        Assert.Equal("tile_20261202", TileStore.PartitionNameFor(new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("tile_20261202", TileStore.PartitionNameFor(new DateTime(2026, 12, 2, 18, 30, 0, DateTimeKind.Utc)));
        Assert.Equal("tile_20261202", TileStore.PartitionNameFor(new DateTime(2026, 12, 2, 6, 0, 0, DateTimeKind.Unspecified)));

        var local = new DateTime(2026, 12, 2, 23, 30, 0, DateTimeKind.Local);
        Assert.Equal($"tile_{local.ToUniversalTime():yyyyMMdd}", TileStore.PartitionNameFor(local));
    }

    [Fact]
    public void IngestOptions_FreezeAfterLoadDefaultsToTrue()
    {
        Assert.True(new IngestOptions().FreezeAfterLoad);
    }

    [Fact]
    public void SplitBands_KeepsSmallCoveragesSingleBand_AndSplitsWorldPressureInto128RowBands()
    {
        var scheme = TileScheme.Default; // 32x32
        var missionLand = new CellRange(1120, 1439, 800, 1055); // 320x256
        var world = new CellRange(0, 1919, 0, 2559); // 1920x2560

        Assert.Single(scheme.SplitBands(missionLand, levelCount: 37));
        Assert.Single(scheme.SplitBands(world, levelCount: 1));

        var worldPressure = scheme.SplitBands(world, levelCount: 37);
        Assert.Equal(15, worldPressure.Count); // 1920 / 128 = 15 exact bands
        Assert.All(worldPressure, b =>
        {
            Assert.Equal(128, b.Rows);
            Assert.Equal(2560, b.Cols);
        });
        Assert.Equal(0, worldPressure[0].I0);
        Assert.Equal(1919, worldPressure[^1].I1);
        for (var i = 1; i < worldPressure.Count; i++)
        {
            Assert.Equal(worldPressure[i - 1].I1 + 1, worldPressure[i].I0);
        }
    }

    [Fact]
    public void WorkerBudgetBoundsWorldBandsAndReservesTheCoverageConnection()
    {
        var world = new CellRange(0, 1919, 0, 2559);
        var band = TileScheme.Default.SplitBands(world, 20)[0];
        var budget = WorkerBudget.ForBand(band, 20, 256, 4);
        Assert.InRange(budget.Decoders, 1, 3);
        Assert.Equal(budget.Decoders, budget.Writers);
        using var source = NpgsqlDataSource.Create("Host=localhost;Maximum Pool Size=3");
        var mission = WorkerBudget.ForBand(new CellRange(0, 319, 0, 255), 20, 10, new TileStore(source).WriterLimit);
        Assert.Equal(new WorkerBudget(10, 2), mission);
    }

    [Fact]
    public void ReportsSeparateSkippedSupersededAndFallbackCounts()
    {
        var names = DatasetDefinition.Current.Expected(new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));
        var plan = Assert.Single(InputPlanner.Plan(names, new(), new()));
        var summary = new IngestSummary(plan, 42, 2, 2) { SkippedFiles = 301 };
        var day = new DateOnly(2026, 12, 2);
        summary.Record(new FileMetric(1, 2, 3, new TileWriteResult(true, 80, 123, 2)), day);
        summary.Record(default, day.AddDays(1));
        Assert.Equal(day, Assert.Single(summary.Partitions));
        summary.Fail(database: true);
        Assert.Equal(305, summary.DiscoveredFiles);
        Assert.Equal(1, summary.WrittenFiles);
        Assert.Equal(1, summary.SupersededFiles);
        Assert.Equal(1, summary.FailedFiles);
        Assert.Equal(1, summary.UnfinishedFiles);
        summary.Uncertain("unknown.nc");
        Assert.Equal("unknown.nc", Assert.Single(summary.UncertainCommits));
        Assert.Equal(1, summary.UnfinishedFiles);
        Assert.Equal(1, summary.FailedFiles);
        Assert.Equal(78, summary.PackedTiles);
        Assert.Equal(2, summary.FallbackTiles);
    }

    [Theory]
    [InlineData(true, null, false)]
    [InlineData(true, -6, true)]
    [InlineData(true, 0, false)]
    [InlineData(true, 6, true)]
    [InlineData(false, null, false)]
    [InlineData(false, -6, false)]
    [InlineData(false, 0, false)]
    [InlineData(false, 6, true)]
    public void FieldOwnershipDependsOnExistingRun(bool terrain, int? ownerOffset, bool superseded)
    {
        var incoming = MetOfficeFileName.ParseTime("20261202T0600Z");
        DateTime? owner = ownerOffset.HasValue ? incoming.AddHours(ownerOffset.Value) : null;
        Assert.Equal(superseded, TileStore.IsSuperseded(terrain, owner, incoming));
    }

    [Fact]
    public void ExitCodePrioritisesDatabaseAndProcessingErrorsOverIncompleteRunsAndMaintenance()
    {
        var names = DatasetDefinition.Current.Expected(MetOfficeFileName.ParseTime("20261202T0000Z"));
        var run = Assert.Single(InputPlanner.Plan(names, new(), new()));
        var summary = new IngestSummary(run, 42, 1, 1) { Status = RunStatus.Partial };
        Assert.Equal(0, ExitCode.DetermineExitCode([summary], subset: true));
        summary.MaintenanceFailures.Add("tile_20261202");
        Assert.Equal(8, ExitCode.DetermineExitCode([summary], subset: true));
        Assert.Equal(6, ExitCode.DetermineExitCode([summary], subset: false));
        summary.Fail(database: false);
        Assert.Equal(7, ExitCode.DetermineExitCode([summary], subset: false));
        summary.Fail(database: true);
        Assert.Equal(5, ExitCode.DetermineExitCode([summary], subset: false));
    }

    [Fact]
    public void SubsetLeadsRespectTerrainAnalysisAndIntervalCadence()
    {
        var fields = DatasetDefinition.Current.Parameters;
        Assert.False(fields["height_of_orography"].SupportsLead(12, subset: true));
        Assert.True(fields["temperature_at_screen_level"].SupportsLead(0, subset: true));
        var gust = fields["wind_gust_at_10m_max-PT03H"];
        Assert.False(gust.SupportsLead(0, subset: true));
        Assert.False(gust.SupportsLead(7, subset: true));
        Assert.True(gust.SupportsLead(9, subset: true));
        Assert.False(gust.SupportsLead(9, subset: false));
    }
}
