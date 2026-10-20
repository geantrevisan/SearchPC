using System.Text;

namespace SearchPC.Core.Search;

/// <summary>Opções globais (menu "Pesquisar" do Everything).</summary>
public sealed record SearchOptions
{
    public bool MatchCase { get; init; }
    public bool WholeWord { get; init; }
    public bool MatchPath { get; init; }
    public bool MatchDiacritics { get; init; }
    public bool Regex { get; init; }

    public static readonly SearchOptions Default = new();
}

/// <summary>
/// Interpreta a sintaxe de pesquisa do Everything:
///   espaço = E · | = OU (precedência maior que E) · ! = NÃO · &lt; &gt; ou ( ) = agrupamento · "frase exata"
///   curingas * ? · modificadores case: ww: path: regex: file: folder: nocase: nopath: …
///   funções ext: size: dm: dc: parent: infolder: startwith: endwith: len: depth: · macros audio: video: pic: doc: zip: exe:
/// </summary>
public static class QueryParser
{
    private enum TokKind { Term, Or, Not, Open, Close }
    private readonly record struct Token(TokKind Kind, string Text = "", bool Quoted = false);

    public static QueryNode Parse(string? query, SearchOptions? options = null, DateTime? now = null)
    {
        options ??= SearchOptions.Default;
        query = query?.Trim() ?? "";
        if (query.Length == 0) return MatchAllNode.Instance;

        if (options.Regex)
        {
            try { return new RegexNode(query, options.MatchCase, options.MatchPath); }
            catch (ArgumentException) { return new NotNode(MatchAllNode.Instance); } // regex inválida: nenhum resultado
        }

        var tokens = Tokenize(query);
        var p = new Parser(tokens, options, now ?? DateTime.Now);
        return p.ParseAll();
    }

    // ------------------------------------------------------------------ tokenização

    private static List<Token> Tokenize(string q)
    {
        var list = new List<Token>();
        int i = 0, depth = 0;
        var sb = new StringBuilder();
        while (i < q.Length)
        {
            char c = q[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '|') { list.Add(new Token(TokKind.Or)); i++; continue; }
            if (c == '!') { list.Add(new Token(TokKind.Not)); i++; continue; }
            if (c == '<' || c == '(') { list.Add(new Token(TokKind.Open)); depth++; i++; continue; }
            if ((c == '>' || c == ')') && depth > 0) { list.Add(new Token(TokKind.Close)); depth--; i++; continue; }

            sb.Clear();
            bool inQuote = false, quoted = false;
            while (i < q.Length)
            {
                char ch = q[i];
                if (ch == '"') { inQuote = !inQuote; quoted = true; i++; continue; }
                if (!inQuote)
                {
                    if (char.IsWhiteSpace(ch) || ch == '|') break;
                    if ((ch == '>' || ch == ')') && depth > 0 && sb.Length > 0 && !IsComparisonContext(sb)) break;
                }
                sb.Append(ch);
                i++;
            }
            string text = sb.ToString();
            if (!quoted && text == "OR") list.Add(new Token(TokKind.Or));
            else if (!quoted && text == "NOT") list.Add(new Token(TokKind.Not));
            else if (!quoted && text == "AND") { /* E é implícito */ }
            else if (text.Length > 0 || quoted) list.Add(new Token(TokKind.Term, text, quoted));
        }
        return list;
    }

    private static bool IsComparisonContext(StringBuilder sb)
    {
        char last = sb[^1];
        return last is ':' or '<' or '>' or '=';
    }

    // ------------------------------------------------------------------ análise sintática

    private sealed class Parser
    {
        private readonly List<Token> _t;
        private readonly SearchOptions _o;
        private readonly DateTime _now;
        private int _pos;

        public Parser(List<Token> tokens, SearchOptions o, DateTime now) { _t = tokens; _o = o; _now = now; }

        private Token? Peek => _pos < _t.Count ? _t[_pos] : null;

        public QueryNode ParseAll()
        {
            var nodes = new List<QueryNode>();
            while (_pos < _t.Count)
            {
                if (Peek!.Value.Kind == TokKind.Close) { _pos++; continue; }
                var n = ParseOr();
                if (n != null) nodes.Add(n);
            }
            return Combine(nodes);
        }

        private QueryNode ParseGroupBody()
        {
            var nodes = new List<QueryNode>();
            while (_pos < _t.Count && Peek!.Value.Kind != TokKind.Close)
            {
                var n = ParseOr();
                if (n != null) nodes.Add(n);
            }
            if (_pos < _t.Count) _pos++; // consome ')'
            return Combine(nodes);
        }

        private static QueryNode Combine(List<QueryNode> nodes)
        {
            nodes.RemoveAll(n => n is MatchAllNode);
            return nodes.Count switch
            {
                0 => MatchAllNode.Instance,
                1 => nodes[0],
                _ => new AndNode(nodes),
            };
        }

        private QueryNode? ParseOr()
        {
            var first = ParseUnary();
            if (Peek is not { Kind: TokKind.Or }) return first;
            var alts = new List<QueryNode>();
            if (first != null) alts.Add(first);
            while (Peek is { Kind: TokKind.Or })
            {
                _pos++;
                var next = ParseUnary();
                if (next != null) alts.Add(next);
            }
            if (alts.Any(a => a is MatchAllNode)) return MatchAllNode.Instance;
            return alts.Count switch { 0 => null, 1 => alts[0], _ => new OrNode(alts) };
        }

