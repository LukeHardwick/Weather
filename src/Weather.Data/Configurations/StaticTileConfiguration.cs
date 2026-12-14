using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class StaticTileConfiguration : IEntityTypeConfiguration<StaticTile>
{
    public void Configure(EntityTypeBuilder<StaticTile> builder)
    {
        builder.ToTable("static_tile");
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
