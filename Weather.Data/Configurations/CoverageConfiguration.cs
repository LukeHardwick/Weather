using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Weather.Core;

namespace Weather.Data.Configurations;

public sealed class CoverageConfiguration : IEntityTypeConfiguration<Coverage>
{
    public void Configure(EntityTypeBuilder<Coverage> builder)
    {
        builder.ToTable("coverage", t => t.HasCheckConstraint("ck_coverage",
            "min_latitude >= -90 AND max_latitude <= 90 AND min_latitude <= max_latitude AND min_longitude >= -180 AND max_longitude <= 180 AND min_longitude <= max_longitude"));
        builder.HasIndex(x => new { x.DatasetId, x.Name }).IsUnique();
        builder.HasOne(x => x.Dataset)
            .WithMany()
            .HasForeignKey(x => x.DatasetId)
            .OnDelete(DeleteBehavior.Restrict);

        var missionLand = BoundingBox.MissionLand;
        builder.HasData(
            new Coverage
            {
                Id = 1,
                DatasetId = 1,
                Name = "MissionLand",
                MinLatitude = missionLand.MinLatitude,
                MaxLatitude = missionLand.MaxLatitude,
                MinLongitude = missionLand.MinLongitude,
                MaxLongitude = missionLand.MaxLongitude
            },
            new Coverage
            {
                Id = 2,
                DatasetId = 1,
                Name = "World",
                MinLatitude = -90,
                MaxLatitude = 90,
                MinLongitude = -180,
                MaxLongitude = 180
            });
    }
}
