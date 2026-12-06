using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class ParameterConfiguration : IEntityTypeConfiguration<Parameter>
{
    public void Configure(EntityTypeBuilder<Parameter> builder)
    {
        builder.ToTable("parameter");
        builder.HasIndex(x => new { x.DatasetId, x.Code }).IsUnique();
        builder.HasOne<Dataset>()
            .WithMany()
            .HasForeignKey(x => x.DatasetId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
