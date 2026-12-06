using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class DatasetConfiguration : IEntityTypeConfiguration<Dataset>
{
    public void Configure(EntityTypeBuilder<Dataset> builder)
    {
        builder.ToTable("dataset");
        builder.HasIndex(x => x.Code).IsUnique();
        builder.HasOne(x => x.Grid)
            .WithMany()
            .HasForeignKey(x => x.GridId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasData(new Dataset
        {
            Id = 1,
            Code = "global-deterministic-10km",
            Name = "Met Office Global Deterministic 10km",
            Provider = "Met Office",
            Licence = "CC BY-SA 4.0 (British Crown copyright, the Met Office)",
            SourceUri = "s3://met-office-atmospheric-model-data/global-deterministic-10km/",
            GridId = 1
        });
    }
}
