namespace SearchPC.Core.Indexing;

/// <summary>
/// Reaproveita a mesma instância de string para nomes iguais. Em um disco típico só ~40% dos nomes
/// são distintos (index.js, README.md, *.dll…), então isso economiza boa parte da memória do índice.
/// Use apenas durante uma carga/varredura e descarte em seguida (não é thread-safe).
/// </summary>
public sealed class NamePool
{
    private readonly HashSet<string> _set = new(StringComparer.Ordinal);

    public string Intern(string name)
    {
        if (_set.TryGetValue(name, out var existing)) return existing;
        _set.Add(name);
        return name;
    }
}
