using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class StaticTileConfiguration : IEntityTypeConfiguration<StaticTile>
{
    public void Configure(EntityTypeBuilder<StaticTile> builder)
    {
        builder.ToTable("static_tile", t => t.HasCheckConstraint("ck_static_tile",
            "tile_x >= 0 AND tile_y >= 0 AND level_count > 0 AND octet_length(data) IN (2056 * level_count, 4096 * level_count)"));
        builder.HasKey(x => new { x.CoverageId, x.ParameterId, x.TileY, x.TileX });
        builder.HasOne<Coverage>()
            .WithMany()
            .HasForeignKey(x => x.CoverageId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Parameter>()
            .WithMany()
            .HasForeignKey(x => x.ParameterId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
