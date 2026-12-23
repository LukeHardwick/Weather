using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class AvailabilityConfiguration :
    IEntityTypeConfiguration<FieldAvailability>, IEntityTypeConfiguration<StaticAvailability>
{
    public void Configure(EntityTypeBuilder<FieldAvailability> builder)
    {
        ConfigurePublication(builder, "field_availability");
        builder.HasKey(x => new { x.CoverageId, x.ParameterId, x.ValidTime });
        builder.ToTable(t => t.HasCheckConstraint("ck_field_time", """
            valid_time >= reference_time AND (
                (interval_start IS NULL AND interval_end IS NULL) OR
                (interval_start IS NOT NULL AND interval_end IS NOT NULL AND
                 interval_start >= reference_time AND interval_start < interval_end AND interval_end = valid_time))
            """));
    }

    public void Configure(EntityTypeBuilder<StaticAvailability> builder)
    {
        ConfigurePublication(builder, "static_availability");
        builder.HasKey(x => new { x.CoverageId, x.ParameterId });
    }

    private static void ConfigurePublication<T>(EntityTypeBuilder<T> builder, string table) where T : PublishedField
    {
        builder.ToTable(table, t => t.HasCheckConstraint($"ck_{table}_metadata",
            "tile_count > 0 AND level_count > 0 AND source_sha256 ~ '^[0-9A-F]{64}$'"));
        builder.HasOne<ModelRun>().WithMany()
            .HasForeignKey(x => new { x.DatasetId, x.ReferenceTime, x.CoverageId })
            .HasPrincipalKey(x => new { x.DatasetId, x.ReferenceTime, x.CoverageId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(x => x.Parameter).WithMany()
            .HasForeignKey(x => new { x.DatasetId, x.ParameterId })
            .HasPrincipalKey(x => new { x.DatasetId, x.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}
