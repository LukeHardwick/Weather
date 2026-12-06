using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Weather.Core;

namespace Weather.Data.Configurations;

public sealed class GridConfiguration : IEntityTypeConfiguration<Grid>
{
    public void Configure(EntityTypeBuilder<Grid> builder)
    {
        builder.ToTable("grid");
        builder.HasIndex(x => x.Code).IsUnique();

        var g = GlobalGrid.MetOfficeGlobal10km;
        builder.HasData(new Grid
        {
            Id = 1,
            Code = g.Code,
            LongitudeCount = g.LongitudeCount,
            LatitudeCount = g.LatitudeCount,
            OriginLongitude = g.OriginLongitude,
            OriginLatitude = g.OriginLatitude,
            LongitudeStep = g.LongitudeStep,
            LatitudeStep = g.LatitudeStep
        });
    }
}
