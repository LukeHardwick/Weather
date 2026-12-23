using System.Buffers.Binary;
using System.Collections.Immutable;
using PureHDF;

namespace Weather.Core;

public sealed record FieldDefinition(ImmutableArray<int> LeadHours, int? IntervalSeconds)
{
    public bool IsStatic => LeadHours is [0];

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
}

public sealed record ObservedField(FieldInfo Info, float? ScalarHeight, bool FillNaN, bool MissingNaN)
{
    public bool Matches(ObservedField other) =>
        ScalarHeight == other.ScalarHeight && FillNaN == other.FillNaN && MissingNaN == other.MissingNaN &&
        Info.Levels.SequenceEqual(other.Info.Levels) && (Info with { Levels = other.Info.Levels }) == other.Info;
}

/// <summary>The NetCDF-4 profile observed in the versioned Met Office global fixture.</summary>
public static class NetCdfContract
{
    private const string Epoch = "seconds since 1970-01-01 00:00:00";

    public static ObservedField Validate(Stream stream, MetOfficeFileName key, FieldDefinition expected)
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
        ValidateField(info);
        var data = file.Dataset(info.VariableName);
        var dims = data.Space.Dimensions;
        Require(info.LevelType == LevelType.SingleLevel ? dims.Length == 2 :
            dims.Length == 3 && dims[0] == (ulong)info.Levels.Length, "dimensions");
        RequireFloat(data);
        Require(Attr(data, "grid_mapping") == "latitude_longitude" &&
            Attr(file.Dataset("latitude_longitude"), "grid_mapping_name") == "latitude_longitude", "grid mapping");
        bool Missing(string name)
        {
            if (!data.AttributeExists(name))
            {
                return false;
            }

            var attr = data.Attribute(name);
            Require(attr.Type.Class == H5DataTypeClass.FloatingPoint && attr.Type.Size == 4 &&
                attr.Read<float[]>() is [float.NaN], name);
            return true;
        }

        var grid = GlobalGrid.MetOfficeGlobal10km;
        Axis("latitude", "degrees_north", grid.LatitudeCount, grid.Lat);
        Axis("longitude", "degrees_east", grid.LongitudeCount, grid.Lon);
        float? scalarHeight = null;
        var pressure = info.LevelType == LevelType.Pressure;
        Require(file.LinkExists("pressure") == pressure, "pressure coordinate");
        if (pressure || file.LinkExists("height"))
        {
            var axis = file.Dataset(pressure ? "pressure" : "height");
            RequireFloat(axis);
            Require(Attr(axis, "units") == (pressure ? "Pa" : "m"), "vertical units");
            if (info.LevelType == LevelType.SingleLevel)
            {
                scalarHeight = axis.Read<float>();
                Require(axis.Space.Dimensions.Length == 0 && float.IsFinite(scalarHeight.Value), "scalar height");
            }
            else
            {
                Require(axis.Space.Dimensions.SequenceEqual([dims[0]]) &&
                    !(pressure && file.LinkExists("height")), "vertical axis");
            }
        }

        Time("forecast_reference_time", new DateTimeOffset(key.ReferenceTime).ToUnixTimeSeconds(), null);
        Time("time", new DateTimeOffset(key.ValidTime).ToUnixTimeSeconds(), expected.IntervalSeconds);
        Time("forecast_period", key.LeadMinutes * 60L, expected.IntervalSeconds);

        return new(info, scalarHeight, Missing("_FillValue"), Missing("missing_value"));

        void Axis(string name, string unit, int count, Func<int, double> centre)
        {
            var axis = file.Dataset(name);
            RequireFloat(axis);
            Require(Attr(axis, "units") == unit && axis.Space.Dimensions.SequenceEqual([(ulong)count]), name);
            ValidateAxis(axis.Read<float[]>(), count, centre, name);
        }

        void Time(string name, long value, int? interval)
        {
            var axis = file.Dataset(name);
            RequireUnscaled(axis);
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
                RequireUnscaled(pair);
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

    private static void RequireUnscaled(IH5Dataset d) =>
        Require(!d.AttributeExists("scale_factor") && !d.AttributeExists("add_offset"), "unsupported scaling");

    private static void RequireFloat(IH5Dataset d)
    {
        RequireUnscaled(d);
        Require(d.Type.Class == H5DataTypeClass.FloatingPoint && d.Type.Size == 4, $"{d.Name} float32");
    }

    internal static void ValidateField(FieldInfo info)
    {
        Require(!string.IsNullOrWhiteSpace(info.VariableName) && !string.IsNullOrWhiteSpace(info.Units) &&
            !string.IsNullOrWhiteSpace(info.StandardName ?? info.LongName), "descriptive metadata");
        Require(info.Ny == GlobalGrid.MetOfficeGlobal10km.LatitudeCount &&
            info.Nx == GlobalGrid.MetOfficeGlobal10km.LongitudeCount, "grid dimensions");
        Require((info.LevelType == LevelType.SingleLevel) == (info.Levels.Length == 0), "level count");
        for (var i = 0; i < info.Levels.Length; i++)
        {
            var value = info.Levels[i];
            var pressure = info.LevelType == LevelType.Pressure;
            Require(float.IsFinite(value) && (!pressure || value > 0) &&
                (i == 0 || (pressure ? value < info.Levels[i - 1] : value > info.Levels[i - 1])), "ordered levels");
        }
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
