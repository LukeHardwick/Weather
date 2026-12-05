using Weather.Core;

namespace Weather.ReadHarness;

/// <summary>
/// One storage option, answering the four read patterns. Each backend is free to store data however it likes;
/// the harness only fixes the questions and the shape of the answers, so backends can be compared like for like.
/// Every answer must be the exact float32 values as stored in the source files.
/// </summary>
public interface IReadBackend
{
    /// <summary>Route segment, e.g. "tiles".</summary>
    string Name { get; }

    /// <summary>One cell, one level, every lead time of the run (point time series / EDR position).</summary>
    Task<Series> ReadSeriesAsync(SeriesQuery query, CancellationToken ct);

    /// <summary>One cell, one lead time, every level (vertical profile). Null if the run has no such lead.</summary>
    Task<Profile?> ReadProfileAsync(ProfileQuery query, CancellationToken ct);

    /// <summary>A block of cells, one level, one lead time (2D field / EDR area). Null if the run has no such lead.</summary>
    Task<Field?> ReadAreaAsync(AreaQuery query, CancellationToken ct);
}

/// <summary>A grid cell: row I, column J on the dataset's global grid.</summary>
public readonly record struct Cell(int I, int J);

public sealed record SeriesQuery(RunInfo Run, ParameterInfo Parameter, Cell Cell, int LevelIndex);

public sealed record ProfileQuery(RunInfo Run, ParameterInfo Parameter, Cell Cell, int LeadMinutes);

public sealed record AreaQuery(RunInfo Run, ParameterInfo Parameter, CellRange Range, int LevelIndex, int LeadMinutes);

/// <summary>Values[k] is the value at LeadMinutes[k].</summary>
public sealed record Series(int[] LeadMinutes, float[] Values);

/// <summary>Values[k] is the value at the parameter's level k.</summary>
public sealed record Profile(float[] Values);

/// <summary>Row-major values: Values[(i - Range.I0) * Range.Cols + (j - Range.J0)].</summary>
public sealed record Field(CellRange Range, float[] Values);
