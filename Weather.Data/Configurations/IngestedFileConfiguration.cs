using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class IngestedFileConfiguration : IEntityTypeConfiguration<IngestedFile>
{
    public void Configure(EntityTypeBuilder<IngestedFile> builder)
    {
        builder.ToTable("ingested_file", t => t.HasCheckConstraint("ck_ingested_file",
            "size_bytes >= 0 AND ((status = 'failed' AND error IS NOT NULL AND source_sha256 IS NULL) OR (status IN ('ok','superseded') AND error IS NULL AND source_sha256 IS NOT NULL AND source_sha256 ~ '^[0-9A-F]{64}$'))"));
        builder.HasIndex(x => new { x.RunId, x.FileName }).IsUnique();
        builder.HasOne<ModelRun>()
            .WithMany()
            .HasForeignKey(x => x.RunId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
