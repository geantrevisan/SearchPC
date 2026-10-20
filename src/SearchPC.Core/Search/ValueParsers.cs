using System.Globalization;
using System.Text.RegularExpressions;

namespace SearchPC.Core.Search;

/// <summary>Interpreta valores de size:, dm:/dc:, len: etc. no formato do Everything.</summary>
public static partial class ValueParsers
{
    private const long KB = 1024, MB = KB * 1024, GB = MB * 1024, TB = GB * 1024;

    // ------------------------------------------------------------------ operadores / intervalos

    private static (string op, string rest) SplitOperator(string s)
    {
        s = s.Trim();
        foreach (var op in new[] { ">=", "<=", "!=", ">", "<", "=" })
            if (s.StartsWith(op, StringComparison.Ordinal)) return (op, s[op.Length..].Trim());
        return ("", s);
    }

    /// <summary>Converte um intervalo [lo, hi) de um valor e operador num intervalo final [min, max).</summary>
    private static (long min, long max) ApplyOperator(string op, long lo, long hi) => op switch
    {
        ">" => (hi, long.MaxValue),
        ">=" => (lo, long.MaxValue),
        "<" => (long.MinValue, lo),
        "<=" => (long.MinValue, hi),
        _ => (lo, hi),
    };

    private static bool TryParseGeneric(string s, Func<string, (long lo, long hi)?> parseValue, out long min, out long max)
    {
        min = max = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        int dots = s.IndexOf("..", StringComparison.Ordinal);
        if (dots > 0)
        {
            var a = parseValue(s[..dots].Trim());
            var b = parseValue(s[(dots + 2)..].Trim());
            if (a == null || b == null) return false;
            min = a.Value.lo; max = b.Value.hi;
            return true;
        }
        var (op, rest) = SplitOperator(s);
        var v = parseValue(rest);
        if (v == null) return false;
        (min, max) = ApplyOperator(op, v.Value.lo, v.Value.hi);
        return true;
    }

    // ------------------------------------------------------------------ tamanho

    public static bool TryParseSize(string s, out long min, out long max)
    {
        s = s.Trim().ToLowerInvariant();
        switch (s)
        {
            case "empty": case "vazio": min = 0; max = 1; return true;
            case "tiny": min = 0; max = 10 * KB + 1; return true;
            case "small": min = 10 * KB + 1; max = 100 * KB + 1; return true;
            case "medium": min = 100 * KB + 1; max = MB + 1; return true;
            case "large": min = MB + 1; max = 16 * MB + 1; return true;
            case "huge": min = 16 * MB + 1; max = 128 * MB + 1; return true;
            case "gigantic": min = 128 * MB + 1; max = long.MaxValue; return true;
            case "unknown": min = 0; max = 0; return false;
        }
        bool ok = TryParseGeneric(s, v =>
        {
            if (!TryParseSizeValue(v, out long bytes)) return null;
            return (bytes, bytes == long.MaxValue ? bytes : bytes + 1);
        }, out min, out max);
        if (ok && min < 0) min = 0;
        return ok;
    }

