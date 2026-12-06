using Npgsql;
using Weather.Core;
using Weather.Data;
using Weather.Ingest;

namespace Weather.Tests;

public class BlockPlanningTests
{
    private static readonly TileScheme Scheme = TileScheme.Default;

    private static MetOfficeFileName File(string param, int leadHours)
    {
        var valid = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc).AddHours(leadHours);
        return MetOfficeFileName.TryParse($"{MetOfficeFileName.FormatTime(valid)}-PT{leadHours:D4}H00M-{param}.nc")!;
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5 * 60, 0)]
    [InlineData(6 * 60, 1)]
    [InlineData(24 * 60, 4)]
    public void BlockOf_IsAFixedSixHourWindow(int leadMinutes, int block) => Assert.Equal(block, Scheme.BlockOf(leadMinutes));

    [Fact]
    public void MissingLead_DoesNotShiftLaterBlocks()
    {
        // T+4 not downloaded yet: the reviewer's resume scenario. Blocks must still be T+0..5 and T+6..11.
        var files = Enumerable.Range(0, 12).Where(h => h != 4).Select(h => File("temperature_at_screen_level", h));

        var items = Ingester.BuildWorkItems(files, Scheme);

        var blocks = items.OrderBy(w => w.Block).ToList();
        Assert.Equal([0, 1], blocks.Select(b => b.Block));
        Assert.Equal([0, 1, 2, 3, 5], blocks[0].Leads.Select(f => f.LeadHours));
        Assert.Equal([6, 7, 8, 9, 10, 11], blocks[1].Leads.Select(f => f.LeadHours));
    }

    [Fact]
    public void ThreeHourlyAndLateStartingParameters_LandInTheirWindows()
    {
        int[] cloudLeads = [0, 3, 6, 9, 12];
        var threeHourly = cloudLeads.Select(h => File("cloud_amount_of_total_cloud", h));
        var accumulation = Enumerable.Range(1, 6).Select(h => File("precipitation_accumulation-PT01H", h));

        var items = Ingester.BuildWorkItems(threeHourly.Concat(accumulation), Scheme);

        var cloud = items.Where(w => w.ParameterCode == "cloud_amount_of_total_cloud").OrderBy(w => w.Block).ToList();
        Assert.Equal([[0, 3], [6, 9], [12]], cloud.Select(w => w.Leads.Select(f => f.LeadHours).ToArray()));
        var precip = items.Where(w => w.ParameterCode == "precipitation_accumulation-PT01H").OrderBy(w => w.Block).ToList();
        Assert.Equal([[1, 2, 3, 4, 5], [6]], precip.Select(w => w.Leads.Select(f => f.LeadHours).ToArray()));
    }

    [Fact]
    public void WindSpeedAndDirection_AreIndependentParameters()
    {
        int[] speedLeads = [0, 1, 2];
        int[] directionLeads = [0, 2, 3];
        var files = speedLeads.Select(h => File("wind_speed_at_10m", h))
            .Concat(directionLeads.Select(h => File("wind_direction_at_10m", h)));

        var items = Ingester.BuildWorkItems(files, Scheme);

        Assert.Equal(2, items.Count);
        var speed = Assert.Single(items, w => w.ParameterCode == "wind_speed_at_10m");
        var dir = Assert.Single(items, w => w.ParameterCode == "wind_direction_at_10m");
        Assert.Equal([0, 1, 2], speed.Leads.Select(f => f.LeadHours));
        Assert.Equal([0, 2, 3], dir.Leads.Select(f => f.LeadHours));
    }

    [Theory]
    [InlineData(0, false, "complete")]
    [InlineData(1, false, "failed")]
    [InlineData(0, true, "failed")]
    public void DetermineRunStatus_RequiresZeroFailures(int failedBlocks, bool remainingFailed, string expected) =>
        Assert.Equal(expected, Ingester.DetermineRunStatus(failedBlocks, remainingFailed));
}

