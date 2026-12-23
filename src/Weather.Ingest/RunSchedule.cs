using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Weather.Ingest;

internal static class RunSchedule
{
    internal const int Version = 1;

    // The migration independently checks this frozen set of lead/code suffixes.
    private const string V1 = "D43A8218CB47FD9FCE1C8A41E8F2BAEEEA590298D16A9F3C985ADB93921F5357";

    internal static void RequireSupported(int version)
    {
        if (version != Version || DatasetDefinition.Current.Version != Version)
        {
            throw new InvalidDataException($"Unsupported run schedule version {version}.");
        }
    }

    internal static ImmutableHashSet<string> Expected(int version, DateTime reference)
    {
        RequireSupported(version);
        var names = DatasetDefinition.Current.Expected(reference);
        ValidateKeys(names);
        return names;
    }

    internal static void ValidateKeys(IEnumerable<string> names)
    {
        var keys = string.Join('\n', names.Select(name => name[14..]).Order(StringComparer.Ordinal));
        if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keys))) != V1)
        {
            throw new InvalidDataException("The version 1 operational schedule has changed.");
        }
    }
}
