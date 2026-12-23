using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class ParameterConfiguration : IEntityTypeConfiguration<Parameter>
{
    public void Configure(EntityTypeBuilder<Parameter> builder)
    {
        builder.ToTable("parameter", t => t.HasCheckConstraint("ck_parameter",
            "(level_type = 'single' AND cardinality(levels) = 0) OR (level_type IN ('pressure','height') AND cardinality(levels) > 0)"));
        builder.HasIndex(x => new { x.DatasetId, x.Code }).IsUnique();
        builder.HasOne<Dataset>()
            .WithMany()
            .HasForeignKey(x => x.DatasetId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
