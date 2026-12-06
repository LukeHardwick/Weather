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
    public void FilterFiles_AppliesMaxLeadAndParameterCodesExactly()
    {
        var files = new[]
        {
            File("/in", "temperature_at_screen_level", 6),
            File("/in", "temperature_at_screen_level", 6, leadMinutes: 30),
            File("/in", "temperature_at_screen_level", 7),
            File("/in", "wind_speed_at_10m", 6),
            File("/in", "wind_direction_at_10m", 6),
            File("/in", "rainfall_rate", 6),
        };
        var options = new IngestOptions
        {
            MaxLeadHours = 6,
            Parameters = ["temperature_at_screen_level", "wind_speed_at_10m"],
        };

        var filtered = Ingester.FilterFiles(files, options).ToList();

        Assert.Equal(
            ["temperature_at_screen_level", "wind_speed_at_10m"],
            filtered.Select(f => f.ParameterCode));
        Assert.All(filtered, f => Assert.True(f.LeadMinutes <= 6 * 60));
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
}
