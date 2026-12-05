using System.Diagnostics.CodeAnalysis;

namespace Weather.ReadHarness;

/// <summary>Every registered <see cref="IReadBackend"/>, looked up by its route name.</summary>
public sealed class BackendRegistry(IEnumerable<IReadBackend> backends)
{
    private readonly Dictionary<string, IReadBackend> _byName = backends.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Names => [.. _byName.Keys.Order(StringComparer.Ordinal)];

    public bool TryGet(string name, [NotNullWhen(true)] out IReadBackend? backend) => _byName.TryGetValue(name, out backend);
}
