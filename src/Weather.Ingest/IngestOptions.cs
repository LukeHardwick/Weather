using System.ComponentModel.DataAnnotations;

namespace Weather.Ingest;

/// <summary>Bound from the "Ingest" configuration section; command-line options override it.</summary>
public sealed class IngestOptions
{
    public const string Section = "Ingest";

    /// <summary>Name of a row in the coverage table, e.g. MissionLand or World.</summary>
    [Required]
    public string Coverage { get; set; } = "MissionLand";

    /// <summary>Files decoded at the same time; 0 means one per processor.</summary>
    [Range(0, 256)]
    public int Concurrency { get; set; }

    /// <summary>Concurrent PostgreSQL writers; 0 defaults to min(4, <see cref="EffectiveConcurrency"/>).</summary>
    [Range(0, 64)]
    public int DbWriters { get; set; }

    /// <summary>Skip files with a longer lead time; null loads every file found.</summary>
    [Range(0, 168)]
    public int? MaxLeadHours { get; set; }

    /// <summary>Parameter codes to load; empty loads all.</summary>
    public IList<string> Parameters { get; init; } = [];

    /// <summary>
    /// Run VACUUM (FREEZE, ANALYZE) on the day's tile partition immediately after a completed load (review item D7).
    /// Freezing before a checkpoint writes ~97-98% less WAL than freezing later.
    /// </summary>
    public bool FreezeAfterLoad { get; set; } = true;

    public int EffectiveConcurrency => Concurrency > 0 ? Concurrency : Environment.ProcessorCount;
    public int EffectiveDbWriters => DbWriters > 0 ? DbWriters : Math.Min(4, EffectiveConcurrency);
}
