using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Weather.Core;

namespace Weather.Data.Configurations;

public sealed class CoverageConfiguration : IEntityTypeConfiguration<Coverage>
{
    public void Configure(EntityTypeBuilder<Coverage> builder)
    {
        builder.ToTable("coverage");
        builder.HasIndex(x => new { x.DatasetId, x.Name }).IsUnique();
        builder.HasOne<Dataset>()
            .WithMany()
            .HasForeignKey(x => x.DatasetId)
            .OnDelete(DeleteBehavior.Restrict);

        var ml = BoundingBox.MissionLand;
        builder.HasData(
            new Coverage
            {
                Id = 1,
                DatasetId = 1,
                Name = "MissionLand",
                MinLatitude = ml.MinLatitude,
                MaxLatitude = ml.MaxLatitude,
                MinLongitude = ml.MinLongitude,
                MaxLongitude = ml.MaxLongitude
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
