using Microsoft.EntityFrameworkCore;
using Npgsql;
using Weather.Data;
using Weather.ReadBenchmarks;

var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Weather");
ArgumentException.ThrowIfNullOrWhiteSpace(connection);
if (args is ["--ingest"])
{
    await DayBenchmark.RunAsync(connection);
}
else if (args is ["--flight" or "--cell"])
{
    await using var source = NpgsqlDataSource.Create(connection);
    await Flight.RunAsync(source, singleCell: args[0] == "--cell");
}
else if (args.Length == 0)
{
    await using var source = NpgsqlDataSource.Create(connection);
    await Reads.RunAsync(source);
}
else
{
    throw new ArgumentException("Usage from repository root: Weather.ReadBenchmarks [--ingest|--flight|--cell]");
}

internal static class Fixture
{
    public static readonly DateTime Start = new(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);

    public static WeatherDbContext Open(NpgsqlDataSource source)
    {
        var options = new DbContextOptionsBuilder<WeatherDbContext>();
        WeatherDbContext.Configure(options, source);
        return new WeatherDbContext(options.Options);
    }
}
