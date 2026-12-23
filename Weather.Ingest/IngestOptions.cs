using System.ComponentModel.DataAnnotations;

namespace Weather.Ingest;

/// <summary>
/// Bound from the "Ingest" configuration section in appsettings.json, user secrets, and environment variables
/// (<c>Ingest__*</c>).
/// Operational default (in <c>appsettings.json</c>) is <c>MinLeadHours = 1, MaxLeadHours = 6</c> for the four
/// daily 6-hourly Met Office runs (00Z/06Z/12Z/18Z), plus an automatic T+0 carveout for static terrain
/// (<c>height_of_orography</c>). See <c>docs/time-and-lead-window.md</c> for why ingest starts at T+1.
/// </summary>
public sealed class IngestOptions : IValidatableObject
{
    public const string Section = "Ingest";
    internal const int ForecastHorizonHours = 7 * 24;

    /// <summary>Name of a row in the coverage table, e.g. MissionLand or World.</summary>
    [Required]
    public string Coverage { get; set; } = "MissionLand";

    /// <summary>Files decoded at the same time; 0 means one per processor.</summary>
    [Range(0, 256)]
    public int Concurrency { get; set; }

    /// <summary>
    /// Skip dynamic files with a shorter lead time (hours); null applies no lower bound.
    /// Set to 1 in appsettings.json to avoid T+0 gaps on the 10 interval/accumulated parameters and model spin-up.
    /// Static parameters (<c>height_of_orography</c>) are always carved out from T+0.
    /// </summary>
    [Range(0, ForecastHorizonHours)]
    public int? MinLeadHours { get; set; }

    /// <summary>Skip dynamic files with a longer lead time (hours); null loads every lead found.</summary>
    [Range(0, ForecastHorizonHours)]
    public int? MaxLeadHours { get; set; }

    /// <summary>Parameter codes to load; empty loads all.</summary>
    public IList<string> Parameters { get; init; } = [];

    /// <summary>
    /// Run VACUUM (FREEZE, ANALYZE) on touched daily tile partitions immediately after a completed load.
    /// Freezing before a checkpoint writes ~97-98% less WAL than freezing later.
    /// </summary>
    public bool FreezeAfterLoad { get; set; } = true;

    public int EffectiveConcurrency => Concurrency > 0 ? Concurrency : Environment.ProcessorCount;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MinLeadHours is { } min && MaxLeadHours is { } max && min > max)
        {
            yield return new ValidationResult(
                $"MinLeadHours ({min}) must be less than or equal to MaxLeadHours ({max}).",
                [nameof(MinLeadHours), nameof(MaxLeadHours)]);
        }
    }
}
