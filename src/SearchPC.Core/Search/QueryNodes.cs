using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SearchPC.Core.Indexing;

namespace SearchPC.Core.Search;

/// <summary>Nó da árvore de consulta compilada.</summary>
public abstract class QueryNode
{
    public abstract bool Match(VolumeIndex v, int slot);
    /// <summary>Texto "puro" da consulta, usado para ranqueamento no modo Spotlight.</summary>
    public virtual IEnumerable<string> PlainTerms() => Array.Empty<string>();
}

public sealed class MatchAllNode : QueryNode
{
    public static readonly MatchAllNode Instance = new();
    public override bool Match(VolumeIndex v, int slot) => true;
    public override string ToString() => "*";
}

public sealed class AndNode : QueryNode
{
    public AndNode(IReadOnlyList<QueryNode> children) => Children = children.ToArray();
    public QueryNode[] Children { get; }
    public override bool Match(VolumeIndex v, int slot)
    {
        foreach (var c in Children) if (!c.Match(v, slot)) return false;
        return true;
    }
    public override IEnumerable<string> PlainTerms() => Children.SelectMany(c => c.PlainTerms());
    public override string ToString() => "AND(" + string.Join(", ", Children.Select(c => c.ToString())) + ")";
}

public sealed class OrNode : QueryNode
{
    public OrNode(IReadOnlyList<QueryNode> children) => Children = children.ToArray();
    public QueryNode[] Children { get; }
    public override bool Match(VolumeIndex v, int slot)
    {
        foreach (var c in Children) if (c.Match(v, slot)) return true;
        return false;
    }
    public override IEnumerable<string> PlainTerms() => Children.SelectMany(c => c.PlainTerms());
    public override string ToString() => "OR(" + string.Join(", ", Children.Select(c => c.ToString())) + ")";
}

public sealed class NotNode : QueryNode
{
    public NotNode(QueryNode inner) => Inner = inner;
    public QueryNode Inner { get; }
    public override bool Match(VolumeIndex v, int slot) => !Inner.Match(v, slot);
    public override string ToString() => "NOT(" + Inner + ")";
}

public sealed class KindNode : QueryNode
{
    public KindNode(bool folders) => Folders = folders;
    public bool Folders { get; }
    public override bool Match(VolumeIndex v, int slot) => v.IsDirectory(slot) == Folders;
    public override string ToString() => Folders ? "folder:" : "file:";
}

/// <summary>Busca de texto (substring) no nome ou no caminho, com opções de maiúsculas, palavra inteira e acentos.</summary>
public sealed class TextNode : QueryNode
{
    private static readonly CompareInfo Ci = CultureInfo.InvariantCulture.CompareInfo;
    private readonly string _text;
    private readonly bool _matchCase, _wholeWord, _matchPath, _ordinal, _textAscii;
    private readonly CompareOptions _cultureOptions;

    public TextNode(string text, bool matchCase, bool wholeWord, bool matchPath, bool matchDiacritics)
    {
        _text = text;
        _matchCase = matchCase;
        _wholeWord = wholeWord;
        _matchPath = matchPath;
        _ordinal = matchDiacritics;
        _textAscii = Ascii.IsValid(text);
        _cultureOptions = CompareOptions.IgnoreNonSpace | (matchCase ? CompareOptions.None : CompareOptions.IgnoreCase);
    }

    public string Text => _text;
    public bool MatchPath => _matchPath;

    public override bool Match(VolumeIndex v, int slot)
        => Find(_matchPath ? v.GetFullPath(slot) : v.Names[slot]);

    public bool Find(string target)
    {
        int offset = 0;
        while (offset <= target.Length)
        {
            ReadOnlySpan<char> s = target.AsSpan(offset);
            int idx, len;
            if (_ordinal || (_textAscii && Ascii.IsValid(s)))
            {
                idx = s.IndexOf(_text, _matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                len = _text.Length;
            }
            else
            {
                idx = Ci.IndexOf(s, _text, _cultureOptions, out len);
            }
            if (idx < 0) return false;
            if (!_wholeWord) return true;

            int abs = offset + idx;
            bool startOk = abs == 0 || !char.IsLetterOrDigit(target[abs - 1]);
            int end = abs + Math.Max(len, 1);
            bool endOk = end >= target.Length || !char.IsLetterOrDigit(target[end]);
            if (startOk && endOk) return true;
            offset = abs + 1;
        }
        return false;
    }

    public override IEnumerable<string> PlainTerms() { yield return _text; }
    public override string ToString() => $"text({_text}{(_matchPath ? ",path" : "")}{(_matchCase ? ",case" : "")}{(_wholeWord ? ",ww" : "")})";
}

/// <summary>Curingas * e ? (casam com o nome inteiro, como no Everything). Atalhos rápidos para "*.ext" e "prefixo*".</summary>
public sealed class WildcardNode : QueryNode
{
    private readonly bool _matchPath;
    private readonly StringComparison _cmp;
    private readonly string? _suffix, _prefix;
    private readonly Regex? _regex;
    private readonly string _pattern;

    public WildcardNode(string pattern, bool matchCase, bool matchPath)
    {
        _pattern = pattern;
        _matchPath = matchPath;
        _cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        string body1 = pattern.Length > 0 ? pattern[1..] : "";
        string body2 = pattern.Length > 0 ? pattern[..^1] : "";
        if (pattern.StartsWith('*') && body1.IndexOfAny(new[] { '*', '?' }) < 0) _suffix = body1;
        else if (pattern.EndsWith('*') && body2.IndexOfAny(new[] { '*', '?' }) < 0) _prefix = body2;
        else _regex = new Regex(WildcardToRegex(pattern), RegexOptions.CultureInvariant | RegexOptions.Compiled | (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase));
    }

