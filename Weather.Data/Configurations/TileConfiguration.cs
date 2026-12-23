using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class TileConfiguration : IEntityTypeConfiguration<Tile>
{
    public void Configure(EntityTypeBuilder<Tile> builder)
    {
        // The real tile table is range-partitioned by valid_time and uses per-column LZ4 compression,
        // which EF Core migrations cannot express declaratively. Its partitioned DDL is managed in migrations
        // and excluded from EF-generated table migrations here.
        // Key puts (coverage_id, parameter_id, valid_time) first so per-file deletes, single-hour lookups,
        // and valid_time range queries all use the leading prefix, while valid_time prunes daily partitions.
        builder.ToTable("tile", t => t.ExcludeFromMigrations());
        builder.HasKey(x => new { x.CoverageId, x.ParameterId, x.ValidTime, x.TileY, x.TileX });

        // COPY writes tiles before publication. This is a query relationship only, with no database FK.
        // ReferenceTime identifies the winner and must be checked separately when reading.
        builder.HasOne(t => t.Availability).WithMany()
            .HasForeignKey(t => new { t.CoverageId, t.ParameterId, t.ValidTime })
            .OnDelete(DeleteBehavior.Restrict);
    }
}
