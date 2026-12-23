using System.Buffers;
using System.Collections.Frozen;
using System.IO.MemoryMappedFiles;
using PureHDF;
using PureHDF.Selections;
using PureHDF.VOL.Native;

namespace Weather.Core;

public enum LevelType { SingleLevel, Pressure, Height }

public static class LevelTypeExtensions
{
    /// <summary>The name stored in parameter.level_type.</summary>
    public static string ToDbName(this LevelType t) => t switch
    {
        LevelType.SingleLevel => "single",
        LevelType.Pressure => "pressure",
        LevelType.Height => "height",
        _ => throw new ArgumentOutOfRangeException(nameof(t), t, null)
    };
}

/// <summary>Metadata of the main data variable in a Met Office NetCDF file.</summary>
public sealed record FieldInfo(
    string VariableName,
    string? StandardName,
    string? LongName,
    string Units,
    string? CellMethods,
    LevelType LevelType,
    float[] Levels,
    int Ny,
    int Nx)
{
    public int LevelCount => Math.Max(1, Levels.Length);
}

/// <summary>
/// A cropped block of one field backed by a single pooled float buffer.
/// <see cref="LevelSpan"/> returns [row * Cols + col] floats for a level.
/// Dispose to return the buffer to <see cref="ArrayPool{T}.Shared"/>.
/// </summary>
public sealed class FieldSlab : IDisposable
{
    private float[]? _buffer;

    internal FieldSlab(FieldInfo info, CellRange range, int levelCount, int cellsPerLevel, float[] buffer)
    {
        Info = info;
        Range = range;
        LevelCount = levelCount;
        CellsPerLevel = cellsPerLevel;
        _buffer = buffer;
    }

    public FieldInfo Info { get; }
    public CellRange Range { get; }
    public int LevelCount { get; }
    public int CellsPerLevel { get; }

    public Span<float> LevelSpan(int level) => GetBuffer(level).AsSpan(level * CellsPerLevel, CellsPerLevel);

    public void Dispose()
    {
        var buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is not null)
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private float[] GetBuffer(int level)
    {
        var buffer = _buffer;
        ObjectDisposedException.ThrowIf(buffer is null, this);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)level, (uint)LevelCount);
        return buffer;
    }
}

/// <summary>Reads Met Office NetCDF-4 files with PureHDF (no native libraries).</summary>
public static class NetCdfFieldReader
{
    private static readonly FrozenSet<string> CoordinateNames =
    [
        "latitude", "longitude", "latitude_bnds", "longitude_bnds", "bnds", "pressure", "height",
        "time", "time_bnds", "forecast_period", "forecast_period_bnds", "forecast_reference_time",
        "latitude_longitude", "flag"
    ];

    internal static FieldInfo ReadInfo(NativeFile file)
    {
        // The main variable is the one that carries a grid_mapping attribute.
        var dataset = file.Children()
            .OfType<IH5Dataset>()
            .SingleOrDefault(candidate => !CoordinateNames.Contains(candidate.Name) && candidate.AttributeExists("grid_mapping"))
            ?? throw new InvalidDataException("No gridded data variable found.");

        var dimensions = dataset.Space.Dimensions;
        if (dimensions.Length is not (2 or 3) || dimensions[^2] > int.MaxValue || dimensions[^1] > int.MaxValue)
        {
            throw new InvalidDataException("Unsupported field dimensions.");
        }

        var levelType = LevelType.SingleLevel;
        float[] levels = [];
        if (dimensions.Length == 3)
        {
            if (file.LinkExists("pressure")) { levelType = LevelType.Pressure; levels = file.Dataset("pressure").Read<float[]>(); }
            else if (file.LinkExists("height")) { levelType = LevelType.Height; levels = file.Dataset("height").Read<float[]>(); }
            else
            {
                throw new InvalidDataException($"3D variable {dataset.Name} has no pressure or height coordinate.");
            }
        }

        return new FieldInfo(
            dataset.Name!,
            StringAttr(dataset, "standard_name"),
            StringAttr(dataset, "long_name"),
            StringAttr(dataset, "units") ?? "",
            StringAttr(dataset, "cell_methods"),
            levelType,
            levels,
            (int)dimensions[^2],
            (int)dimensions[^1]);
    }

