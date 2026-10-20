using System.Globalization;

namespace SearchPC.Core.Search;

/// <summary>
/// Calculadora do Spotlight: avalia expressões como "2+3*4", "(10-2)^2", "15% de 200",
/// "sqrt(16)", "2,5 * 4" (vírgula decimal), "pi*2".
/// </summary>
public static class Calculator
{
    public static bool TryEvaluate(string input, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;
        string s = input.Trim().TrimStart('=').Trim().ToLowerInvariant()
            .Replace('×', '*').Replace('÷', '/').Replace("**", "^").Replace("% de ", "%of").Replace("% of ", "%of");
        // precisa ter pelo menos um operador ou função para não "calcular" o número digitado sozinho
        bool hasOp = s.Contains(" mod ") || s.IndexOfAny(new[] { '+', '-', '*', '/', '^', '%', '(' }) > 0 || s.StartsWith('(') || s.StartsWith('-') && s.Length > 1;
        bool hasFn = Functions.Keys.Any(f => s.Contains(f + "(")) || s.Contains("pi") || s.Contains('π');
        if (!hasOp && !hasFn) return false;
        if (s.Any(char.IsLetter) && !hasFn && !s.Contains("%of") && !s.Contains("mod")) return false;

        try
        {
            var p = new Parser(s);
            value = p.ParseExpression();
            p.SkipSpaces();
            if (!p.AtEnd || double.IsNaN(value) || double.IsInfinity(value)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string Format(double v)
    {
        if (Math.Abs(v - Math.Round(v)) < 1e-10 && Math.Abs(v) < 1e15) return Math.Round(v).ToString("N0", CultureInfo.CurrentCulture);
        return v.ToString("#,0.##########", CultureInfo.CurrentCulture);
    }

    private static readonly Dictionary<string, Func<double, double>> Functions = new()
    {
        ["sqrt"] = Math.Sqrt, ["raiz"] = Math.Sqrt,
        ["sin"] = Math.Sin, ["sen"] = Math.Sin, ["cos"] = Math.Cos, ["tan"] = Math.Tan, ["tg"] = Math.Tan,
        ["asin"] = Math.Asin, ["acos"] = Math.Acos, ["atan"] = Math.Atan,
        ["log"] = Math.Log10, ["ln"] = Math.Log, ["exp"] = Math.Exp,
        ["abs"] = Math.Abs, ["round"] = Math.Round, ["floor"] = Math.Floor, ["ceil"] = Math.Ceiling,
    };

    private sealed class Parser
    {
        private readonly string _s;
        private int _i;
        public Parser(string s) => _s = s;
        public bool AtEnd => _i >= _s.Length;

        public void SkipSpaces() { while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++; }
        private bool Eat(char c) { SkipSpaces(); if (_i < _s.Length && _s[_i] == c) { _i++; return true; } return false; }
        private bool Eat(string w) { SkipSpaces(); if (string.CompareOrdinal(_s, _i, w, 0, w.Length) == 0) { _i += w.Length; return true; } return false; }

        // expr := term (('+'|'-') term)*
        public double ParseExpression()
        {
            double v = ParseTerm();
            while (true)
            {
                if (Eat('+')) v += ParsePercentAware(v);
                else if (Eat('-')) v -= ParsePercentAware(v);
                else return v;
            }
        }

        /// <summary>"200 + 10%" = 220 (como calculadoras de bolso).</summary>
        private double ParsePercentAware(double left)
        {
            double t = ParseTerm();
            SkipSpaces();
            if (_lastWasPercent) { _lastWasPercent = false; return left * t; }
            return t;
        }

        private bool _lastWasPercent;

        // term := power (('*'|'/'|'%of') power)*
        private double ParseTerm()
        {
            double v = ParsePower();
            while (true)
            {
                if (Eat("%of")) { v = v / 100 * ParsePower(); _lastWasPercent = false; }
                else if (Eat('*')) { v *= ParsePower(); _lastWasPercent = false; }
                else if (Eat('/')) { v /= ParsePower(); _lastWasPercent = false; }
                else if (Eat("mod")) { v %= ParsePower(); _lastWasPercent = false; }
                else return v;
            }
        }

        // power := unary ('^' power)?
        private double ParsePower()
        {
            double b = ParseUnary();
            if (Eat('^')) return Math.Pow(b, ParsePower());
            return b;
        }

        private double ParseUnary()
        {
            if (Eat('-')) return -ParseUnary();
            if (Eat('+')) return ParseUnary();
            double v = ParsePrimary();
            SkipSpaces();
            // porcentagem pós-fixada: "15%" = 0,15
            if (_i < _s.Length && _s[_i] == '%' && string.CompareOrdinal(_s, _i, "%of", 0, 3) != 0)
            {
                _i++;
                _lastWasPercent = true;
                return v / 100;
            }
            return v;
        }

        private double ParsePrimary()
        {
            SkipSpaces();
            if (Eat('('))
            {
                double v = ParseExpression();
                if (!Eat(')')) throw new FormatException();
                return v;
            }
            if (Eat("pi") || Eat("π")) return Math.PI;
            foreach (var (name, fn) in Functions)
            {
                int save = _i;
                if (Eat(name) && Eat('('))
                {
                    double arg = ParseExpression();
                    if (!Eat(')')) throw new FormatException();
                    return fn(arg);
                }
                _i = save;
            }
            if (Eat('e') ) return Math.E;
            return ParseNumber();
        }

        private double ParseNumber()
        {
            SkipSpaces();
            int start = _i;
            while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.' || _s[_i] == ',' || _s[_i] == '_')) _i++;
            if (start == _i) throw new FormatException();
            string raw = _s[start.._i].Replace("_", "");
            // "1.234,5" (pt-BR) / "1,234.5" (en) / "2,5" / "2.5"
            int lastDot = raw.LastIndexOf('.'), lastComma = raw.LastIndexOf(',');
            string norm;
            if (lastDot >= 0 && lastComma >= 0)
                norm = lastComma > lastDot ? raw.Replace(".", "").Replace(',', '.') : raw.Replace(",", "");
            else if (lastComma >= 0)
                norm = raw.Count(c => c == ',') == 1 ? raw.Replace(',', '.') : raw.Replace(",", "");
            else
                norm = raw.Count(c => c == '.') > 1 ? raw.Replace(".", "") : raw;
            return double.Parse(norm, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }
}
