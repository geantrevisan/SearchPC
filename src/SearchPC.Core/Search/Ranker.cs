using System.Buffers;
using System.Text;
using SearchPC.Core.Indexing;

namespace SearchPC.Core.Search;

public sealed record RankedHit(VolumeIndex Volume, int Slot, double Score, FileCategory Category)
{
    public string Name => Volume.Name(Slot);
    public string FullPath => Volume.GetFullPath(Slot);
    public bool IsDirectory => Volume.IsDirectory(Slot);
}

/// <summary>
/// Ranqueamento estilo Spotlight: prioriza nomes que começam com o texto, inícios de palavras,
/// aplicativos (.exe/.lnk do Menu Iniciar), itens recentes e caminhos curtos.
/// </summary>
public static class Ranker
{
    /// <summary>O que uma pasta soma à nota dos itens dentro dela: calculado uma vez por pasta.</summary>
    [Flags]
    private enum Folder { Known = 1, System = 2, Launcher = 4, ProgramFiles = 8, Junk = 16 }
    private const int DepthShift = 8;
    /// <summary>Máximo que a pasta pode somar (aplicativos): serve para descartar itens sem olhar a pasta.</summary>
    private const double MaxFolderBonus = 250 + 60;

    /// <summary>Retorna os <paramref name="take"/> melhores resultados segundo a relevância.</summary>
    public static List<RankedHit> Rank(SearchResult result, int take, RankOptions? options = null, CancellationToken ct = default)
    {
        options ??= new RankOptions();
        if (result.Count == 0 || take <= 0) return new List<RankedHit>();
        // sem acentos, como na pesquisa; maiúsculas são ignoradas na comparação
        var terms = result.Query.PlainTerms().Select(t => TextFold.FoldString(t, keepCase: true)).Where(t => t.Length > 0).ToArray();
        long now = (options.NowUtc ?? DateTime.UtcNow).ToFileTimeUtc();
        var volumes = result.Volumes;
        var best = new List<(double Score, int Index)>();

        foreach (var v in volumes) v.Lock.EnterReadLock();
        var names = volumes.Select(v => Rent(v.NameTable.Count * 2)).ToArray();  // nota de cada nome distinto (arquivo, pasta)
        var folders = volumes.Select(v => Rent(v.Count)).ToArray();
        try
        {
            const int chunk = 1 << 13;
            new SearchContext(volumes, ct).ForEach((result.Count + chunk - 1) / chunk, c =>
            {
                var top = new PriorityQueue<int, (double, int)>(take + 1);
                int end = Math.Min(result.Count, (c + 1) * chunk);
                for (int i = c * chunk; i < end; i++)
                {
                    long r = result.Items[i];
                    int vi = FileIndex.VolumeOf(r), slot = FileIndex.SlotOf(r);
                    var vol = volumes[vi];
                    var flags = vol.Flags[slot];
                    if ((flags & EntryFlags.Deleted) != 0) continue;
                    bool hidden = (flags & (EntryFlags.Hidden | EntryFlags.System)) != 0;
                    if (hidden && !options.IncludeHidden) continue;
                    bool dir = (flags & EntryFlags.Directory) != 0;

                    ref long cached = ref names[vi][vol.NameIds[slot] * 2 + (dir ? 1 : 0)];
                    long name = Volatile.Read(ref cached);
                    if (name == 0) Volatile.Write(ref cached, name = NameInfo(vol.Name(slot), dir, terms, options.PrioritizeApps));
                    var category = (FileCategory)(name >> 1 & 0x7F);
                    if (options.Categories != null && !options.Categories.Contains(category)) continue;

                    double score = BitConverter.Int32BitsToSingle((int)(name >> 32));
                    if (hidden) score -= 150;
                    long mt = vol.Modified[slot];
                    if (mt > 0 && now > mt) score += Math.Max(0, 120 - (now - mt) / 864_000_000_000.0 * 4); // recência
                    if (options.Boost != null) score += options.Boost(vol, slot);

                    bool app = category == FileCategory.Application && options.PrioritizeApps;
                    bool full = top.Count == take;
                    if (full && top.TryPeek(out _, out var worst) && score + (app ? MaxFolderBonus : 0) <= worst.Item1) continue;

                    int parent = Math.Max(0, vol.Parents[slot]);
                    ref long f = ref folders[vi][parent];
                    long folder = Volatile.Read(ref f);
                    if (folder == 0) Volatile.Write(ref f, folder = FolderInfo(vol, parent));
                    var kind = (Folder)(folder & 0xFF);
                    if (options.ExcludeSystemFolders && (kind & Folder.System) != 0) continue;
                    score -= (folder >> DepthShift) * 6;
                    if ((kind & Folder.Junk) != 0) score -= 250;
                    if (app && (kind & Folder.Launcher) != 0) score += 250;
                    if (app && (kind & Folder.ProgramFiles) != 0) score += 60;

                    // empate: vale a ordem do resultado (alfabética)
                    if (!full) top.Enqueue(i, (score, -i));
                    else top.EnqueueDequeue(i, (score, -i));
                }
                lock (best) foreach (var (i, p) in top.UnorderedItems) best.Add((p.Item1, i));
            });

            return best.OrderByDescending(b => b.Score).ThenBy(b => b.Index).Take(take).Select(b =>
            {
                var (v, s) = result.Resolve(b.Index);
                return new RankedHit(v, s, b.Score, FileTypes.Categorize(v.Name(s), v.IsDirectory(s)));
            }).ToList();
        }
        finally
        {
            foreach (var v in volumes) v.Lock.ExitReadLock();
            foreach (var a in names) ArrayPool<long>.Shared.Return(a);
            foreach (var a in folders) ArrayPool<long>.Shared.Return(a);
        }
    }

