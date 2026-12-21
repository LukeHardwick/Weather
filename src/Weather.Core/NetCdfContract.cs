using System.Buffers.Binary;
using System.Collections.Immutable;
using PureHDF;

namespace Weather.Core;

public sealed record VerticalCoordinate(ImmutableArray<float> Values, string Unit);
public sealed record MissingValue(string Name, string Value);

public sealed record FieldDefinition(
    ImmutableArray<int> LeadHours, int? IntervalSeconds, string VariableName, string? StandardName,
    string? LongName, string Units, string? CellMethods, string LevelType, ImmutableArray<ulong> Dims,
    VerticalCoordinate? Height, VerticalCoordinate? Pressure, ImmutableArray<MissingValue> Missing)
{
    public bool IsStatic => LeadHours is [0];
    public int LevelCount => Math.Max(1, Levels.Length);

    public bool SupportsLead(int hours, bool subset)
    {
        if (LeadHours.Contains(hours))
        {
            return true;
        }

        if (!subset || IsStatic)
        {
            return false;
        }

        // Only instantaneous fields have analyses. Longer forecasts follow the manifest cadence.
        return hours == 0 ? IntervalSeconds is null : hours > 6 && hours % LeadHours[0] == 0;
    }

    public ImmutableArray<float> Levels => LevelType switch
    {
        "single" => [],
        "pressure" => Pressure!.Values,
        "height" => Height!.Values,
        _ => throw new InvalidDataException($"Unsupported level type {LevelType}")
    };
}

/// <summary>The NetCDF-4 profile observed in the versioned Met Office global fixture.</summary>
public static class NetCdfContract
{
    private const string Epoch = "seconds since 1970-01-01 00:00:00";

    public static void Validate(Stream stream, MetOfficeFileName key, FieldDefinition expected)
    {
        // PureHDF can read metadata even if the last data chunks have not arrived.
        Span<byte> header = stackalloc byte[36];
        stream.ReadExactly(header);
        Require(header[0] == 0x89 && header[1..8].SequenceEqual("HDF\r\n\u001a\n"u8) && header[8] is 2 or 3 &&
            header[9] == 8 && header[10] == 8 && header[11] == 0, "unsupported or unclosed HDF5 superblock");
        Require(BinaryPrimitives.ReadUInt64LittleEndian(header[28..]) == (ulong)stream.Length, "truncated or extended HDF5 file");
        stream.Position = 0;
        using var file = H5File.Open(stream, leaveOpen: true);
        var info = NetCdfFieldReader.ReadInfo(file);
        ValidateField(info, expected);
        var data = file.Dataset(info.VariableName);
        Require(data.Space.Dimensions.SequenceEqual(expected.Dims), "dimensions");
        RequireFloat(data);
        Require(Attr(data, "grid_mapping") == "latitude_longitude" &&
            Attr(file.Dataset("latitude_longitude"), "grid_mapping_name") == "latitude_longitude", "grid mapping");
        Require(!data.AttributeExists("scale_factor") && !data.AttributeExists("add_offset"), "unsupported scaling");
        foreach (var name in new[] { "_FillValue", "missing_value" })
        {
            var marker = expected.Missing.SingleOrDefault(m => m.Name == name);
            Require(data.AttributeExists(name) == (marker is not null), name);
            if (marker is not null)
            {
                Require(marker.Value == "NaN" && float.IsNaN(data.Attribute(name).Read<float>()), name);
            }
        }

        var grid = GlobalGrid.MetOfficeGlobal10km;
        Axis("latitude", "degrees_north", grid.LatitudeCount, grid.Lat);
        Axis("longitude", "degrees_east", grid.LongitudeCount, grid.Lon);
        Vertical("pressure", expected.Pressure);
        Vertical("height", expected.Height);
        Time("forecast_reference_time", new DateTimeOffset(key.ReferenceTime).ToUnixTimeSeconds(), null);
        Time("time", new DateTimeOffset(key.ValidTime).ToUnixTimeSeconds(), expected.IntervalSeconds);
        Time("forecast_period", key.LeadMinutes * 60L, expected.IntervalSeconds);

        void Axis(string name, string unit, int count, Func<int, double> centre)
        {
            var axis = file.Dataset(name);
            RequireFloat(axis);
            Require(Attr(axis, "units") == unit && axis.Space.Dimensions.SequenceEqual([(ulong)count]), name);
            ValidateAxis(axis.Read<float[]>(), count, centre, name);
        }

        void Vertical(string name, VerticalCoordinate? coordinate)
        {
            Require(file.LinkExists(name) == (coordinate is not null), name);
            if (coordinate is null)
            {
                return;
            }

            var axis = file.Dataset(name);
            RequireFloat(axis);
            Require(Attr(axis, "units") == coordinate.Unit && axis.Read<float[]>().SequenceEqual(coordinate.Values)
                && axis.Space.Dimensions.Length == (expected.LevelType == "single" ? 0 : 1), name);
        }

        void Time(string name, long value, int? interval)
        {
            var axis = file.Dataset(name);
            var period = name == "forecast_period";
            Require(Attr(axis, "units") == (period ? "seconds" : Epoch) &&
                (period || Attr(axis, "calendar") == "standard"), $"{name} units/calendar");
            Require(axis.Space.Dimensions.Length == 0 && Seconds(axis, period).SequenceEqual([value]), name);
            var bounds = name + "_bnds";
            Require(file.LinkExists(bounds) == interval.HasValue &&
                Attr(axis, "bounds") == (interval.HasValue ? bounds : null), $"{name} bounds");
            if (interval is int duration)
            {
                var pair = file.Dataset(bounds);
                Require(pair.Space.Dimensions.SequenceEqual([2UL]) &&
                    Seconds(pair, period).SequenceEqual([value - duration, value]), bounds);
            }
        }
    }

    private static IEnumerable<long> Seconds(IH5Dataset axis, bool period)
    {
        Require(axis.Type.Class == H5DataTypeClass.FixedPoint && axis.Type.Size == (period ? 4 : 8), axis.Name);
        return period ? axis.Read<int[]>().Select(i => (long)i) : axis.Read<long[]>();
    }

    private static string? Attr(IH5Dataset d, string name) =>
        d.AttributeExists(name) ? d.Attribute(name).Read<string>() : null;

    private static void RequireFloat(IH5Dataset d) =>
        Require(d.Type.Class == H5DataTypeClass.FloatingPoint && d.Type.Size == 4, $"{d.Name} float32");

    internal static void ValidateField(FieldInfo info, FieldDefinition expected)
    {
        Require(info.VariableName == expected.VariableName && info.StandardName == expected.StandardName
            && info.LongName == expected.LongName, "variable name");
        Require(info.Units == expected.Units, "units");
        Require(info.CellMethods == expected.CellMethods, "cell methods");
        Require(info.LevelType.ToDbName() == expected.LevelType && info.Levels.SequenceEqual(expected.Levels), "ordered levels");
        Require(info.Ny == GlobalGrid.MetOfficeGlobal10km.LatitudeCount &&
            info.Nx == GlobalGrid.MetOfficeGlobal10km.LongitudeCount, "grid dimensions");
    }

    internal static void ValidateAxis(float[] values, int count, Func<int, double> centre, string name)
    {
        Require(values.Length == count, name);
        for (var i = 0; i < count; i++)
        {
            Require(values[i] == (float)centre(i), name);
        }
    }

    private static void Require(bool valid, string field)
    {
        if (!valid)
        {
            throw new InvalidDataException($"Missing or incompatible NetCDF metadata or content: {field}");
        }
    }
}
