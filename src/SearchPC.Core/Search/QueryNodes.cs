using System.Text;
using System.Text.RegularExpressions;
using SearchPC.Core.Indexing;

namespace SearchPC.Core.Search;

/// <summary>Volumes de uma pesquisa, já com o lock de leitura, e o cancelamento.</summary>
internal sealed class SearchContext
{
    public SearchContext(VolumeIndex[] volumes, CancellationToken ct) { Volumes = volumes; Token = ct; }
    public VolumeIndex[] Volumes { get; }
    public CancellationToken Token { get; }

    public void ForEach(int count, Action<int> body)
    {
        if (count == 1) { Token.ThrowIfCancellationRequested(); body(0); }
        else if (count > 1) Parallel.For(0, count, new ParallelOptions { CancellationToken = Token }, body);
    }
}

/// <summary>Nó da árvore de consulta compilada. Cada árvore serve a uma pesquisa: Prepare → Match (em paralelo) → Release.</summary>
public abstract class QueryNode
{
    /// <summary>Pré-calcula o que for compartilhado entre os itens.</summary>
    internal virtual void Prepare(SearchContext ctx) { }
    /// <summary>Solta a memória do pré-cálculo.</summary>
    internal virtual void Release() { }
    /// <summary>Custo relativo de <see cref="Match"/>: num "E", as condições baratas são testadas antes.</summary>
    internal virtual int Cost => 1;
    /// <param name="vi">Posição do volume na pesquisa.</param>
    public abstract bool Match(int vi, VolumeIndex v, int slot);
    /// <summary>Texto "puro" da consulta, usado para ranqueamento no modo Spotlight.</summary>
    public virtual IEnumerable<string> PlainTerms() => Array.Empty<string>();
}

public sealed class MatchAllNode : QueryNode
{
    public static readonly MatchAllNode Instance = new();
    public override bool Match(int vi, VolumeIndex v, int slot) => true;
    public override string ToString() => "*";
}

public sealed class AndNode : QueryNode
{
    private readonly QueryNode[] _byCost;
    public AndNode(IReadOnlyList<QueryNode> children)
    {
        Children = children.ToArray();
        _byCost = Children.OrderBy(c => c.Cost).ToArray();
    }
    public QueryNode[] Children { get; }
    internal override int Cost => Children.Sum(c => c.Cost);
    internal override void Prepare(SearchContext ctx) { foreach (var c in Children) c.Prepare(ctx); }
    internal override void Release() { foreach (var c in Children) c.Release(); }
    public override bool Match(int vi, VolumeIndex v, int slot)
    {
        foreach (var c in _byCost) if (!c.Match(vi, v, slot)) return false;
        return true;
    }
    public override IEnumerable<string> PlainTerms() => Children.SelectMany(c => c.PlainTerms());
    public override string ToString() => "AND(" + string.Join(", ", Children.Select(c => c.ToString())) + ")";
}

public sealed class OrNode : QueryNode
{
    private readonly QueryNode[] _byCost;
    public OrNode(IReadOnlyList<QueryNode> children)
    {
        Children = children.ToArray();
        _byCost = Children.OrderBy(c => c.Cost).ToArray();
    }
    public QueryNode[] Children { get; }
    internal override int Cost => Children.Sum(c => c.Cost);
    internal override void Prepare(SearchContext ctx) { foreach (var c in Children) c.Prepare(ctx); }
    internal override void Release() { foreach (var c in Children) c.Release(); }
    public override bool Match(int vi, VolumeIndex v, int slot)
    {
        foreach (var c in _byCost) if (c.Match(vi, v, slot)) return true;
        return false;
    }
    public override IEnumerable<string> PlainTerms() => Children.SelectMany(c => c.PlainTerms());
    public override string ToString() => "OR(" + string.Join(", ", Children.Select(c => c.ToString())) + ")";
}