    private static long[] Rent(int n)
    {
        var a = ArrayPool<long>.Shared.Rent(n);
        Array.Clear(a, 0, n);
        return a;
    }

    /// <summary>Parte da nota que só depende do nome: nota (float) nos 32 bits altos, categoria e 1 (= calculado) embaixo.</summary>
    private static long NameInfo(string name, bool dir, string[] terms, bool prioritizeApps)
    {
        var category = FileTypes.Categorize(name, dir);
        string plain = Ascii.IsValid(name) ? name : TextFold.FoldString(name, keepCase: true);
        var stem = dir ? plain : Path.GetFileNameWithoutExtension(plain.AsSpan());
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        double score = 0;

        foreach (var term in terms)
        {
            if (stem.Equals(term, cmp) || plain.Equals(term, cmp)) score += 1000;
            else if (stem.StartsWith(term, cmp)) score += 700 + 100.0 * term.Length / Math.Max(stem.Length, 1);
            else
            {
                int idx = plain.IndexOf(term, cmp);
                if (idx > 0 && !char.IsLetterOrDigit(plain[idx - 1])) score += 500;
                else if (idx > 0 && char.IsUpper(plain[idx]) && char.IsLower(plain[idx - 1])) score += 450; // CamelCase
                else if (idx >= 0) score += 250;
                else if (IsAcronym(stem, term)) score += 400;
            }
        }
        if (category == FileCategory.Application && prioritizeApps) score += 200;
        else if (dir) score += 40;
        score -= stem.Length * 0.8;
        if (name.StartsWith('$') || name.StartsWith('.')) score -= 120;
        return (long)BitConverter.SingleToInt32Bits((float)score) << 32 | (long)category << 1 | 1;
    }

    private static long FolderInfo(VolumeIndex vol, int slot)
    {
        int depth = 0;
        for (int p = slot; p > 0 && depth < 64; p = vol.Parents[p]) depth++;
        var path = Normalize(PathBuffer.Full(vol, slot));
        var f = Folder.Known;
        if (IsSystemLocation(path)) f |= Folder.System;
        if (IsAppLauncherFolder(path)) f |= Folder.Launcher;
        if (path.Contains("Program Files", StringComparison.OrdinalIgnoreCase)) f |= Folder.ProgramFiles;
        foreach (var j in JunkFragments) if (path.Contains(j, StringComparison.OrdinalIgnoreCase)) { f |= Folder.Junk; break; }
        return (long)depth << DepthShift | (long)f;
    }

    private static readonly string[] JunkFragments =
        { "\\Windows\\WinSxS", "\\AppData\\Local\\Temp", "node_modules", "\\obj\\", "\\.git" };

