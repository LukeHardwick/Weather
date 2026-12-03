using Weather.Core;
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
    public void WindSpeedAndDirection_PairByLead_AndReportUnpairedParameters()
    {
        int[] speedLeads = [0, 1, 2];
        int[] directionLeads = [0, 2];
        var files = speedLeads.Select(h => File("wind_speed_at_10m", h))
            .Concat(directionLeads.Select(h => File("wind_direction_at_10m", h)))
            .Append(File("wind_speed_on_pressure_levels", 0));

        var (items, unpaired) = Ingester.BuildWorkItems(files, Scheme);

        var wind = Assert.Single(items);
        Assert.Equal(["eastward_wind_at_10m", "northward_wind_at_10m"], wind.OutputCodes);
        Assert.Equal([0, 2], wind.Leads.Select(l => l[0].LeadHours));
        Assert.All(wind.Leads, l => Assert.Equal(l[0].LeadMinutes, l[1].LeadMinutes));
        Assert.Equal("wind_speed_on_pressure_levels", Assert.Single(unpaired).File);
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