    public static bool TryParseSizeValue(string s, out long bytes)
    {
        bytes = 0;
        var m = SizeRegex().Match(s.Trim().ToLowerInvariant());
        if (!m.Success) return false;
        string num = m.Groups[1].Value.Replace(',', '.');
        if (!double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return false;
        long mul = m.Groups[2].Value switch
        {
            "" or "b" or "byte" or "bytes" => 1,
            "k" or "kb" or "kib" => KB,
            "m" or "mb" or "mib" => MB,
            "g" or "gb" or "gib" => GB,
            "t" or "tb" or "tib" => TB,
            _ => -1,
        };
        if (mul < 0) return false;
        bytes = (long)Math.Round(value * mul);
        return true;
    }

    [GeneratedRegex(@"^(\d+(?:[.,]\d+)?)\s*([a-z]*)$")]
    private static partial Regex SizeRegex();

    // ------------------------------------------------------------------ números simples

    public static bool TryParseNumberRange(string s, out long min, out long max)
        => TryParseGeneric(s, v => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? (n, n + 1) : null, out min, out max);

    // ------------------------------------------------------------------ datas

    /// <summary>Interpreta datas e retorna um intervalo em FILETIME UTC [min, max).</summary>
    public static bool TryParseDate(string s, DateTime nowLocal, out long min, out long max)
    {
        s = s.Trim().ToLowerInvariant();
        min = max = 0;
        if (s.Length == 0) return false;

        // lastNdays / pastNweeks / ultimos7dias ... (sempre "até agora")
        var rel = RelativeRegex().Match(s);
        if (rel.Success)
        {
            int n = int.Parse(rel.Groups[2].Value, CultureInfo.InvariantCulture);
            string unit = rel.Groups[3].Value;
            DateTime start = unit switch
            {
                "minute" or "minutes" or "min" or "minutos" or "minuto" => nowLocal.AddMinutes(-n),
                "hour" or "hours" or "horas" or "hora" => nowLocal.AddHours(-n),
                "day" or "days" or "dias" or "dia" => nowLocal.Date.AddDays(-n + 1),
                "week" or "weeks" or "semanas" or "semana" => nowLocal.Date.AddDays(-7 * n + 1),
                "month" or "months" or "meses" or "mes" or "mês" => nowLocal.Date.AddMonths(-n).AddDays(1),
                "year" or "years" or "anos" or "ano" => nowLocal.Date.AddYears(-n).AddDays(1),
                _ => DateTime.MinValue,
            };
            if (start == DateTime.MinValue) return false;
            min = ToFt(start); max = long.MaxValue;
            return true;
        }

        bool ok = TryParseGeneric(s, v =>
        {
            var r = ParseDateValue(v, nowLocal);
            return r == null ? null : (ToFt(r.Value.start), ToFt(r.Value.end));
        }, out min, out max);
        if (ok && min == long.MinValue) min = 1;
        return ok;
    }

    [GeneratedRegex(@"^(last|past|ultimos|últimos|ultimas|últimas)(\d+)([a-zêç]+)$")]
    private static partial Regex RelativeRegex();

    private static long ToFt(DateTime local)
    {
        if (local <= new DateTime(1601, 1, 2)) return 1;
        if (local >= DateTime.MaxValue.AddDays(-2)) return long.MaxValue;
        return DateTime.SpecifyKind(local, DateTimeKind.Local).ToFileTimeUtc();
    }

    private static (DateTime start, DateTime end)? ParseDateValue(string v, DateTime now)
    {
        DateTime today = now.Date;
        var firstDay = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        DateTime weekStart = today.AddDays(-(((int)today.DayOfWeek - (int)firstDay + 7) % 7));
        DateTime monthStart = new(today.Year, today.Month, 1);
        DateTime yearStart = new(today.Year, 1, 1);

        switch (v)
        {
            case "today": case "hoje": return (today, today.AddDays(1));
            case "yesterday": case "ontem": return (today.AddDays(-1), today);
            case "thisweek": case "estasemana": return (weekStart, weekStart.AddDays(7));
            case "lastweek": case "semanapassada": return (weekStart.AddDays(-7), weekStart);
            case "thismonth": case "estemes": case "estemês": return (monthStart, monthStart.AddMonths(1));
            case "lastmonth": case "mespassado": case "mêspassado": return (monthStart.AddMonths(-1), monthStart);
            case "thisyear": case "esteano": return (yearStart, yearStart.AddYears(1));
            case "lastyear": case "anopassado": return (yearStart.AddYears(-1), yearStart);
        }

        var inv = CultureInfo.InvariantCulture;
        // yyyy
        if (v.Length == 4 && int.TryParse(v, NumberStyles.None, inv, out int y) && y is > 1600 and < 9999)
        {
            var s = new DateTime(y, 1, 1);
            return (s, s.AddYears(1));
        }
        // yyyy-mm  ou yyyy/mm
        if (DateTime.TryParseExact(v, new[] { "yyyy-MM", "yyyy/MM", "yyyy-M", "yyyy/M", "MM/yyyy", "M/yyyy" }, inv, DateTimeStyles.None, out var ym))
            return (ym, ym.AddMonths(1));
        // datas completas (ISO e pt-BR dd/mm/aaaa)
        string[] dayFormats = { "yyyy-MM-dd", "yyyy/MM/dd", "yyyy-M-d", "yyyy/M/d", "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy", "dd.MM.yyyy", "dd/MM/yy", "d/M/yy" };
        if (DateTime.TryParseExact(v, dayFormats, inv, DateTimeStyles.None, out var d))
            return (d.Date, d.Date.AddDays(1));
        if (DateTime.TryParseExact(v, new[] { "yyyy-MM-ddTHH:mm", "yyyy-MM-dd HH:mm", "dd/MM/yyyy HH:mm" }, inv, DateTimeStyles.None, out var dt))
            return (dt, dt.AddMinutes(1));
        return null;
    }
}
