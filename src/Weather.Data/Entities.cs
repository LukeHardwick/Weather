namespace Weather.Data;

public sealed class Grid
{
    public short Id { get; set; }
    public required string Code { get; set; }
    public string Crs { get; set; } = "EPSG:4326";
    public int Nx { get; set; }
    public int Ny { get; set; }
    public double Lon0 { get; set; }
    public double Lat0 { get; set; }
    public double DLon { get; set; }
    public double DLat { get; set; }
}

public sealed class Dataset
{
    public short Id { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public required string Provider { get; set; }
    public required string Licence { get; set; }
    public required string SourceUri { get; set; }
    public short GridId { get; set; }
    public Grid Grid { get; set; } = null!;
}

public sealed class TileSchemeEntity
{
    public short Id { get; set; }
    public short GridId { get; set; }
    public int TileNx { get; set; }
    public int TileNy { get; set; }
    public int BlockSteps { get; set; }
}

public sealed class Coverage
{
    public short Id { get; set; }
    public short DatasetId { get; set; }
    public required string Name { get; set; }
    public double MinLat { get; set; }
    public double MaxLat { get; set; }
    public double MinLon { get; set; }
    public double MaxLon { get; set; }
}

public sealed class Parameter
{
    public short Id { get; set; }
    public short DatasetId { get; set; }
    /// <summary>Name used in the file key, e.g. temperature_on_pressure_levels, or a derived name such as eastward_wind_on_pressure_levels.</summary>
    public required string Code { get; set; }
    public required string VariableName { get; set; }
    public string? StandardName { get; set; }
    public required string Units { get; set; }
    public string? CellMethods { get; set; }
    /// <summary>single, pressure or height.</summary>
    public required string LevelType { get; set; }
    public float[] Levels { get; set; } = [];
    public bool IsDerived { get; set; }
}

public sealed class ModelRun
{
    public int Id { get; set; }
    public short DatasetId { get; set; }
    public DateTime ReferenceTime { get; set; }
    /// <summary>loading, complete or failed. Readers should only use complete runs.</summary>
    public required string Status { get; set; }
    public short CoverageId { get; set; }
    public int MaxLeadHours { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

public sealed class IngestedFile
{
    public long Id { get; set; }
    public int RunId { get; set; }
    /// <summary>File name only (e.g. 20261202T0600Z-PT0006H00M-temperature_on_pressure_levels.nc).</summary>
    public required string FileName { get; set; }
    public long SizeBytes { get; set; }
    public required string Status { get; set; }
    public string? Error { get; set; }
    public int ReadMs { get; set; }
    public DateTime ProcessedAt { get; set; }
}

/// <summary>
/// One parameter's values for TileNy x TileNx cells, all levels, and the lead times in LeadMinutes.
/// Data holds the float32 values exactly as read, as little-endian bytes (bytea), in [lead][level][y][x] order
/// (see TileScheme.ValueIndex and TileData; in SQL, tile_value and tile_values). Block = lead time / (BlockSteps hours), a fixed window.
/// Stored in a table partitioned by day of ReferenceTime (created by SQL in the migrations).
/// </summary>
public abstract class TileRow
{
    public DateTime ReferenceTime { get; set; }
    public int RunId { get; set; }
    public short ParameterId { get; set; }
    public short Block { get; set; }
    public short TileY { get; set; }
    public short TileX { get; set; }
    public int[] LeadMinutes { get; set; } = [];
    public short LevelCount { get; set; }
    public byte[] Data { get; set; } = [];
}

public sealed class Tile : TileRow;

/// <summary>Same shape as <see cref="Tile"/>, unpartitioned; used only by the EF Core vs COPY benchmarks.</summary>
public sealed class BenchTile : TileRow;

/// <summary>The naive layout: one row per value. Used only by the benchmarks.</summary>
public sealed class BenchValue
{
    public long Id { get; set; }
    public int RunId { get; set; }
    public short ParameterId { get; set; }
    public short LeadHour { get; set; }
    public short CellI { get; set; }
    public short CellJ { get; set; }
    public float Value { get; set; }
}

/// <summary>
/// Reproduces the layout from the team's first attempt, for benchmarking only: latitude and longitude
/// lookup tables, and one row per grid point per time with a composite primary key.
/// </summary>
public sealed class BenchLatitude
{
    public short Id { get; set; }
    public float Value { get; set; }
}

public sealed class BenchLongitude
{
    public short Id { get; set; }
    public float Value { get; set; }
}

public sealed class BenchPoint
{
    public short LatitudeId { get; set; }
    public short LongitudeId { get; set; }
    public DateTime ValidTime { get; set; }
    public float WindSpeed { get; set; }
    public float WindDirection { get; set; }
}