    private static readonly string[] SystemFragments =
    {
        "\\ProgramData\\Package Cache", "\\AppData\\Local\\Temp", "\\AppData\\Local\\Packages",
        "\\$Recycle.Bin", "\\System Volume Information", "\\node_modules", "\\.git\\", "\\obj\\", "\\bin\\Debug",
        "\\.nuget\\", "\\AppData\\Local\\Microsoft\\", "\\WinSxS",
        "\\User Data\\", "\\.cache\\", "\\AppData\\Local\\pip\\",
        // Linux / macOS (caminhos comparados com "\\" — veja Normalize)
        "\\.local\\share\\Trash\\", "\\.var\\app\\", "\\.npm\\", "\\.cargo\\registry\\", "\\site-packages\\",
        ".app\\Contents\\", "\\Library\\Caches\\", "\\Library\\Containers\\", "\\Library\\Application Support\\", "\\.Trash\\",
    };

    private static readonly string[] UnixSystemRoots =
        { "\\usr\\", "\\var\\", "\\etc\\", "\\opt\\", "\\boot\\", "\\lib", "\\bin\\", "\\sbin\\", "\\srv\\", "\\tmp\\",
          "\\System\\", "\\Library\\", "\\private\\", "\\cores\\" };

    [ThreadStatic] private static char[]? _path;

    /// <summary>
    /// Troca "/" por "\\" no Linux/macOS para reaproveitar as mesmas listas.
    /// O resultado é um buffer da thread, com espaço para mais um caractere no fim.
    /// </summary>
    private static ReadOnlySpan<char> Normalize(ReadOnlySpan<char> path)
    {
        if (_path == null || _path.Length <= path.Length) _path = new char[Math.Max(1024, path.Length * 2)];
        path.CopyTo(_path);
        var p = _path.AsSpan(0, path.Length);
        if (VolumeIndex.Sep == '/') p.Replace('/', '\\');
        return p;
    }

    /// <summary>Pastas de aplicativos: Menu Iniciar (Windows), /usr/share/applications (Linux), /Applications (macOS).</summary>
    private static bool IsAppLauncherFolder(ReadOnlySpan<char> p) =>
        p.Contains("Start Menu", StringComparison.OrdinalIgnoreCase) || p.Contains("Menu Iniciar", StringComparison.OrdinalIgnoreCase)
        || p.EndsWith("\\applications") || p.StartsWith("\\Applications") || p.IndexOf("\\Applications\\") >= 0;

    /// <summary>Pastas de sistema/cache que poluem resultados de "pesquisa rápida".</summary>
    public static bool IsSystemLocation(string parentPath) => IsSystemLocation(Normalize(parentPath));

    private static bool IsSystemLocation(ReadOnlySpan<char> normalized)
    {
        var p = normalized;
        if (p.Length == 0 || p[^1] != '\\')
        {
            _path![p.Length] = '\\';
            p = _path.AsSpan(0, p.Length + 1);
        }
        // Linux/macOS: pastas do sistema fora de /home e /Users (exceto as de aplicativos)
        if (VolumeIndex.Sep == '/' && !IsAppLauncherFolder(p.TrimEnd('\\')))
            foreach (var r in UnixSystemRoots)
                if (p.StartsWith(r)) return true;
        // X:\Windows\ (mas não ...\Microsoft\Windows\Start Menu)
        if (p.Length >= 11 && p[1] == ':' && p[2..].StartsWith("\\Windows\\", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var f in SystemFragments)
            if (p.Contains(f, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>"vsc" casa com "Visual Studio Code".</summary>
    public static bool IsAcronym(ReadOnlySpan<char> name, string term)
    {
        if (term.Length < 2) return false;
        int t = 0;
        bool boundary = true;
        foreach (char c in name)
        {
            if (!char.IsLetterOrDigit(c)) { boundary = true; continue; }
            if (boundary || char.IsUpper(c))
            {
                if (t < term.Length && char.ToLowerInvariant(c) == char.ToLowerInvariant(term[t])) t++;
            }
            boundary = false;
        }
        return t == term.Length;
    }
}

public sealed class RankOptions
{
    public DateTime? NowUtc { get; init; }
    public bool PrioritizeApps { get; init; } = true;
    public bool IncludeHidden { get; init; } = true;
    public bool ExcludeSystemFolders { get; init; }
    /// <summary>Categorias permitidas (null = todas).</summary>
    public IReadOnlySet<FileCategory>? Categories { get; init; }
    /// <summary>Pontuação extra (ex.: itens abertos com frequência). Chamado de várias threads.</summary>
    public Func<VolumeIndex, int, double>? Boost { get; init; }
}
