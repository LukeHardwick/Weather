using Npgsql;
using Weather.Core;
using Weather.Data;
using Weather.Ingest;

namespace Weather.Tests;

public class WindVectorTests
{
    [Fact]
    public void SpanVersion_MatchesScalarVersion()
    {
        var speed = Enumerable.Range(0, 1000).Select(i => i * 0.07f).ToArray();
        var dir = Enumerable.Range(0, 1000).Select(i => i * 0.361f).ToArray();
        var u = new float[1000];
        var v = new float[1000];

        Wind.ToComponents(speed, dir, u, v);

        for (var i = 0; i < speed.Length; i++)
        {
            var (su, sv) = Wind.ToComponents(speed[i], dir[i]);
            Assert.Equal(su, u[i], 1e-4f);
            Assert.Equal(sv, v[i], 1e-4f);
        }
    }
}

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

        var (items, _) = Ingester.BuildWorkItems(files, Scheme);

        var blocks = items.OrderBy(w => w.Block).ToList();
        Assert.Equal([0, 1], blocks.Select(b => b.Block));
        Assert.Equal([0, 1, 2, 3, 5], blocks[0].AllFiles.Select(f => f.LeadHours));
        Assert.Equal([6, 7, 8, 9, 10, 11], blocks[1].AllFiles.Select(f => f.LeadHours));
    }

    [Fact]
    public void ThreeHourlyAndLateStartingParameters_LandInTheirWindows()
    {
        int[] cloudLeads = [0, 3, 6, 9, 12];
        var threeHourly = cloudLeads.Select(h => File("cloud_amount_of_total_cloud", h));
        var accumulation = Enumerable.Range(1, 6).Select(h => File("precipitation_accumulation-PT01H", h));

        var (items, _) = Ingester.BuildWorkItems(threeHourly.Concat(accumulation), Scheme);

        var cloud = items.Where(w => w.SourceCodes[0] == "cloud_amount_of_total_cloud").OrderBy(w => w.Block).ToList();
        Assert.Equal([[0, 3], [6, 9], [12]], cloud.Select(w => w.AllFiles.Select(f => f.LeadHours).ToArray()));
        var precip = items.Where(w => w.SourceCodes[0] == "precipitation_accumulation-PT01H").OrderBy(w => w.Block).ToList();
        Assert.Equal([[1, 2, 3, 4, 5], [6]], precip.Select(w => w.AllFiles.Select(f => f.LeadHours).ToArray()));
    }

    [Fact]
    public void WindSpeedAndDirection_PairByLead_AndReportEveryUnpairedFile()
    {
        int[] speedLeads = [0, 1, 2];
        int[] directionLeads = [0, 2, 3];
        var files = speedLeads.Select(h => File("wind_speed_at_10m", h))
            .Concat(directionLeads.Select(h => File("wind_direction_at_10m", h)))
            .Append(File("wind_speed_on_pressure_levels", 0));

        var (items, unpaired) = Ingester.BuildWorkItems(files, Scheme);

        var wind = Assert.Single(items);
        Assert.Equal(["eastward_wind_at_10m", "northward_wind_at_10m"], wind.OutputCodes);
        Assert.Equal([0, 2], wind.Leads.Select(l => l[0].LeadHours));
        Assert.All(wind.Leads, l => Assert.Equal(l[0].LeadMinutes, l[1].LeadMinutes));

        Assert.Equal(3, unpaired.Count);
        Assert.Contains(unpaired, u => u.File.ParameterCode == "wind_speed_on_pressure_levels" && u.File.LeadHours == 0 && u.MissingPartnerCode == "wind_direction_on_pressure_levels");
        Assert.Contains(unpaired, u => u.File.ParameterCode == "wind_speed_at_10m" && u.File.LeadHours == 1 && u.MissingPartnerCode == "wind_direction_at_10m");
        Assert.Contains(unpaired, u => u.File.ParameterCode == "wind_direction_at_10m" && u.File.LeadHours == 3 && u.MissingPartnerCode == "wind_speed_at_10m");
    }

    [Theory]
    [InlineData(0, 0, false, "complete")]
    [InlineData(1, 0, false, "failed")]
    [InlineData(0, 1, false, "failed")]
    [InlineData(0, 0, true, "failed")]
    public void DetermineRunStatus_RequiresZeroFailuresAndZeroUnpairedFiles(int failedBlocks, int unpairedWind, bool remainingFailed, string expected) =>
        Assert.Equal(expected, Ingester.DetermineRunStatus(failedBlocks, unpairedWind, remainingFailed));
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
    public void FilterFiles_AppliesMaxLeadExactly_AndPullsInWindPairs()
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
            Parameters = ["temperature_at_screen_level", "eastward_wind_at_10m"],
        };

        var filtered = Ingester.FilterFiles(files, options).ToList();

        Assert.Equal(
            ["temperature_at_screen_level", "wind_speed_at_10m", "wind_direction_at_10m"],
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
        var (items, _) = Ingester.BuildWorkItems([File(Param, 5)], Scheme);

        var (item, missing) = Assert.Single(Ingester.PartlyLoadedBlocks(items, loaded, Scheme));

        Assert.Equal(0, item.Block);
        Assert.Equal(loaded.Order(StringComparer.Ordinal), missing);
    }

    [Fact]
    public void InputWithEveryLoadedFileOfTheBlock_IsAllowed()
    {
        const string Param = "temperature_at_screen_level";
        var loaded = Names(Enumerable.Range(0, 5).Select(h => File(Param, h)));
        var (items, _) = Ingester.BuildWorkItems(Enumerable.Range(0, 6).Select(h => File(Param, h)), Scheme);

        Assert.Empty(Ingester.PartlyLoadedBlocks(items, loaded, Scheme));
    }

    [Fact]
    public void LoadedFilesInOtherBlocksOrParameters_DoNotCount()
    {
        // Block 0 and another parameter are loaded; the input has only block 1, which nothing has loaded yet.
        var loaded = Names(Enumerable.Range(0, 6).Select(h => File("temperature_at_screen_level", h))
            .Append(File("relative_humidity_at_screen_level", 7)));
        var (items, _) = Ingester.BuildWorkItems(Enumerable.Range(6, 6).Select(h => File("temperature_at_screen_level", h)), Scheme);

        Assert.Empty(Ingester.PartlyLoadedBlocks(items, loaded, Scheme));
    }

    [Fact]
    public void WindLeadWithoutItsDirectionFile_IsRefused()
    {
        // T+0 and T+1 wind loaded; the new input has T+1's direction file missing, so the pair is dropped.
        int[] leads = [0, 1];
        var loaded = Names(leads.SelectMany(h => new[] { File("wind_speed_at_10m", h), File("wind_direction_at_10m", h) }));
        var input = leads.Select(h => File("wind_speed_at_10m", h)).Append(File("wind_direction_at_10m", 0));
        var (items, _) = Ingester.BuildWorkItems(input, Scheme);

        var (_, missing) = Assert.Single(Ingester.PartlyLoadedBlocks(items, loaded, Scheme));

        Assert.Equal(
            [File("wind_direction_at_10m", 1).Path, File("wind_speed_at_10m", 1).Path],
            missing);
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
    public void EncodeSlabs_WindMultiLeadMultiLevel_ConvertsInPlaceAndProducesExactUvTiles()
    {
        var scheme = new TileScheme(2, 2, 6);
        var range = new CellRange(0, 1, 0, 1); // 1 tile: 4 cells
        float[] s0L0 = [10f, 10f, 5f, 0f], s0L1 = [20f, 15f, 8f, 3f];
        float[] d0L0 = [0f, 90f, 225f, 180f], d0L1 = [45f, 135f, 270f, 355f];
        float[] s1L0 = [12f, 4f, 9f, 2f], s1L1 = [18f, 6f, 11f, 1f];
        float[] d1L0 = [10f, 100f, 200f, 300f], d1L1 = [30f, 120f, 210f, 330f];

        using var speed0 = TestSlabs.Make(range, s0L0, s0L1);
        using var dir0 = TestSlabs.Make(range, d0L0, d0L1);
        using var speed1 = TestSlabs.Make(range, s1L0, s1L1);
        using var dir1 = TestSlabs.Make(range, d1L0, d1L1);

        var (items, _) = Ingester.BuildWorkItems(
            [
                File("wind_speed_on_pressure_levels", 0), File("wind_direction_on_pressure_levels", 0),
                File("wind_speed_on_pressure_levels", 1), File("wind_direction_on_pressure_levels", 1),
            ],
            scheme);
        var item = Assert.Single(items);
        var paramIds = new Dictionary<string, short>
        {
            ["eastward_wind_on_pressure_levels"] = 10,
            ["northward_wind_on_pressure_levels"] = 11,
        };

        var batches = Ingester.EncodeSlabs(item, [[speed0, dir0], [speed1, dir1]], paramIds, range, scheme);
        try
        {
            Assert.Equal(2, batches.Count);
            Assert.Equal((short)10, batches[0].ParameterId);
            Assert.Equal((short)11, batches[1].ParameterId);

            var uTile = TileData.Values(batches[0].Batch.Tiles.Single().Data.Span).ToArray();
            var vTile = TileData.Values(batches[1].Batch.Tiles.Single().Data.Span).ToArray();

            // Check lead 1, level 1 (the final 4 floats of the tile).
            var expectedU = new float[4];
            var expectedV = new float[4];
            Wind.ToComponents(s1L1, d1L1, expectedU, expectedV);
            var start = scheme.ValueIndex(1, 2, 1, 0, 0);
            Assert.Equal(expectedU, uTile[start..(start + 4)]);
            Assert.Equal(expectedV, vTile[start..(start + 4)]);
        }
        finally
        {
            foreach (var (_, batch) in batches)
            {
                batch.Dispose();
            }
        }
    }

    [Fact]
    public void EncodeSlabs_NonWindAndLevelMismatch_BehaveAsExpected()
    {
        var scheme = new TileScheme(2, 2, 6);
        var range = new CellRange(0, 1, 0, 1);
        float[] temps = [270f, 275f, 280f, 285f];
        using var slab = TestSlabs.Make(range, temps);

        var (items, _) = Ingester.BuildWorkItems([File("temperature_at_screen_level", 0)], scheme);
        var paramIds = new Dictionary<string, short> { ["temperature_at_screen_level"] = 5 };
        var batches = Ingester.EncodeSlabs(Assert.Single(items), [[slab]], paramIds, range, scheme);
        try
        {
            var (paramId, batch) = Assert.Single(batches);
            Assert.Equal((short)5, paramId);
            Assert.Equal(temps, TileData.Values(batch.Tiles.Single().Data.Span).ToArray());
        }
        finally
        {
            foreach (var (_, batch) in batches)
            {
                batch.Dispose();
            }
        }

        using var twoLevel = TestSlabs.Make(range, temps, temps);
        Assert.Throws<InvalidDataException>(() => Ingester.ConvertWindInPlace(slab, twoLevel));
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
