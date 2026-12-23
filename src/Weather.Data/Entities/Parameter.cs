using Weather.Core;

namespace Weather.Data;

public sealed class Parameter
{
    public short Id { get; set; }
    public short DatasetId { get; set; }
    /// <summary>Name used in the file key, e.g. temperature_on_pressure_levels or wind_speed_on_pressure_levels.</summary>
    public required string Code { get; set; }
    public required string VariableName { get; set; }
    public string? StandardName { get; set; }
    public required string Units { get; set; }
    public string? CellMethods { get; set; }
    /// <summary>single, pressure or height.</summary>
    public required string LevelType { get; set; }
    public float[] Levels { get; set; } = [];

    public bool Matches(FieldInfo info) => VariableName == info.VariableName &&
        StandardName == (info.StandardName ?? info.LongName) && Units == info.Units && CellMethods == info.CellMethods &&
        LevelType == info.LevelType.ToDbName() && Levels.SequenceEqual(info.Levels);
}
