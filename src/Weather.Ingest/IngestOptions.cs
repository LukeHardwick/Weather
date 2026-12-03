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

    /// <summary>Skip files with a longer lead time; null loads every file found.</summary>
    [Range(0, 168)]
    public int? MaxLeadHours { get; set; }

    /// <summary>Parameter codes to load; empty loads all. Wind u/v codes pull in their speed and direction files.</summary>
    public IList<string> Parameters { get; init; } = [];

    public int EffectiveConcurrency => Concurrency > 0 ? Concurrency : Environment.ProcessorCount;
}
