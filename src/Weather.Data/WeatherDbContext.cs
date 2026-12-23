using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Npgsql;

namespace Weather.Data;

public sealed class WeatherDbContext(DbContextOptions<WeatherDbContext> options) : DbContext(options)
{
    public DbSet<Grid> Grids => Set<Grid>();
    public DbSet<Dataset> Datasets => Set<Dataset>();
    public DbSet<TileSchemeEntity> TileSchemes => Set<TileSchemeEntity>();
    public DbSet<Coverage> Coverages => Set<Coverage>();
    public DbSet<Parameter> Parameters => Set<Parameter>();
    public DbSet<ModelRun> ModelRuns => Set<ModelRun>();
    public DbSet<IngestedFile> IngestedFiles => Set<IngestedFile>();
    public DbSet<FieldAvailability> FieldAvailability => Set<FieldAvailability>();
    public DbSet<StaticAvailability> StaticAvailability => Set<StaticAvailability>();
    public DbSet<Tile> Tiles => Set<Tile>();
    public DbSet<StaticTile> StaticTiles => Set<StaticTile>();

    public async Task<bool> HasCurrentSchemaAsync(CancellationToken ct)
    {
        // Check the active schema before reading history, including the hand-written partition DDL.
        var installed = await Database.SqlQueryRaw<bool>("""
            SELECT to_regprocedure('ensure_tile_partition(timestamptz)') IS NOT NULL
               AND EXISTS (SELECT FROM pg_partitioned_table WHERE partrelid = to_regclass('tile'))
               AND EXISTS (SELECT FROM pg_attribute WHERE attrelid = to_regclass('model_run')
                   AND attname = 'schedule_version' AND NOT attisdropped)
               AND NOT EXISTS (
                   SELECT FROM unnest(ARRAY['"__EFMigrationsHistory"', 'grid', 'tile_scheme', 'dataset',
                       'coverage', 'parameter', 'model_run', 'ingested_file',
                       'tile', 'static_tile', 'field_availability', 'static_availability']) AS t(name)
                   WHERE to_regclass(name) IS NULL)
               AS "Value"
            """).SingleAsync(ct);
        return installed && Database.GetMigrations().SequenceEqual(
            await Database.GetAppliedMigrationsAsync(ct), StringComparer.Ordinal);
    }

    /// <summary>Provider settings shared by runtime (via DI) and design time.</summary>
    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource).UseSnakeCaseNamingConvention();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(WeatherDbContext).Assembly);
}

/// <summary>Lets `dotnet ef` create the context at design time, using the same configuration sources as the tools.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<WeatherDbContext>
{
    public WeatherDbContext CreateDbContext(string[] args)
    {
        var dataSource = NpgsqlDataSource.Create(WeatherConfiguration.GetConnectionString(WeatherConfiguration.ForTools()));
        var options = new DbContextOptionsBuilder<WeatherDbContext>();
        WeatherDbContext.Configure(options, dataSource);
        return new WeatherDbContext(options.Options);
    }
}