        private QueryNode? ParseUnary()
        {
            while (Peek is { Kind: TokKind.Or }) _pos++; // '|' solto
            var tok = Peek;
            if (tok == null) return null;
            switch (tok.Value.Kind)
            {
                case TokKind.Not:
                    _pos++;
                    var inner = ParseUnary();
                    return inner == null ? null : new NotNode(inner);
                case TokKind.Open:
                    _pos++;
                    return ParseGroupBody();
                case TokKind.Close:
                    return null;
                default:
                    _pos++;
                    return TermToNode(tok.Value.Text, tok.Value.Quoted);
            }
        }

        // ------------------------------------------------------------------ termos

        private QueryNode TermToNode(string text, bool quoted)
        {
            bool matchCase = _o.MatchCase, wholeWord = _o.WholeWord, matchPath = _o.MatchPath,
                 regex = false, diacritics = _o.MatchDiacritics;
            var parts = new List<QueryNode>();
            string t = text;

            // modificadores encadeados: case:ww:path:texto
            bool changed = true;
            while (changed)
            {
                changed = false;
                int colon = t.IndexOf(':');
                if (colon <= 0) break;
                string key = t[..colon].ToLowerInvariant();
                string rest = t[(colon + 1)..];
                switch (key)
                {
                    case "case": matchCase = true; break;
                    case "nocase": matchCase = false; break;
                    case "ww": case "wholeword": case "wholewords": wholeWord = true; break;
                    case "noww": case "nowholeword": case "nowholewords": wholeWord = false; break;
                    case "path": matchPath = true; break;
                    case "nopath": matchPath = false; break;
                    case "regex": regex = true; break;
                    case "noregex": regex = false; break;
                    case "diacritics": diacritics = true; break;
                    case "nodiacritics": diacritics = false; break;
                    case "file": case "files": parts.Add(new KindNode(false)); break;
                    case "folder": case "folders": parts.Add(new KindNode(true)); break;
                    default:
                        var macro = FileTypes.Macro(key);
                        if (macro == null) goto doneModifiers;
                        parts.Add(new ExtensionNode(macro));
                        break;
                }
                t = rest;
                changed = true;
            }
        doneModifiers:

            // funções com valor (consomem o restante do termo)
            if (t.Length > 0)
            {
                int colon = t.IndexOf(':');
                if (colon > 0)
                {
                    string key = t[..colon].ToLowerInvariant();
                    string value = t[(colon + 1)..];
                    var fn = ParseFunction(key, value, matchCase);
                    if (fn != null)
                    {
                        parts.Add(fn);
                        t = "";
                    }
                }
            }

            if (t.Length > 0)
            {
                bool hasSep = t.Contains('\\') || t.Contains('/');
                bool path = matchPath || hasSep;
                if (regex)
                {
                    try { parts.Add(new RegexNode(t, matchCase, matchPath)); }
                    catch (ArgumentException) { parts.Add(new NotNode(MatchAllNode.Instance)); }
                }
                else if (t.IndexOfAny(new[] { '*', '?' }) >= 0)
                    parts.Add(new WildcardNode(t, matchCase, path));
                else
                    parts.Add(new TextNode(t, matchCase, wholeWord, path, diacritics));
            }

            return parts.Count switch
            {
                0 => MatchAllNode.Instance,
                1 => parts[0],
                _ => new AndNode(parts),
            };
        }

        private QueryNode? ParseFunction(string key, string value, bool matchCase)
        {
            long min, max;
            switch (key)
            {
                case "ext":
                    return new ExtensionNode(value.Split(';', ',', StringSplitOptions.RemoveEmptyEntries));
                case "size":
                    return ValueParsers.TryParseSize(value, out min, out max) ? new SizeNode(min, max) : new NotNode(MatchAllNode.Instance);
                case "dm": case "datemodified":
                    return ValueParsers.TryParseDate(value, _now, out min, out max) ? new DateNode(DateField.Modified, min, max) : new NotNode(MatchAllNode.Instance);
                case "dc": case "datecreated":
                    return ValueParsers.TryParseDate(value, _now, out min, out max) ? new DateNode(DateField.Created, min, max) : new NotNode(MatchAllNode.Instance);
                case "parent": case "infolder": case "nosubfolders":
                    return value.Length == 0 ? null : new ParentNode(value, recursive: false);
                case "inpath": case "under":
                    return value.Length == 0 ? null : new ParentNode(value, recursive: true);
                case "startwith": case "startswith":
                    return value.Length == 0 ? null : new AffixNode(value, true, matchCase);
                case "endwith": case "endswith":
                    return value.Length == 0 ? null : new AffixNode(value, false, matchCase);
                case "len":
                    return ValueParsers.TryParseNumberRange(value, out min, out max) ? new LengthNode(min, max) : null;
                case "depth": case "parents":
                    return ValueParsers.TryParseNumberRange(value, out min, out max) ? new DepthNode(min, max) : null;
                case "root":
                    return new DepthNode(1, 2);
                default:
                    return null;
            }
        }
    }
}
