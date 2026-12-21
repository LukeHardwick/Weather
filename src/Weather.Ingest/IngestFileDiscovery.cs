using Weather.Core;

namespace Weather.Ingest;

internal static class IngestFileDiscovery
{
    public static bool MatchesSubset(MetOfficeFileName file, IngestOptions options)
    {
        if (options.Parameters.Count > 0 && !options.Parameters.Contains(file.ParameterCode))
        {
            return false;
        }

        return DatasetDefinition.Current.Parameters.TryGetValue(file.ParameterCode, out var field) && field.IsStatic
            ? file.LeadMinutes == 0
            : (options.MinLeadHours is null || file.LeadMinutes >= options.MinLeadHours * 60)
              && (options.MaxLeadHours is null || file.LeadMinutes <= options.MaxLeadHours * 60);
    }

    /// <summary>Groups of files that represent the same run, parameter, and lead time.</summary>
    public static List<List<MetOfficeFileName>> FindDuplicates(IEnumerable<MetOfficeFileName> files) =>
    [
        .. files
            .GroupBy(f => (f.ReferenceTime, f.ParameterCode, f.LeadMinutes))
            .Where(g => g.Count() > 1)
            .OrderBy(g => g.Key.ReferenceTime)
            .ThenBy(g => g.Key.ParameterCode, StringComparer.Ordinal)
            .ThenBy(g => g.Key.LeadMinutes)
            .Select(g => g.OrderBy(f => f.Path, StringComparer.Ordinal).ToList())
    ];
}