public sealed class NotNode : QueryNode
{
    public NotNode(QueryNode inner) => Inner = inner;
    public QueryNode Inner { get; }
    internal override int Cost => Inner.Cost;
    internal override void Prepare(SearchContext ctx) => Inner.Prepare(ctx);
    internal override void Release() => Inner.Release();
    public override bool Match(int vi, VolumeIndex v, int slot) => !Inner.Match(vi, v, slot);
    public override string ToString() => "NOT(" + Inner + ")";
}

public sealed class KindNode : QueryNode
{
    public KindNode(bool folders) => Folders = folders;
    public bool Folders { get; }
    public override bool Match(int vi, VolumeIndex v, int slot) => v.IsDirectory(slot) == Folders;
    public override string ToString() => Folders ? "folder:" : "file:";
}

/// <summary>Busca de texto (substring) no nome ou no caminho, com opções de maiúsculas, palavra inteira e acentos.</summary>
public sealed class TextNode : NameNode
{
    private const byte Known = 1, Inside = 2, EndsHere = 4;

    private readonly string _text;
    private readonly bool _matchCase, _wholeWord, _matchPath, _matchDiacritics;
    private readonly byte[] _needle;        // termo dobrado
    private readonly string _exact;         // termo como é comparado na verificação
    private readonly Func<string, bool>? _verify;
    // termo com separador ("projetos\src"): parte até o último separador (inclusive) e o começo do nome
    private readonly byte[] _head = Array.Empty<byte>(), _tail = Array.Empty<byte>();
    private byte[][] _roots = Array.Empty<byte[]>();
    private FolderStates? _folders;

    public TextNode(string text, bool matchCase, bool wholeWord, bool matchPath, bool matchDiacritics)
    {
        // "/" também vale como separador no Windows (não pode existir em nomes)
        if (matchPath && VolumeIndex.Sep == '\\') text = text.Replace('/', '\\');
        _text = text;
        _matchCase = matchCase;
        _wholeWord = wholeWord;
        _matchPath = matchPath;
        _matchDiacritics = matchDiacritics;
        _needle = TextFold.Fold(text);
        _exact = matchDiacritics ? text : TextFold.FoldString(text, keepCase: matchCase);
        // sem opções, a dobra já é a comparação; senão ela só seleciona candidatos
        if (matchCase || wholeWord || matchDiacritics) _verify = s => Find(s);
        int sep = _needle.AsSpan().LastIndexOf((byte)VolumeIndex.Sep);
        if (sep >= 0) { _head = _needle[..(sep + 1)]; _tail = _needle[(sep + 1)..]; }
    }

    public string Text => _text;
    public bool MatchPath => _matchPath;
    internal override int Cost => !_matchPath ? 1 : _verify == null ? 4 : 20;

    internal override void Prepare(SearchContext ctx)
    {
        if (_head.Length == 0 || !_matchPath) base.Prepare(ctx);
        if (!_matchPath) return;
        _roots = ctx.Volumes.Select(v => TextFold.Fold(v.Root)).ToArray();
        _folders = new FolderStates(ctx.Volumes);
    }

    internal override void Release()
    {
        base.Release();
        _folders?.Release();
        _folders = null;
    }

    internal override void Evaluate(NameTable names, int start, int end, ulong[] hits)
        => Scan(names, start, end, _needle, hits, _matchPath ? null : _verify);

    public override bool Match(int vi, VolumeIndex v, int slot)
    {
        if (!_matchPath) return NameMatches(vi, v, slot);
        return MatchFoldedPath(vi, v, slot) && (_verify == null || Find(PathBuffer.Full(v, slot)));
    }

    /// <summary>
    /// O caminho contém o termo se a pasta já contém (calculado uma vez por pasta) ou se o trecho termina no nome.
    /// </summary>
    private bool MatchFoldedPath(int vi, VolumeIndex v, int slot)
    {
        if (_head.Length == 0 && NameMatches(vi, v, slot)) return true;
        byte folder = Folder(vi, v, _folders!.Of(vi), v.Parents[slot]);
        if ((folder & Inside) != 0) return true;
        return (folder & EndsHere) != 0 && v.FoldedName(slot).StartsWith(_tail);
    }

