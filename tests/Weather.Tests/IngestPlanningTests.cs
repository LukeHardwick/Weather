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

    [Theory]
    [InlineData(0, false, "complete")]
    [InlineData(1, false, "failed")]
    [InlineData(0, true, "failed")]
    public void DetermineRunStatus_RequiresZeroFailures(int failedFiles, bool remainingFailed, string expected) =>
        Assert.Equal(expected, Ingester.DetermineRunStatus(failedFiles, remainingFailed));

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

        var duplicates = Ingester.FindDuplicates(files);

        Assert.Equal(2, duplicates.Count);
        Assert.Equal(
            ["/in/20261202T0000Z-PT0000H00M-temperature_at_screen_level.nc", "/in/retry/20261202T0000Z-PT0000H00M-temperature_at_screen_level.nc"],
            duplicates[0].Select(f => f.Path));
        Assert.Contains("Found 2 duplicate file(s)", Ingester.DescribeDuplicates(duplicates), StringComparison.Ordinal);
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

        var filtered = Ingester.FilterFiles(files, options).ToList();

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

        var filtered = Ingester.FilterFiles(files, options).ToList();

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
        Assert.Equal("tile_20261202", Ingester.PartitionNameFor(new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("tile_20261202", Ingester.PartitionNameFor(new DateTime(2026, 12, 2, 18, 30, 0, DateTimeKind.Utc)));
        Assert.Equal("tile_20261202", Ingester.PartitionNameFor(new DateTime(2026, 12, 2, 6, 0, 0, DateTimeKind.Unspecified)));

        var local = new DateTime(2026, 12, 2, 23, 30, 0, DateTimeKind.Local);
        Assert.Equal($"tile_{local.ToUniversalTime():yyyyMMdd}", Ingester.PartitionNameFor(local));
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

        Assert.Single(Ingester.SplitBands(missionLand, scheme, levelCount: 37));
        Assert.Single(Ingester.SplitBands(world, scheme, levelCount: 1));

        var worldPressure = Ingester.SplitBands(world, scheme, levelCount: 37);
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
}
