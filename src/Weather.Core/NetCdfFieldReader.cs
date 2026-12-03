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

/// <summary>A cropped block of one field: Values[level][row * Cols + col] for the rows/cols in Range.</summary>
public sealed record FieldSlab(FieldInfo Info, CellRange Range, float[][] Values);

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
        using var file = H5File.OpenRead(path);
        return ReadInfo(file);
    }

    private static FieldInfo ReadInfo(PureHDF.VOL.Native.NativeFile file)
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

    /// <summary>Reads the given rows/columns (all levels) of the main variable.</summary>
    public static FieldSlab ReadSlab(string path, CellRange range)
    {
        using var file = H5File.OpenRead(path);
        return ReadSlab(file, range);
    }

    private static FieldSlab ReadSlab(PureHDF.VOL.Native.NativeFile file, CellRange range)
    {
        var info = ReadInfo(file);
        var dataset = (NativeDataset)file.Dataset(info.VariableName);
        var nLevels = Math.Max(1, info.Levels.Length);
        var cells = range.Rows * range.Cols;
        var values = new float[nLevels][];

        // PureHDF's default chunk cache (~1 MB) holds ~16 of these files' 128x128 float chunks, but one row of
        // the global grid spans 20 chunks, so a large selection decompresses the same chunks again and again
        // (whole-world field: ~6.5 s). A 64 MB cache makes it ~60 ms and does not slow small reads.
        var access = new H5DatasetAccess(ChunkCache: new SimpleReadingChunkCache(4099, 64 * 1024 * 1024));

        for (var k = 0; k < nLevels; k++)
        {
            Selection selection = info.LevelType == LevelType.SingleLevel
                ? new HyperslabSelection(2, [(ulong)range.I0, (ulong)range.J0], [(ulong)range.Rows, (ulong)range.Cols])
                : new HyperslabSelection(3, [(ulong)k, (ulong)range.I0, (ulong)range.J0], [1, (ulong)range.Rows, (ulong)range.Cols]);
            values[k] = dataset.Read<float[]>(access, selection, memoryDims: [(ulong)cells]);
        }

        return new FieldSlab(info, range, values);
    }

    private static string? StringAttr(IH5Object obj, string name) =>
        obj.AttributeExists(name) ? obj.Attribute(name).Read<string>() : null;
}