    /// <summary>Opens a Met Office NetCDF-4 file memory-mapped for reading one or more bands.</summary>
    public static NetCdfFile Open(string path)
    {
        if (new FileInfo(path).Length == 0)
        {
            throw new InvalidDataException($"File '{path}' is empty.");
        }

        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        NativeFile? file = null;
        try
        {
            mmf = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            file = H5File.Open(accessor);
            var info = ReadInfo(file);
            return new NetCdfFile(mmf, accessor, file, info);
        }
        catch
        {
            file?.Dispose();
            accessor?.Dispose();
            mmf?.Dispose();
            throw;
        }
    }

    /// <summary>Reads the given rows/columns (all levels) of the main variable.</summary>
    public static FieldSlab ReadSlab(string path, CellRange range)
    {
        using var file = Open(path);
        return file.ReadSlab(range);
    }

    internal static FieldSlab ReadSlab(NativeFile file, FieldInfo info, CellRange range)
    {
        if (range.I0 < 0 || range.J0 < 0 || range.Rows <= 0 || range.Cols <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(range), "Cell range must have non-negative origin and positive dimensions.");
        }

        var dataset = (NativeDataset)file.Dataset(info.VariableName);
        var levelCount = info.LevelCount;
        var cellsPerLevel = checked(range.Rows * range.Cols);
        var totalFloats = checked(levelCount * cellsPerLevel);

        var buffer = ArrayPool<float>.Shared.Rent(totalFloats);
        try
        {
            // A 4 MB chunk cache holds ~64 128x128 float chunks (~3x one global row band); using a fresh cache
            // per level drops each level's chunks immediately instead of promoting them into Gen2.
            const int PerLevelCacheSlots = 251;
            const ulong PerLevelCacheBytes = 4 * 1024 * 1024;

            for (var levelIndex = 0; levelIndex < levelCount; levelIndex++)
            {
                var datasetAccess = new H5DatasetAccess(ChunkCache: new SimpleReadingChunkCache(PerLevelCacheSlots, PerLevelCacheBytes));
                Selection selection = info.LevelType == LevelType.SingleLevel
                    ? new HyperslabSelection(2, [(ulong)range.I0, (ulong)range.J0], [(ulong)range.Rows, (ulong)range.Cols])
                    : new HyperslabSelection(3, [(ulong)levelIndex, (ulong)range.I0, (ulong)range.J0], [1, (ulong)range.Rows, (ulong)range.Cols]);
                dataset.Read(datasetAccess, buffer.AsSpan(levelIndex * cellsPerLevel, cellsPerLevel), fileSelection: selection, memoryDims: [(ulong)cellsPerLevel]);
            }

            return new FieldSlab(info, range, levelCount, cellsPerLevel, buffer);
        }
        catch
        {
            ArrayPool<float>.Shared.Return(buffer);
            throw;
        }
    }

    private static string? StringAttr(IH5Object obj, string name) =>
        obj.AttributeExists(name) ? obj.Attribute(name).Read<string>() : null;
}

/// <summary>An open memory-mapped Met Office NetCDF-4 file that can read multiple cell-range bands without reopening.</summary>
public sealed class NetCdfFile : IDisposable
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private readonly NativeFile _file;

    internal NetCdfFile(MemoryMappedFile mmf, MemoryMappedViewAccessor accessor, NativeFile file, FieldInfo info)
    {
        _mmf = mmf;
        _accessor = accessor;
        _file = file;
        Info = info;
    }

    public FieldInfo Info { get; }

    public FieldSlab ReadSlab(CellRange range) => NetCdfFieldReader.ReadSlab(_file, Info, range);

    public void Dispose()
    {
        using (_mmf)
        using (_accessor)
        {
            _file.Dispose();
        }
    }
}
