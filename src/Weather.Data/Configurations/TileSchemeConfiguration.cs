using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Weather.Core;

namespace Weather.Data.Configurations;

public sealed class TileSchemeConfiguration : IEntityTypeConfiguration<TileSchemeEntity>
{
    public void Configure(EntityTypeBuilder<TileSchemeEntity> builder)
    {
        builder.ToTable("tile_scheme");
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
            TileHeight = ts.TileHeight,
            BlockHours = ts.BlockHours
        });
    }
}
