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
    public DbSet<BenchPoint> BenchPoints => Set<BenchPoint>();

    /// <summary>Provider settings shared by runtime (via DI) and design time.</summary>
    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource).UseSnakeCaseNamingConvention();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Grid>(e => { e.ToTable("grid"); e.HasIndex(x => x.Code).IsUnique(); });
        modelBuilder.Entity<Dataset>(e => { e.ToTable("dataset"); e.HasIndex(x => x.Code).IsUnique(); });
        modelBuilder.Entity<TileSchemeEntity>(e => e.ToTable("tile_scheme"));
        modelBuilder.Entity<Coverage>(e => { e.ToTable("coverage"); e.HasIndex(x => new { x.DatasetId, x.Name }).IsUnique(); });
        modelBuilder.Entity<Parameter>(e => { e.ToTable("parameter"); e.HasIndex(x => new { x.DatasetId, x.Code }).IsUnique(); });
        modelBuilder.Entity<ModelRun>(e =>
        {
            e.ToTable("model_run");
            e.HasIndex(x => new { x.DatasetId, x.ReferenceTime, x.CoverageId }).IsUnique();
        });
        modelBuilder.Entity<IngestedFile>(e => { e.ToTable("ingested_file"); e.HasIndex(x => new { x.RunId, x.FileName }).IsUnique(); });

        // The real tile table is range-partitioned by reference_time, which EF Core migrations cannot
        // express, so it is created with SQL in the migration and excluded here.
        modelBuilder.Entity<Tile>(e =>
        {
            e.ToTable("tile", t => t.ExcludeFromMigrations());
            e.HasKey(x => new { x.ReferenceTime, x.RunId, x.ParameterId, x.Block, x.TileY, x.TileX });
        });
        modelBuilder.Entity<BenchTile>(e =>
        {
            e.ToTable("bench_tile");
            e.HasKey(x => new { x.ReferenceTime, x.RunId, x.ParameterId, x.Block, x.TileY, x.TileX });
        });
        modelBuilder.Entity<BenchValue>(e =>
        {
            e.ToTable("bench_value");
            e.HasIndex(x => new { x.RunId, x.ParameterId, x.LeadHour, x.CellI, x.CellJ }).IsUnique();
        });

        modelBuilder.Entity<BenchLatitude>(e => { e.ToTable("bench_latitude"); e.Property(x => x.Id).ValueGeneratedNever(); });
        modelBuilder.Entity<BenchLongitude>(e => { e.ToTable("bench_longitude"); e.Property(x => x.Id).ValueGeneratedNever(); });
        modelBuilder.Entity<BenchPoint>(e =>
        {
            e.ToTable("bench_point");
            e.HasKey(x => new { x.LatitudeId, x.LongitudeId, x.ValidTime });
            e.HasOne<BenchLatitude>().WithMany().HasForeignKey(x => x.LatitudeId);
            e.HasOne<BenchLongitude>().WithMany().HasForeignKey(x => x.LongitudeId);
        });

        // Reference data for the first dataset. Adding another dataset means adding rows here (or at runtime).
        var g = Weather.Core.GlobalGrid.MetOfficeGlobal10km;
        modelBuilder.Entity<Grid>().HasData(new Grid
        {
            Id = 1,
            Code = g.Code,
            Nx = g.Nx,
            Ny = g.Ny,
            Lon0 = g.Lon0,
            Lat0 = g.Lat0,
            DLon = g.DLon,
            DLat = g.DLat
        });
        modelBuilder.Entity<Dataset>().HasData(new Dataset
        {
            Id = 1,
            Code = "global-deterministic-10km",
            Name = "Met Office Global Deterministic 10km",
            Provider = "Met Office",
            Licence = "CC BY-SA 4.0 (British Crown copyright, the Met Office)",
            SourceUri = "s3://met-office-atmospheric-model-data/global-deterministic-10km/",
            GridId = 1
        });
        var ts = Weather.Core.TileScheme.Default;
        modelBuilder.Entity<TileSchemeEntity>().HasData(new TileSchemeEntity
        {
            Id = 1,
            GridId = 1,
            TileNx = ts.TileNx,
            TileNy = ts.TileNy,
            BlockSteps = ts.BlockSteps
        });
        var ml = Weather.Core.BoundingBox.MissionLand;
        modelBuilder.Entity<Coverage>().HasData(
            new Coverage
            {
                Id = 1,
                DatasetId = 1,
                Name = "MissionLand",
                MinLat = ml.MinLat,
                MaxLat = ml.MaxLat,
                MinLon = ml.MinLon,
                MaxLon = ml.MaxLon
            },
            new Coverage { Id = 2, DatasetId = 1, Name = "World", MinLat = -90, MaxLat = 90, MinLon = -180, MaxLon = 180 });
    }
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
