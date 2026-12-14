using Weather.Core;

namespace Weather.ReadHarness;

/// <summary>
/// One storage option, answering the read patterns against the valid-time-keyed tile store.
/// Every answer must be the exact float32 values as stored in the source files.
/// </summary>
public interface IReadBackend
{
    /// <summary>Route segment, e.g. "tiles".</summary>
    string Name { get; }

    /// <summary>One cell, one level, every valid time in [From, To] (point time series / EDR position).</summary>
    Task<Series> ReadSeriesAsync(SeriesQuery query, CancellationToken ct);

    /// <summary>One cell, one valid time, every level (vertical profile). Null if no tile exists at ValidTime.</summary>
    Task<Profile?> ReadProfileAsync(ProfileQuery query, CancellationToken ct);

    /// <summary>A block of cells, one level, one valid time (2D field / EDR area). Null if no tiles exist at ValidTime.</summary>
    Task<Field?> ReadAreaAsync(AreaQuery query, CancellationToken ct);
}

/// <summary>A grid cell: row I, column J on the dataset's global grid.</summary>
public readonly record struct Cell(int I, int J);

public sealed record SeriesQuery(ParameterInfo Parameter, Cell Cell, int LevelIndex, DateTime From, DateTime To);

public sealed record ProfileQuery(ParameterInfo Parameter, Cell Cell, DateTime ValidTime);

public sealed record AreaQuery(ParameterInfo Parameter, CellRange Range, int LevelIndex, DateTime ValidTime);

/// <summary>Values[k] is the value at ValidTimes[k].</summary>
public sealed record Series(DateTime[] ValidTimes, float[] Values);

/// <summary>Values[k] is the value at the parameter's level k.</summary>
public sealed record Profile(float[] Values);

/// <summary>Row-major values: Values[(i - Range.I0) * Range.Cols + (j - Range.J0)].</summary>
public sealed record Field(CellRange Range, float[] Values);
