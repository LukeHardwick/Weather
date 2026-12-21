using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Weather.Core;

namespace Weather.Data.Configurations;

public sealed class TileSchemeConfiguration : IEntityTypeConfiguration<TileSchemeEntity>
{
    public void Configure(EntityTypeBuilder<TileSchemeEntity> builder)
    {
        builder.ToTable("tile_scheme", t => t.HasCheckConstraint("ck_tile_scheme",
            "tile_width = 32 AND tile_height = 32"));
        builder.HasOne<Grid>()
            .WithMany()
            .HasForeignKey(x => x.GridId)
            .OnDelete(DeleteBehavior.Restrict);

        var ts = TileScheme.Default;
        builder.HasData(new TileSchemeEntity
        {
            Id = 1,
            GridId = 1,
            TileWidth = ts.TileWidth,
            TileHeight = ts.TileHeight
        });
    }
}