    private byte Folder(int vi, VolumeIndex v, byte[] states, int slot)
    {
        if (slot < 0) return Known;
        byte state = states[slot];
        if (state != 0) return state;
        state = Known;
        if (slot == VolumeIndex.RootSlot)
        {
            var root = _roots[vi].AsSpan();
            if (root.IndexOf(_needle) >= 0) state |= Inside;
            if (_head.Length > 0 && root.EndsWith(_head)) state |= EndsHere;
        }
        else if ((Folder(vi, v, states, v.Parents[slot]) & Inside) != 0) state |= Inside;
        else if (_head.Length == 0)
        {
            if (NameMatches(vi, v, slot)) state |= Inside;
        }
        else
        {
            var path = PathBuffer.FoldedFolder(v, slot, _roots[vi]);
            if (path.IndexOf(_needle) >= 0) state |= Inside;
            if (path.EndsWith(_head)) state |= EndsHere;
        }
        return states[slot] = state;
    }

    /// <summary>Comparação completa, com todas as opções.</summary>
    public bool Find(ReadOnlySpan<char> target)
    {
        if (!_matchDiacritics && !Ascii.IsValid(target)) target = TextFold.FoldString(target, keepCase: _matchCase);
        var cmp = _matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int offset = 0;
        while (offset <= target.Length)
        {
            int i = target[offset..].IndexOf(_exact, cmp);
            if (i < 0) return false;
            if (!_wholeWord) return true;
            int start = offset + i, end = start + Math.Max(_exact.Length, 1);
            if ((start == 0 || !char.IsLetterOrDigit(target[start - 1])) && (end >= target.Length || !char.IsLetterOrDigit(target[end]))) return true;
            offset = start + 1;
        }
        return false;
    }

    public override IEnumerable<string> PlainTerms() { yield return _text; }
    public override string ToString() => $"text({_text}{(_matchPath ? ",path" : "")}{(_matchCase ? ",case" : "")}{(_wholeWord ? ",ww" : "")})";
}

/// <summary>Teste sobre a string do nome (uma vez por nome distinto) ou do caminho completo (por item).</summary>
public abstract class StringNode : NameNode
{
    private readonly bool _matchPath;
    protected StringNode(bool matchPath) => _matchPath = matchPath;
    internal override int Cost => _matchPath ? 50 : 1;
    internal override void Prepare(SearchContext ctx) { if (!_matchPath) base.Prepare(ctx); }
    protected abstract bool Test(ReadOnlySpan<char> target);

    internal override void Evaluate(NameTable names, int start, int end, ulong[] hits)
    {
        for (int id = start; id < end; id++) if (Test(names[id])) Mark(hits, id);
    }

    public override bool Match(int vi, VolumeIndex v, int slot)
        => _matchPath ? Test(PathBuffer.Full(v, slot)) : NameMatches(vi, v, slot);
}

/// <summary>Curingas * e ? (casam com o nome inteiro, como no Everything). Atalhos rápidos para "*.ext" e "prefixo*".</summary>
public sealed class WildcardNode : StringNode
{
    private readonly StringComparison _cmp;
    private readonly string? _suffix, _prefix;
    private readonly string _literal = "";
    private readonly string _pattern;
    private readonly bool _matchCase;

    public WildcardNode(string pattern, bool matchCase, bool matchPath) : base(matchPath)
    {
        if (matchPath && VolumeIndex.Sep == '\\') pattern = pattern.Replace('/', '\\');
        _pattern = pattern;
        _matchCase = matchCase;
        _cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        string body1 = pattern.Length > 0 ? pattern[1..] : "";
        string body2 = pattern.Length > 0 ? pattern[..^1] : "";
        if (pattern.StartsWith('*') && body1.IndexOfAny(new[] { '*', '?' }) < 0) _suffix = body1;
        else if (pattern.EndsWith('*') && body2.IndexOfAny(new[] { '*', '?' }) < 0) _prefix = body2;
        else _literal = pattern.Split('*', '?').MaxBy(x => x.Length)!;
    }

