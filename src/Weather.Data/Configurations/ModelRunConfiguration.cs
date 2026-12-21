using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class ModelRunConfiguration : IEntityTypeConfiguration<ModelRun>
{
    public void Configure(EntityTypeBuilder<ModelRun> builder)
    {
        builder.ToTable("model_run", t => t.HasCheckConstraint("ck_model_run",
            "max_lead_hours >= 0 AND status IN ('loading','partial','complete','failed')"));
        builder.HasIndex(x => x.CoverageId);
        builder.HasAlternateKey(x => new { x.DatasetId, x.ReferenceTime, x.CoverageId });
        builder.HasOne<Dataset>()
            .WithMany()
            .HasForeignKey(x => x.DatasetId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Coverage>()
            .WithMany()
            .HasForeignKey(x => new { x.DatasetId, x.CoverageId })
            .HasPrincipalKey(x => new { x.DatasetId, x.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class ExpectedFileConfiguration : IEntityTypeConfiguration<ExpectedFile>
{
    public void Configure(EntityTypeBuilder<ExpectedFile> builder)
    {
        builder.ToTable("expected_file");
        builder.HasKey(x => new { x.RunId, x.FileName });
        builder.HasOne<ModelRun>().WithMany(x => x.ExpectedFiles).HasForeignKey(x => x.RunId);
    }
}
