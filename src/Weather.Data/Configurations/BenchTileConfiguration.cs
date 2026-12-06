using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class BenchTileConfiguration : IEntityTypeConfiguration<BenchTile>
{
    public void Configure(EntityTypeBuilder<BenchTile> builder)
    {
        builder.ToTable("bench_tile");
        builder.HasKey(x => new { x.RunId, x.ParameterId, x.Block, x.TileY, x.TileX, x.ReferenceTime });
    }
}
