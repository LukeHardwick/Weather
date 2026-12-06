using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class ModelRunConfiguration : IEntityTypeConfiguration<ModelRun>
{
    public void Configure(EntityTypeBuilder<ModelRun> builder)
    {
        builder.ToTable("model_run");
        builder.HasIndex(x => new { x.DatasetId, x.ReferenceTime, x.CoverageId }).IsUnique();
        builder.HasOne<Dataset>()
            .WithMany()
            .HasForeignKey(x => x.DatasetId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Coverage>()
            .WithMany()
            .HasForeignKey(x => x.CoverageId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
