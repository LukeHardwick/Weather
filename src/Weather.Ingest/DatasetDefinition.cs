using System.Collections.Immutable;
using System.Text.Json;
using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

internal sealed record DatasetDefinition(int Version, string Dataset, ImmutableArray<int> ReferenceHoursUtc,
    int Rows, int Columns, string DataType, ImmutableDictionary<string, FieldDefinition> Parameters)
{
    public static readonly DatasetDefinition Current = Load();

    private static DatasetDefinition Load()
    {
        using var resource = typeof(DatasetDefinition).Assembly.GetManifestResourceStream("global-deterministic-10km.v1.json")!;
        var definition = JsonSerializer.Deserialize<DatasetDefinition>(resource,
            JsonSerializerOptions.Web)!;
        var grid = GlobalGrid.MetOfficeGlobal10km;
        if (definition.Version != 1 || definition.Dataset != CoverageLayout.DefaultDatasetCode ||
            definition.Rows != grid.LatitudeCount || definition.Columns != grid.LongitudeCount || definition.DataType != "float32")
        {
            throw new InvalidDataException("Unsupported dataset definition.");
        }

        return definition;
    }

    public ImmutableHashSet<string> Expected(DateTime reference) =>
        Parameters.SelectMany(p => p.Value.LeadHours.Select(h => FileName(reference, h, p.Key)))
            .ToImmutableHashSet(StringComparer.Ordinal);

    // Canonical one-to-one encoding of parameter and lead within a dataset/coverage/reference run.
    public static string FileName(DateTime reference, int lead, string code) =>
        $"{MetOfficeFileName.FormatTime(reference.AddHours(lead))}-PT{lead:0000}H00M-{code}.nc";
}
