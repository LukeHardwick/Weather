using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Weather.Core;

namespace Weather.Data.Configurations;

public sealed class GridConfiguration : IEntityTypeConfiguration<Grid>
{
    public void Configure(EntityTypeBuilder<Grid> builder)
    {
        builder.ToTable("grid", t => t.HasCheckConstraint("ck_grid",
            "longitude_count > 0 AND latitude_count > 0 AND longitude_step > 0 AND latitude_step > 0"));
        builder.HasIndex(x => x.Code).IsUnique();

        builder.HasData(new Grid
        {
            Id = 1,
            Code = GlobalGrid.Code,
            LongitudeCount = GlobalGrid.LongitudeCount,
            LatitudeCount = GlobalGrid.LatitudeCount,
            OriginLongitude = GlobalGrid.OriginLongitude,
            OriginLatitude = GlobalGrid.OriginLatitude,
            LongitudeStep = GlobalGrid.LongitudeStep,
            LatitudeStep = GlobalGrid.LatitudeStep
        });
    }
}
