using System.Buffers;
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
    int Nx);

/// <summary>
/// A cropped block of one field backed by a single pooled float buffer.
/// <see cref="LevelSpan"/> and <see cref="Level"/> return [row * Cols + col] floats for a level.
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

    /// <summary>
    /// Returns a <see cref="Memory{T}"/> view over level <paramref name="level"/>'s values.
    /// The returned view is backed by a pooled array and is valid only while this <see cref="FieldSlab"/> is undisposed.
    /// </summary>
    public Memory<float> Level(int level) => GetBuffer(level).AsMemory(level * CellsPerLevel, CellsPerLevel);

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
        if ((uint)level >= (uint)LevelCount)
        {
            throw new ArgumentOutOfRangeException(nameof(level));
        }

        return buffer;
    }
}

/// <summary>Reads Met Office NetCDF-4 files with PureHDF (no native libraries).</summary>
public static class NetCdfFieldReader
{
    private static readonly HashSet<string> CoordinateNames =
    [
        "latitude", "longitude", "latitude_bnds", "longitude_bnds", "bnds", "pressure", "height",
        "time", "time_bnds", "forecast_period", "forecast_period_bnds", "forecast_reference_time",
        "latitude_longitude", "flag"
    ];

    public static FieldInfo ReadInfo(string path)
    {
        using var file = Open(path);
        return file.Info;
    }

    internal static FieldInfo ReadInfo(NativeFile file)
    {
        // The main variable is the one that carries a grid_mapping attribute.
        var dataset = file.Children()
            .OfType<IH5Dataset>()
            .FirstOrDefault(d => !CoordinateNames.Contains(d.Name) && d.AttributeExists("grid_mapping"))
            ?? throw new InvalidDataException("No gridded data variable found.");

        var dims = dataset.Space.Dimensions;
        var levelType = LevelType.SingleLevel;
        float[] levels = [];
        if (dims.Length == 3)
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
            (int)dims[^2],
            (int)dims[^1]);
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
        var nLevels = Math.Max(1, info.Levels.Length);
        var cells = checked(range.Rows * range.Cols);
        var totalFloats = checked(nLevels * cells);

        var buffer = ArrayPool<float>.Shared.Rent(totalFloats);
        try
        {
            // PureHDF's default chunk cache (~1 MB) holds ~16 of these files' 128x128 float chunks, but one row of
            // the global grid spans 20 chunks, so a large selection decompresses the same chunks again and again
            // (whole-world field: ~6.5 s). Sharing one 64 MB cache across all 37 levels kept every level's chunks
            // alive until the whole file finished and promoted them into Gen2 (review item P10).
            // A 4 MB cache holds ~64 chunks (3x one global row band); using a fresh cache per level when chunks do
            // not span levels drops each level's chunks immediately instead of retaining them across the file.
            // If a dataset's chunks span multiple levels, keep a 64 MB shared cache so cross-level chunks don't thrash.
            const int PerLevelCacheSlots = 251;
            const ulong PerLevelCacheBytes = 4 * 1024 * 1024;
            const int SharedCacheSlots = 4099;
            const ulong SharedCacheBytes = 64 * 1024 * 1024;

            var chunksSpanLevels = info.LevelType != LevelType.SingleLevel
                && dataset.Layout.Chunks is { Length: > 0 } chunks
                && chunks[0] > 1;
            H5DatasetAccess? sharedAccess = chunksSpanLevels
                ? new H5DatasetAccess(ChunkCache: new SimpleReadingChunkCache(SharedCacheSlots, SharedCacheBytes))
                : null;

            for (var k = 0; k < nLevels; k++)
            {
                var access = sharedAccess
                    ?? new H5DatasetAccess(ChunkCache: new SimpleReadingChunkCache(PerLevelCacheSlots, PerLevelCacheBytes));
                Selection selection = info.LevelType == LevelType.SingleLevel
                    ? new HyperslabSelection(2, [(ulong)range.I0, (ulong)range.J0], [(ulong)range.Rows, (ulong)range.Cols])
                    : new HyperslabSelection(3, [(ulong)k, (ulong)range.I0, (ulong)range.J0], [1, (ulong)range.Rows, (ulong)range.Cols]);
                dataset.Read(access, buffer.AsSpan(k * cells, cells), fileSelection: selection, memoryDims: [(ulong)cells]);
            }

            return new FieldSlab(info, range, nLevels, cells, buffer);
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
        _file.Dispose();
        _accessor.Dispose();
        _mmf.Dispose();
    }
}
