using Weather.Data;

namespace Weather.Ingest;

internal static class ExitCode
{
    public const int Success = 0;
    public const int InvalidInput = 2;
    public const int VerificationMismatch = 3;
    public const int UnsupportedSchema = 4;
    public const int Database = 5;
    public const int Incomplete = 6;
    public const int Processing = 7;
    public const int Maintenance = 8;
    public const int Cancelled = 130;

    public static int DetermineExitCode(List<IngestSummary> summaries, bool subset)
    {
        if (summaries.Any(s => s.Error == "database"))
        {
            return Database;
        }

        if (summaries.Any(s => s.FailedFiles > 0 || s.Status == RunStatus.Failed))
        {
            return Processing;
        }

        if (!subset && summaries.Any(s => s.Status != RunStatus.Complete))
        {
            return Incomplete;
        }

        return summaries.Any(s => s.MaintenanceFailures.Count > 0) ? Maintenance : Success;
    }
}