    /// <summary>Casamento guloso: ao falhar, volta só até o último "*" (sem recursão nem alocação).</summary>
    private bool Glob(ReadOnlySpan<char> target)
    {
        // descarta quase tudo com uma busca vetorizada pelo maior trecho literal
        if (target.IndexOf(_literal, _cmp) < 0) return false;
        var pattern = _pattern.AsSpan();
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < target.Length)
        {
            if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (p < pattern.Length && (pattern[p] == '?' || Same(pattern[p], target[t]))) { p++; t++; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    private bool Same(char a, char b) => a == b || (!_matchCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b));

    protected override bool Test(ReadOnlySpan<char> target)
    {
        if (_suffix != null) return target.EndsWith(_suffix, _cmp);
        if (_prefix != null) return target.StartsWith(_prefix, _cmp);
        return Glob(target);
    }

    public override IEnumerable<string> PlainTerms()
    {
        string t = _pattern.Replace("*", "").Replace("?", "");
        if (t.Length > 0) yield return t;
    }

    public override string ToString() => $"wild({_pattern})";
}

public sealed class RegexNode : StringNode
{
    private readonly Regex _regex;
    public RegexNode(string pattern, bool matchCase, bool matchPath) : base(matchPath) => _regex = RegexCache.Get(pattern, matchCase);
    protected override bool Test(ReadOnlySpan<char> target) => RegexCache.IsMatch(_regex, target);
    public override string ToString() => $"regex({_regex})";
}

/// <summary>Compilar uma regex custa dezenas de ms; as últimas ficam guardadas (a pesquisa é refeita a cada mudança no disco).</summary>
internal static class RegexCache
{
    private static readonly Dictionary<(string, bool), Regex> Cache = new();

    public static Regex Get(string pattern, bool matchCase)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue((pattern, matchCase), out var r)) return r;
            r = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled | (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase),
                TimeSpan.FromMilliseconds(50));
            if (Cache.Count >= 32) Cache.Clear();
            return Cache[(pattern, matchCase)] = r;
        }
    }

    public static bool IsMatch(Regex regex, ReadOnlySpan<char> target)
    {
        try { return regex.IsMatch(target); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}

public sealed class ExtensionNode : NameNode
{
    private readonly string[] _exts;
    private readonly HashSet<ulong> _short = new();
    private readonly List<byte[]> _long = new();

    public ExtensionNode(IEnumerable<string> exts)
    {
        _exts = exts.Select(e => e.Trim().TrimStart('*').TrimStart('.')).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var e in _exts)
        {
            var folded = TextFold.Fold(e);
            if (folded.Length <= 8) _short.Add(Pack(folded)); else _long.Add(folded);
        }
    }

    internal static ulong Pack(ReadOnlySpan<byte> ext)
    {
        ulong k = 0;
        foreach (byte b in ext) k = (k << 8) | b;
        return k;
    }

    /// <summary>Extensão do nome dobrado, com as mesmas regras de <see cref="FileTypes.ExtensionOf"/>.</summary>
    internal static ReadOnlySpan<byte> ExtensionOf(ReadOnlySpan<byte> folded)
    {
        int dot = folded.LastIndexOf((byte)'.');
        return dot <= 0 || dot == folded.Length - 1 ? ReadOnlySpan<byte>.Empty : folded[(dot + 1)..];
    }

    internal override void Evaluate(NameTable names, int start, int end, ulong[] hits)
    {
        for (int id = start; id < end; id++)
        {
            var ext = ExtensionOf(names.Folded(id));
            if (ext.IsEmpty) continue;
            if (ext.Length <= 8) { if (_short.Contains(Pack(ext))) Mark(hits, id); }
            else foreach (var e in _long) if (ext.SequenceEqual(e)) { Mark(hits, id); break; }
        }
    }

    public override bool Match(int vi, VolumeIndex v, int slot) => NameMatches(vi, v, slot) && !v.IsDirectory(slot);
    public override string ToString() => "ext(" + string.Join(";", _exts.Take(5)) + (_exts.Length > 5 ? ";..." : "") + ")";
}

