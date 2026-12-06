namespace Weather.Data;

/// <summary>Same shape as <see cref="Tile"/>, unpartitioned; used only by the EF Core vs COPY benchmarks.</summary>
public sealed class BenchTile : TileRow;