public class FileDiscoveryAndConfigTests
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
}

public class PartlyLoadedBlockTests
{
    private static readonly TileScheme Scheme = TileScheme.Default;

    private static MetOfficeFileName File(string param, int leadHours)
    {
        var valid = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc).AddHours(leadHours);
        return MetOfficeFileName.TryParse($"{MetOfficeFileName.FormatTime(valid)}-PT{leadHours:D4}H00M-{param}.nc")!;
    }

    private static HashSet<string> Names(IEnumerable<MetOfficeFileName> files) => [.. files.Select(f => f.Path)];

    [Fact]
    public void TopUpWithOnlyALateLead_IsRefused_ListingTheLoadedFiles()
    {
        // The reviewer's B1 scenario: T+0..T+4 loaded, then a folder with only T+5.
        const string Param = "temperature_at_screen_level";
        var loaded = Names(Enumerable.Range(0, 5).Select(h => File(Param, h)));
        var items = Ingester.BuildWorkItems([File(Param, 5)], Scheme);

        var (item, missing) = Assert.Single(Ingester.PartlyLoadedBlocks(items, loaded, Scheme));

        Assert.Equal(0, item.Block);
        Assert.Equal(loaded.Order(StringComparer.Ordinal), missing);
    }

    [Fact]
    public void InputWithEveryLoadedFileOfTheBlock_IsAllowed()
    {
        const string Param = "temperature_at_screen_level";
        var loaded = Names(Enumerable.Range(0, 5).Select(h => File(Param, h)));
        var items = Ingester.BuildWorkItems(Enumerable.Range(0, 6).Select(h => File(Param, h)), Scheme);

        Assert.Empty(Ingester.PartlyLoadedBlocks(items, loaded, Scheme));
    }

    [Fact]
    public void LoadedFilesInOtherBlocksOrParameters_DoNotCount()
    {
        // Block 0 and another parameter are loaded; the input has only block 1, which nothing has loaded yet.
        var loaded = Names(Enumerable.Range(0, 6).Select(h => File("temperature_at_screen_level", h))
            .Append(File("relative_humidity_at_screen_level", 7)));
        var items = Ingester.BuildWorkItems(Enumerable.Range(6, 6).Select(h => File("temperature_at_screen_level", h)), Scheme);

        Assert.Empty(Ingester.PartlyLoadedBlocks(items, loaded, Scheme));
    }
}

public class BlockEncodingTests
{
    private static MetOfficeFileName File(string param, int leadHours)
    {
        var valid = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc).AddHours(leadHours);
        return MetOfficeFileName.TryParse($"{MetOfficeFileName.FormatTime(valid)}-PT{leadHours:D4}H00M-{param}.nc")!;
    }

    [Fact]
    public void EncodeSlabs_PreservesExactValuesAcrossLeadsAndLevels()
    {
        var scheme = new TileScheme(2, 2, 6);
        var range = new CellRange(0, 1, 0, 1); // 1 tile: 4 cells
        float[] s0L0 = [10f, 10f, 5f, 0f], s0L1 = [20f, 15f, 8f, 3f];
        float[] s1L0 = [12f, 4f, 9f, 2f], s1L1 = [18f, 6f, 11f, 1f];

        using var lead0 = TestSlabs.Make(range, s0L0, s0L1);
        using var lead1 = TestSlabs.Make(range, s1L0, s1L1);

        var items = Ingester.BuildWorkItems(
            [File("wind_speed_on_pressure_levels", 0), File("wind_speed_on_pressure_levels", 1)],
            scheme);
        var item = Assert.Single(items);

        using var batch = Ingester.EncodeSlabs(item, [lead0, lead1], range, scheme);
        var tile = TileData.Values(batch.Tiles.Single().Data.Span).ToArray();
        var start = scheme.ValueIndex(1, 2, 1, 0, 0);
        Assert.Equal(s1L1, tile[start..(start + 4)]);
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
