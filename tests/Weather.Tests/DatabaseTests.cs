using Microsoft.Extensions.Configuration;
using Npgsql;
using Weather.Data;

namespace Weather.Tests;

/// <summary>
/// Runs against the PostgreSQL in ConnectionStrings:Weather (user secrets or environment variable), migrated to
/// the latest version; skipped when it isn't configured. Uses a day in 2099, so loaded data isn't touched.
/// </summary>
public sealed class PartitionTests : IAsyncLifetime
{
    private const string Partition = "tile_20990101";
    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync()
    {
        var connectionString = WeatherConfiguration.ForTools().GetConnectionString(WeatherConfiguration.ConnectionStringName);
        Assert.SkipWhen(string.IsNullOrEmpty(connectionString), "ConnectionStrings:Weather is not configured.");
        _dataSource = NpgsqlDataSource.Create(connectionString);
        await DropPartitionAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await DropPartitionAsync();
            await _dataSource.DisposeAsync();
        }
    }

    [Fact]
    public async Task TwoSessionsCreatingTheSameDaysPartition_BothSucceed()
    {
        // B2: session A has created the partition but not committed. Before the fix, B didn't see it, ran its own
        // CREATE TABLE, and failed with 42P07 once A committed.
        var ct = TestContext.Current.CancellationToken;
        await using var a = await _dataSource!.OpenConnectionAsync(ct);
        await using var tx = await a.BeginTransactionAsync(ct);
        await EnsurePartitionAsync(a, new DateTime(2099, 1, 1, 6, 0, 0, DateTimeKind.Utc), ct);

        var b = Task.Run(async () =>
        {
            await using var conn = await _dataSource.OpenConnectionAsync(ct);
            await EnsurePartitionAsync(conn, new DateTime(2099, 1, 1, 12, 0, 0, DateTimeKind.Utc), ct);
        }, ct);
        await Task.Delay(500, ct);
        Assert.False(b.IsCompleted, "The second session should wait for the first.");

        await tx.CommitAsync(ct);
        await b;

        await using var check = _dataSource.CreateCommand($"SELECT to_regclass('{Partition}') IS NOT NULL");
        Assert.True((bool)(await check.ExecuteScalarAsync(ct))!);
    }

    private static async Task EnsurePartitionAsync(NpgsqlConnection conn, DateTime referenceTime, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT ensure_tile_partition($1)", conn);
        cmd.Parameters.AddWithValue(referenceTime);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task DropPartitionAsync()
    {
        await using var drop = _dataSource!.CreateCommand($"DROP TABLE IF EXISTS {Partition}");
        await drop.ExecuteNonQueryAsync();
    }
}
