using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Weather.Api;
using Weather.Core;

namespace Weather.Tests;

public sealed class FlightForecastTests
{
    private static readonly DateTime Start = new(2026, 12, 2, 5, 0, 0, DateTimeKind.Utc);
    private static readonly GridCell Point = new(0, 0);

    [TestCase(double.NaN, -56)]
    [TestCase(30, double.PositiveInfinity)]
    [TestCase(16.99, -56)]
    [TestCase(43.01, -56)]
    [TestCase(30, -31.99)]
    [TestCase(30, -64.01)]
    public void RejectsInvalidOrUncoveredCoordinates(double latitude, double longitude)
    {
        Assert.That(GridCell.At(latitude, longitude), Is.Null);
    }

    [TestCase(30, -57, 1280, 874)]
    [TestCase(29.99999, -57, 1279, 874)]
    [TestCase(30, -56.25, 1280, 880)]
    [TestCase(30, -56.25001, 1280, 879)]
    [TestCase(17, -64, 1141, 824)]
    [TestCase(43, -32, 1418, 1052)]
    public void MapsToContainingCell(double latitude, double longitude, int row, int column)
    {
        Assert.That(GridCell.At(latitude, longitude), Is.EqualTo(new GridCell(row, column)));
    }

    [Test]
    public async Task AdjacentCellsReadDifferentValuesFromOneSharedTilePerHour()
    {
        await using var services = CreateServices();
        var store = new TestStore();
        var forecasts = new FlightForecasts(store, services.GetRequiredService<HybridCache>());
        var first = await forecasts.ReadAsync(new GridCell(31, 30), Start.AddMinutes(20), CancellationToken.None);
        Assert.That(first!.CellLatitude, Is.EqualTo(GlobalGrid.Lat(31)));
        Assert.That(first.CellLongitude, Is.EqualTo(GlobalGrid.Lon(30)));
        Assert.That(first.Readings[0].Value, Is.EqualTo(1022));
        Assert.That(first.Readings[1].Value, Is.EqualTo(1122));
        var next = await forecasts.ReadAsync(new GridCell(31, 31), Start.AddMinutes(55), CancellationToken.None);
        Assert.That(next!.Readings[0].Value, Is.EqualTo(1023));
        Assert.That(store.Loads, Is.EqualTo(2));
        Assert.That(store.Reads, Is.EqualTo(2));

        var across = await forecasts.ReadAsync(new GridCell(31, 32), Start, CancellationToken.None);
        Assert.That(across!.Readings[0].Value, Is.EqualTo(993));
        Assert.That(store.Loads, Is.EqualTo(4));
    }

    [Test]
    public async Task RolloverReusesTheSharedHourAndCorrectionsReplaceOnlyAffectedTiles()
    {
        await using var services = CreateServices();
        var store = new TestStore();
        var forecasts = new FlightForecasts(store, services.GetRequiredService<HybridCache>());
        await forecasts.ReadAsync(Point, Start, CancellationToken.None);
        await forecasts.ReadAsync(Point, Start.AddHours(1), CancellationToken.None);
        Assert.That(store.Loads, Is.EqualTo(3));
        store.Digest = "B";
        var corrected = await forecasts.ReadAsync(Point, Start, CancellationToken.None);
        Assert.That(corrected!.Readings[0].Value, Is.EqualTo(1000));
        Assert.That(store.Loads, Is.EqualTo(4));
        store.Owner = Start.AddHours(-1);
        var replaced = await forecasts.ReadAsync(Point, Start, CancellationToken.None);
        Assert.That(replaced!.Readings[0].ReferenceTime, Is.EqualTo(store.Owner));
        Assert.That(store.Loads, Is.EqualTo(5));
        store.Missing = true;
        Assert.That(await forecasts.ReadAsync(Point, Start, CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task ChangedPublicationRetriesTheSnapshotWithoutCachingFailures()
    {
        await using var services = CreateServices();
        var store = new TestStore { Failures = 1 };
        var forecasts = new FlightForecasts(store, services.GetRequiredService<HybridCache>());
        var result = await forecasts.ReadAsync(Point, Start, CancellationToken.None);
        Assert.That(result, Is.Not.Null);
        Assert.That(store.Reads, Is.EqualTo(2));
        Assert.That(store.Loads, Is.EqualTo(3));
        store.Failures = 2;
        Assert.That(await forecasts.ReadAsync(Point, Start.AddDays(1), CancellationToken.None), Is.Null);
        Assert.That(store.Reads, Is.EqualTo(4));
    }

    [Test]
    public async Task ConcurrentMissesShareOneLoadPerHour()
    {
        await using var services = CreateServices();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new TestStore { Gate = gate.Task };
        var forecasts = new FlightForecasts(store, services.GetRequiredService<HybridCache>());
        var requests = Enumerable.Range(0, 16).Select(_ => forecasts.ReadAsync(Point, Start, CancellationToken.None)).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(results, Has.None.Null);
        Assert.That(store.Loads, Is.EqualTo(2));
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddHybridCache();
        return services.BuildServiceProvider();
    }

    private sealed class TestStore : IFlightStore
    {
        private int _loads;
        public int Loads => _loads;
        public int Reads { get; private set; }
        public string Digest { get; set; } = "A";
        public DateTime Owner { get; set; } = Start.AddHours(-5);
        public bool Missing { get; set; }
        public int Failures { get; set; }
        public Task Gate { get; init; } = Task.CompletedTask;

        public Task<PublishedHour[]> GetHoursAsync(DateTime first, CancellationToken ct)
        {
            Reads++;
            PublishedHour Hour(DateTime valid) => new(1, valid, [new Field(1, "temperature", "K",
                valid == Start ? Owner : Start, valid == Start ? Digest : "C", 2, 0, 1)]);
            return Task.FromResult<PublishedHour[]>(Missing ? [] : [Hour(first), Hour(first.AddHours(1))]);
        }

        public async ValueTask<FlightTile> LoadAsync(PublishedHour hour, int y, int x, CancellationToken ct)
        {
            Interlocked.Increment(ref _loads);
            await Gate.WaitAsync(ct);
            if (Failures > 0)
            {
                Failures--;
                throw new PublicationChangedException();
            }

            var value = y * 10 + x + (hour.Fields[0].Digest == "B" ? 1000 : 0);
            var cells = Enumerable.Range(0, TileScheme.Cells);
            return new([cells.Select(i => value + (float)i).ToArray(), cells.Select(i => value + 100f + i).ToArray()]);
        }
    }
}