    public static string WildcardToRegex(string pattern)
    {
        var sb = new StringBuilder("^");
        foreach (char c in pattern)
        {
            sb.Append(c switch
            {
                '*' => ".*",
                '?' => ".",
                _ => Regex.Escape(c.ToString()),
            });
        }
        return sb.Append('$').ToString();
    }

    public override bool Match(VolumeIndex v, int slot)
    {
        string target = _matchPath ? v.GetFullPath(slot) : v.Names[slot];
        if (_suffix != null) return target.EndsWith(_suffix, _cmp);
        if (_prefix != null) return target.StartsWith(_prefix, _cmp);
        return _regex!.IsMatch(target);
    }

    public override IEnumerable<string> PlainTerms()
    {
        string t = _pattern.Replace("*", "").Replace("?", "");
        if (t.Length > 0) yield return t;
    }

    public override string ToString() => $"wild({_pattern})";
}

public sealed class RegexNode : QueryNode
{
    private readonly Regex _regex;
    private readonly bool _matchPath;

    public RegexNode(string pattern, bool matchCase, bool matchPath)
    {
        _regex = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled | (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase), TimeSpan.FromMilliseconds(50));
        _matchPath = matchPath;
    }

    public override bool Match(VolumeIndex v, int slot)
    {
        try { return _regex.IsMatch(_matchPath ? v.GetFullPath(slot) : v.Names[slot]); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    public override string ToString() => $"regex({_regex})";
}

public sealed class ExtensionNode : QueryNode
{
    private readonly string[] _exts;
    public ExtensionNode(IEnumerable<string> exts)
        => _exts = exts.Select(e => e.Trim().TrimStart('*').TrimStart('.')).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public override bool Match(VolumeIndex v, int slot)
    {
        if (v.IsDirectory(slot)) return false;
        var ext = FileTypes.ExtensionOf(v.Names[slot]);
        if (ext.IsEmpty) return false;
        foreach (var e in _exts)
            if (ext.Equals(e, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public override string ToString() => "ext(" + string.Join(";", _exts.Take(5)) + (_exts.Length > 5 ? ";..." : "") + ")";
}

/// <summary>Tamanho em bytes: [Min, Max) — só arquivos.</summary>
public sealed class SizeNode : QueryNode
{
    public SizeNode(long min, long max) { Min = min; Max = max; }
    public long Min { get; }
    public long Max { get; }
    public override bool Match(VolumeIndex v, int slot)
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
    public override bool Match(VolumeIndex v, int slot)
    {
        long t = Field == DateField.Modified ? v.Modified[slot] : v.Created[slot];
        return t > 0 && t >= Min && t < Max;
    }
    public override string ToString() => $"{Field}[{Min},{Max})";
}

/// <summary>parent:/infolder: — itens diretamente dentro da pasta (sem subpastas), ou com subpastas.</summary>
public sealed class ParentNode : QueryNode
{
    private readonly string _path;
    private readonly bool _recursive;
    public ParentNode(string path, bool recursive)
    {
        _path = path.TrimEnd('\\', '/');
        _recursive = recursive;
    }

    public override bool Match(VolumeIndex v, int slot)
    {
        if (slot == VolumeIndex.RootSlot) return false;
        string parent = v.GetDirectoryPath(v.Parents[slot]).TrimEnd('\\', '/');
        if (!_recursive) return parent.Equals(_path, StringComparison.OrdinalIgnoreCase);
        return parent.Equals(_path, StringComparison.OrdinalIgnoreCase)
            || (parent.Length > _path.Length && parent.StartsWith(_path, StringComparison.OrdinalIgnoreCase) && (parent[_path.Length] == '\\' || parent[_path.Length] == '/'));
    }

    public override string ToString() => $"parent({_path}{(_recursive ? ",rec" : "")})";
}

public sealed class AffixNode : QueryNode
{
    private readonly string _text;
    private readonly bool _start;
    private readonly StringComparison _cmp;
    public AffixNode(string text, bool start, bool matchCase)
    {
        _text = text; _start = start;
        _cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }
    public override bool Match(VolumeIndex v, int slot)
        => _start ? v.Names[slot].StartsWith(_text, _cmp) : v.Names[slot].EndsWith(_text, _cmp);
    public override IEnumerable<string> PlainTerms() { yield return _text; }
    public override string ToString() => (_start ? "startwith(" : "endwith(") + _text + ")";
}

/// <summary>len: — comprimento do nome.</summary>
public sealed class LengthNode : QueryNode
{
    private readonly long _min, _max;
    public LengthNode(long min, long max) { _min = min; _max = max; }
    public override bool Match(VolumeIndex v, int slot) { int l = v.Names[slot].Length; return l >= _min && l < _max; }
}

/// <summary>depth:/parents: — número de pastas acima do item.</summary>
public sealed class DepthNode : QueryNode
{
    private readonly long _min, _max;
    public DepthNode(long min, long max) { _min = min; _max = max; }
    public override bool Match(VolumeIndex v, int slot)
    {
        int d = 0;
        for (int p = v.Parents[slot]; p > 0 && d < 512; p = v.Parents[p]) d++;
        if (slot != VolumeIndex.RootSlot) d++; // a raiz conta como 1 pasta-pai
        return d >= _min && d < _max;
    }
}
