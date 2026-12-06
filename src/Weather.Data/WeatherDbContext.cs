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
    public DbSet<Tile> Tiles => Set<Tile>();
    public DbSet<BenchTile> BenchTiles => Set<BenchTile>();
    public DbSet<BenchValue> BenchValues => Set<BenchValue>();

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
