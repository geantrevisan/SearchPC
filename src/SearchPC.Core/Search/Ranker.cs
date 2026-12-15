using System.Globalization;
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
    private static readonly CompareInfo Ci = CultureInfo.InvariantCulture.CompareInfo;
    private const CompareOptions Opts = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    public static List<RankedHit> Rank(SearchResult result, int take, DateTime? nowUtc = null, int maxScored = 60_000)
        => Rank(result, take, new RankOptions { NowUtc = nowUtc, MaxScored = maxScored });

    /// <summary>Retorna os <paramref name="take"/> melhores resultados segundo a relevância.</summary>
    public static List<RankedHit> Rank(SearchResult result, int take, RankOptions options)
    {
        var terms = result.Query.PlainTerms().Where(t => t.Length > 0).ToArray();
        long now = (options.NowUtc ?? DateTime.UtcNow).ToFileTimeUtc();
        int maxScored = options.MaxScored;
        var top = new PriorityQueue<RankedHit, double>();

        // acima de maxScored, pontua só os candidatos promissores (nome começa com o termo / início de palavra)
        IEnumerable<int> candidates = Enumerable.Range(0, result.Count);
        if (result.Count > maxScored && terms.Length > 0)
        {
            string t0 = terms[0];
            var promising = new List<int>();
            for (int i = 0; i < result.Count && promising.Count < maxScored; i++)
            {
                var (v, s) = result.Resolve(i);
                string n = v.Names[s];
                int idx = n.IndexOf(t0, StringComparison.OrdinalIgnoreCase);
                if (idx == 0 || (idx > 0 && !char.IsLetterOrDigit(n[idx - 1]))) promising.Add(i);
            }
            candidates = promising.Count >= take ? promising : promising.Concat(Enumerable.Range(0, Math.Min(result.Count, maxScored)));
        }
        else if (result.Count > maxScored)
        {
            candidates = Enumerable.Range(0, maxScored);
        }

        var seen = new HashSet<int>();
        foreach (int i in candidates)
        {
            if (!seen.Add(i)) continue;
            var (vol, slot) = result.Resolve(i);
            if (vol.IsDeleted(slot)) continue;
            var flags = vol.FlagsOf(slot);
            if (!options.IncludeHidden && (flags & (EntryFlags.Hidden | EntryFlags.System)) != 0) continue;
            if (options.ExcludeSystemFolders && IsSystemLocation(vol.GetParentPath(slot))) continue;
            if (options.Categories != null && !options.Categories.Contains(FileTypes.Categorize(vol.Names[slot], vol.IsDirectory(slot)))) continue;

            double score = Score(vol, slot, terms, now, options.PrioritizeApps);
            if (options.Boost != null) score += options.Boost(vol, slot);
            if (top.Count < take) top.Enqueue(new RankedHit(vol, slot, score, FileCategory.Other), score);
            else if (score > top.Peek().Score) { top.Dequeue(); top.Enqueue(new RankedHit(vol, slot, score, FileCategory.Other), score); }
        }

        var list = new List<RankedHit>(top.Count);
        while (top.Count > 0)
        {
            var h = top.Dequeue();
            list.Add(h with { Category = FileTypes.Categorize(h.Volume.Name(h.Slot), h.Volume.IsDirectory(h.Slot)) });
        }
        list.Reverse();
        return list;
    }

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

    /// <summary>No Linux/macOS troca "/" por "\\" para reaproveitar as mesmas listas.</summary>
    private static string Normalize(string path) => VolumeIndex.Sep == '/' ? path.Replace('/', '\\') : path;

    /// <summary>Pastas de aplicativos: Menu Iniciar (Windows), /usr/share/applications (Linux), /Applications (macOS).</summary>
    private static bool IsAppLauncherFolder(string p) =>
        p.Contains("Start Menu", StringComparison.OrdinalIgnoreCase) || p.Contains("Menu Iniciar", StringComparison.OrdinalIgnoreCase)
        || p.EndsWith("\\applications", StringComparison.Ordinal) || p.StartsWith("\\Applications", StringComparison.Ordinal)
        || p.Contains("\\Applications\\", StringComparison.Ordinal);

    /// <summary>Pastas de sistema/cache que poluem resultados de "pesquisa rápida".</summary>
    public static bool IsSystemLocation(string parentPath)
    {
        string p = Normalize(parentPath);
        p = p.EndsWith('\\') ? p : p + "\\";
        // Linux/macOS: pastas do sistema fora de /home e /Users (exceto as de aplicativos)
        if (VolumeIndex.Sep == '/' && !IsAppLauncherFolder(p.TrimEnd('\\')))
            foreach (var r in UnixSystemRoots)
                if (p.StartsWith(r, StringComparison.Ordinal)) return true;
        // X:\Windows\ (mas não ...\Microsoft\Windows\Start Menu)
        if (p.Length >= 11 && p[1] == ':' && p.AsSpan(2).StartsWith("\\Windows\\", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var f in SystemFragments)
            if (p.Contains(f, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static double Score(VolumeIndex vol, int slot, string[] terms, long nowFt, bool prioritizeApps = true)
    {
        string name = vol.Name(slot);
        bool dir = vol.IsDirectory(slot);
        string stem = dir ? name : Path.GetFileNameWithoutExtension(name);
        double score = 0;

        foreach (var term in terms)
        {
            if (Ci.Compare(stem, term, Opts) == 0 || Ci.Compare(name, term, Opts) == 0) score += 1000;
            else if (Ci.IsPrefix(stem, term, Opts)) score += 700 + 100.0 * term.Length / Math.Max(stem.Length, 1);
            else
            {
                int idx = Ci.IndexOf(name, term, Opts);
                if (idx > 0 && !char.IsLetterOrDigit(name[idx - 1])) score += 500;
                else if (idx > 0 && char.IsUpper(name[idx]) && char.IsLower(name[idx - 1])) score += 450; // CamelCase
                else if (idx >= 0) score += 250;
                else if (IsAcronym(stem, term)) score += 400;
            }
        }

        // tipo do item
        var cat = FileTypes.Categorize(name, dir);
        if (cat == FileCategory.Application && prioritizeApps)
        {
            score += 200;
            string path = Normalize(vol.GetParentPath(slot));
            if (IsAppLauncherFolder(path)) score += 250;
            if (path.Contains("Program Files", StringComparison.OrdinalIgnoreCase)) score += 60;
        }
        else if (dir) score += 40;

        // penaliza nomes longos, caminhos profundos e pastas de sistema/cache
        score -= stem.Length * 0.8;
        int depth = 0;
        for (int p = vol.Parent(slot); p > 0 && depth < 64; p = vol.Parent(p)) depth++;
        score -= depth * 6;
        var flags = vol.FlagsOf(slot);
        if ((flags & (EntryFlags.Hidden | EntryFlags.System)) != 0) score -= 150;
        if (name.StartsWith('$') || name.StartsWith('.')) score -= 120;
        string parentPath = Normalize(vol.GetParentPath(slot));
        if (parentPath.Contains("\\Windows\\WinSxS", StringComparison.OrdinalIgnoreCase)
            || parentPath.Contains("\\AppData\\Local\\Temp", StringComparison.OrdinalIgnoreCase)
            || parentPath.Contains("node_modules", StringComparison.OrdinalIgnoreCase)
            || parentPath.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase)
            || parentPath.Contains("\\.git", StringComparison.OrdinalIgnoreCase))
            score -= 250;

        // recência (até +120 para itens alterados hoje)
        long mt = vol.ModifiedTime(slot);
        if (mt > 0 && nowFt > mt)
        {
            double days = (nowFt - mt) / 864_000_000_000.0;
            score += Math.Max(0, 120 - days * 4);
        }
        return score;
    }

    /// <summary>"vsc" casa com "Visual Studio Code".</summary>
    public static bool IsAcronym(string name, string term)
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
    public int MaxScored { get; init; } = 60_000;
    public bool PrioritizeApps { get; init; } = true;
    public bool IncludeHidden { get; init; } = true;
    public bool ExcludeSystemFolders { get; init; }
    /// <summary>Categorias permitidas (null = todas).</summary>
    public IReadOnlySet<FileCategory>? Categories { get; init; }
    /// <summary>Pontuação extra (ex.: itens abertos com frequência).</summary>
    public Func<VolumeIndex, int, double>? Boost { get; init; }
}
