using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class TileConfiguration : IEntityTypeConfiguration<Tile>
{
    public void Configure(EntityTypeBuilder<Tile> builder)
    {
        // The real tile table is range-partitioned by reference_time and uses per-column LZ4 compression,
        // which EF Core migrations cannot express declaratively. It is created in the dedicated SQL-only
        // AddTilePartitioning migration and excluded from EF-generated table migrations here.
        // Key puts run_id first (review item D10): inside a daily partition run_id determines reference_time,
        // so both per-file DELETEs and lookups by run use the leading prefix. Readers still filter by
        // reference_time to prune partitions.
        builder.ToTable("tile", t => t.ExcludeFromMigrations());
        builder.HasKey(x => new { x.RunId, x.ParameterId, x.LeadMinutes, x.TileY, x.TileX, x.ReferenceTime });
    }
}
