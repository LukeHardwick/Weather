using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Weather.Data.Configurations;

public sealed class BenchValueConfiguration : IEntityTypeConfiguration<BenchValue>
{
    public void Configure(EntityTypeBuilder<BenchValue> builder)
    {
        builder.ToTable("bench_value");
        builder.HasIndex(x => new { x.RunId, x.ParameterId, x.LeadHour, x.LatitudeIndex, x.LongitudeIndex }).IsUnique();
    }
}