/// <summary>Tamanho em bytes: [Min, Max) — só arquivos.</summary>
public sealed class SizeNode : QueryNode
{
    public SizeNode(long min, long max) { Min = min; Max = max; }
    public long Min { get; }
    public long Max { get; }
    public override bool Match(int vi, VolumeIndex v, int slot)
    {
        long s = v.Sizes[slot];
        return s >= 0 && !v.IsDirectory(slot) && s >= Min && s < Max;
    }
    public override string ToString() => $"size[{Min},{Max})";
}

public enum DateField { Modified, Created }

/// <summary>Data (FILETIME UTC): [Min, Max).</summary>
public sealed class DateNode : QueryNode
{
    public DateNode(DateField field, long min, long max) { Field = field; Min = min; Max = max; }
    public DateField Field { get; }
    public long Min { get; }
    public long Max { get; }
    public override bool Match(int vi, VolumeIndex v, int slot)
    {
        long t = Field == DateField.Modified ? v.Modified[slot] : v.Created[slot];
        return t > 0 && t >= Min && t < Max;
    }
    public override string ToString() => $"{Field}[{Min},{Max})";
}

/// <summary>parent:/infolder: — itens diretamente dentro da pasta (sem subpastas), ou com subpastas.</summary>
public sealed class ParentNode : QueryNode
{
    private const byte No = 1, Yes = 2;
    private readonly string _path;
    private readonly bool _recursive;
    private FolderStates? _folders;

    public ParentNode(string path, bool recursive)
    {
        if (VolumeIndex.Sep == '\\') path = path.Replace('/', '\\');
        _path = path.TrimEnd('\\', '/');
        _recursive = recursive;
    }

    internal override int Cost => 3;
    internal override void Prepare(SearchContext ctx) => _folders = new FolderStates(ctx.Volumes);
    internal override void Release() { _folders?.Release(); _folders = null; }

    public override bool Match(int vi, VolumeIndex v, int slot)
        => slot != VolumeIndex.RootSlot && Folder(v, _folders!.Of(vi), v.Parents[slot]) == Yes;

    private byte Folder(VolumeIndex v, byte[] states, int slot)
    {
        if (slot < 0) return No;
        byte state = states[slot];
        if (state != 0) return state;
        bool yes = _recursive && slot != VolumeIndex.RootSlot && Folder(v, states, v.Parents[slot]) == Yes;
        if (!yes) yes = PathBuffer.Full(v, slot).TrimEnd(@"\/").Equals(_path, StringComparison.OrdinalIgnoreCase);
        return states[slot] = yes ? Yes : No;
    }

    public override string ToString() => $"parent({_path}{(_recursive ? ",rec" : "")})";
}

public sealed class AffixNode : StringNode
{
    private readonly string _text;
    private readonly bool _start;
    private readonly StringComparison _cmp;
    public AffixNode(string text, bool start, bool matchCase) : base(matchPath: false)
    {
        _text = text; _start = start;
        _cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }
    protected override bool Test(ReadOnlySpan<char> target) => _start ? target.StartsWith(_text, _cmp) : target.EndsWith(_text, _cmp);
    public override IEnumerable<string> PlainTerms() { yield return _text; }
    public override string ToString() => (_start ? "startwith(" : "endwith(") + _text + ")";
}

/// <summary>len: — comprimento do nome.</summary>
public sealed class LengthNode : StringNode
{
    private readonly long _min, _max;
    public LengthNode(long min, long max) : base(matchPath: false) { _min = min; _max = max; }
    protected override bool Test(ReadOnlySpan<char> target) => target.Length >= _min && target.Length < _max;
}

/// <summary>depth:/parents: — número de pastas acima do item.</summary>
public sealed class DepthNode : QueryNode
{
    private readonly long _min, _max;
    public DepthNode(long min, long max) { _min = min; _max = max; }
    internal override int Cost => 3;
    public override bool Match(int vi, VolumeIndex v, int slot)
    {
        int d = 0;
        for (int p = v.Parents[slot]; p > 0 && d < 512; p = v.Parents[p]) d++;
        if (slot != VolumeIndex.RootSlot) d++; // a raiz conta como 1 pasta-pai
        return d >= _min && d < _max;
    }
}
